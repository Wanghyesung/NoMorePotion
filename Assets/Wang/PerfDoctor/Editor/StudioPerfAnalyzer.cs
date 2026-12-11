using System;
using System.Collections.Generic;
using UnityEditor.Profiling;
using UnityEngine;

/*///////////////////////////////////////////
            StudioPerfAnalyzer
기능 : 프로파일러 프레임(HierarchyFrameDataView)을 한 장씩 받아
       ① 범주별 자기 시간(스크립트 · 렌더링 · 물리 …) ② 마커별 비용 ③ GC.Alloc 이 어느 코드 밑에서 났는지
       ④ 메모리 · 드로우콜 카운터 ⑤ 프레임마다 가장 비싼 마커 셋 을 모은다
       ⑥ 기록 중에 적은 구간 이름(StudioPerf.Mark:<이름>)으로 나눈 구간별 프레임 · GC (PerfDoctorReport.Segments)
       ⑦ 누가 Instantiate 를 불렀나 (주인 마커별 횟수 · 시간 — SpawnTop) · 끊긴 프레임의 1순위 마커를 부른 게임 코드 (HitchCauses.Owner)
       준비 구간(첫 메모리 조사 전)과 조사 프레임(StudioPerf.Census)은 그래프엔 남기고 통계에서 뺀다
       측정 · 개발 도구(프로파일러 · 개발용 연결 표시 — 스튜디오는 Unity CLI)의 시간과 할당은 따로 세고 프레임 · GC 숫자에서 뺀다 — 출시 빌드엔 없다
       마커 이름은 "Assembly-CSharp.dll!::DinoGame.Update() [Invoke]" → "DinoGame.Update()" 로 줄여 보인다
       에디터 전용 — 매 프레임 도는 코드가 아니다 (진단이 끝난 뒤 한 번 훑는다)
 *///////////////////////////////////////////

public sealed class StudioPerfAnalyzer
{
    public static readonly string[] CATEGORIES = { "스크립트", "렌더링", "물리", "애니메이션", "UI", "기타", "로딩", "GC", "대기" };
    public const int CAT_SCRIPTS = 0;
    public const int CAT_RENDER = 1;
    public const int CAT_PHYSICS = 2;
    public const int CAT_ANIM = 3;
    public const int CAT_UI = 4;
    public const int CAT_OTHER = 5;
    public const int CAT_LOADING = 6;
    public const int CAT_GC = 7;
    public const int CAT_WAIT = 8;
    public const int CAT_COUNT = 9;
    public const int TOP_PER_FRAME = 3;
    private const int SEGMENT_TOP = 5;

    private const string GC_ALLOC = "GC.Alloc";
    private const string INSTANTIATE = "Instantiate";
    private const string INSTANTIATE_COPY = "Instantiate.Copy";
    private const int SPAWN_TOP = 10;
    private const string GC_COLLECT = "GC.Collect";
    private const char KEY_SEPARATOR = '\u001f';
    private const int MAX_RESOLVE_PER_SITE = 3;
    private const float BYTES_PER_KB = 1024.0f;
    private const float BYTES_PER_MB = 1024.0f * 1024.0f;
    private const float SLOW_TOLERANCE = 1.1f;

    // 하는 일이 아니라 기다리는 시간 — 수직 동기 · GPU · 렌더 스레드 대기
    private static readonly HashSet<string> m_hashWaitMarker = new HashSet<string>
    {
        "WaitForTargetFPS", "Gfx.WaitForPresentOnGfxThread", "Gfx.WaitForGfxCommandsFromMainThread", "Gfx.WaitForRenderThread",
        "Semaphore.WaitForSignal", "Gfx.PresentFrame", "WaitForJobGroupID", "Idle",
    };

    private static readonly string[] m_arrCounter =
    {
        "GC Used Memory", "Total Used Memory", "Texture Memory", "Mesh Memory", "Draw Calls Count", "SetPass Calls Count", "Batches Count", "Triangles Count", "Game Object Count",
    };

    // 측정 · 개발 도구 — 출시 빌드엔 없으니 게임 비용으로 세지 않는다
    private static readonly string[] m_arrToolPrefix = { "Profiler.", "StudioPerf" };
    private static readonly string[] m_arrToolAssembly = { "Unity.Pipeline" };
    private const string IMGUI_MARKER = "GUIUtility.BeginGUI";
    private const string INVOKE_SUFFIX = " [Invoke]";
    private const string DLL_MARK = ".dll!";
    private const float MAX_WARMUP_STEP_MS = 100.0f;
    private const float CENSUS_FALLBACK_MS = 10000.0f;

    private const int CTR_HEAP = 0;
    private const int CTR_TOTAL = 1;
    private const int CTR_TEXTURE = 2;
    private const int CTR_MESH = 3;
    private const int CTR_DRAW = 4;
    private const int CTR_SETPASS = 5;
    private const int CTR_BATCHES = 6;
    private const int CTR_TRIS = 7;
    private const int CTR_OBJECTS = 8;

    // 마커 이름 하나에 대해 한 번만 계산해 두는 것
    private sealed class NameInfo
    {
        public string Pretty;
        public bool Script;
        public bool User;
        public bool Tool;
        public int Category = -1;
    }

    private sealed class MarkerAgg
    {
        public int Category;
        public double TotalMs;
        public float MaxMs;
        public int Frames;
        public long Calls;
        public int HitchCount;
        public double HitchMs;
        public readonly Dictionary<string, int> HitchOwners = new Dictionary<string, int>();
    }

    private sealed class SpawnAgg
    {
        public long Calls;
        public double TotalMs;
        public float MaxFrameMs;
        public int MaxFrameCalls;
        public int Frames;
    }

    private struct tFrameSpawn
    {
        public int Calls;
        public float Ms;
    }

    private sealed class GcAgg
    {
        public string Owner;
        public string Parent;
        public double TotalBytes;
        public float MaxBytes;
        public long Calls;
        public int Frames;
    }

    private sealed class ExactLine
    {
        public string Path;
        public int Line;
        public string Method;
    }

    private struct tFrameMarker
    {
        public float Self;
        public int Calls;
        public int Category;
        public string Owner;
    }

    private struct tFrameGc
    {
        public string Owner;
        public string Parent;
        public float Bytes;
        public int Calls;
    }

    private readonly float m_fTargetMs;
    private readonly float m_fWarmupMs;
    private readonly bool m_bCallstacks;

    // 프레임별 (준비 구간 포함)
    private readonly List<float> m_listFrameMs = new List<float>(2048);
    private readonly List<float> m_listCat = new List<float>(2048 * CAT_COUNT);
    private readonly List<float> m_listGcKB = new List<float>(2048);
    private readonly List<float>[] m_arrCounterSeries = new List<float>[9];
    private readonly List<int> m_listCollect = new List<int>();
    private readonly List<int> m_listExcluded = new List<int>();
    private readonly List<int> m_listTopName = new List<int>(2048 * TOP_PER_FRAME);
    private readonly List<float> m_listTopMs = new List<float>(2048 * TOP_PER_FRAME);
    private readonly List<string> m_listTopGcKey = new List<string>(2048);
    private readonly List<string> m_listTopOwner = new List<string>(2048);
    private readonly Dictionary<string, SpawnAgg> m_hashSpawn = new Dictionary<string, SpawnAgg>();
    private readonly Dictionary<string, tFrameSpawn> m_hashFrameSpawn = new Dictionary<string, tFrameSpawn>();
    private readonly List<string> m_listNames = new List<string>();
    private readonly Dictionary<string, int> m_hashNameIndex = new Dictionary<string, int>();
    private readonly List<int> m_listAnalyzed = new List<int>(2048);

    // 통계 (분석 프레임만)
    private readonly Dictionary<string, MarkerAgg> m_hashMarker = new Dictionary<string, MarkerAgg>();
    private readonly Dictionary<string, GcAgg> m_hashGc = new Dictionary<string, GcAgg>();
    private readonly Dictionary<string, ExactLine> m_hashExact = new Dictionary<string, ExactLine>();
    private readonly Dictionary<string, int> m_hashResolveTry = new Dictionary<string, int>();
    private readonly double[] m_arrCatTotal = new double[CAT_COUNT];
    private int m_iCollects = 0;
    private double m_dCollectMs = 0.0;
    private double m_dToolMs = 0.0;
    private double m_dToolGc = 0.0;

    // 한 프레임 동안 쓰는 칸
    private readonly Dictionary<string, tFrameMarker> m_hashFrameMarker = new Dictionary<string, tFrameMarker>();
    private readonly Dictionary<string, tFrameGc> m_hashFrameGc = new Dictionary<string, tFrameGc>();
    private readonly float[] m_arrFrameCat = new float[CAT_COUNT];
    private readonly List<List<int>> m_listChildPool = new List<List<int>>();
    private readonly List<ulong> m_listAddr = new List<ulong>(64);
    private readonly Dictionary<ushort, int> m_hashCategoryMap = new Dictionary<ushort, int>();
    private readonly Dictionary<string, NameInfo> m_hashNameInfo = new Dictionary<string, NameInfo>();
    private readonly bool m_bImguiIsTool;
    private bool m_bFrameCensus = false;
    private int m_iFrameCollects = 0;
    private float m_fFrameCollectMs = 0.0f;
    private float m_fFrameToolMs = 0.0f;
    private float m_fFrameToolGc = 0.0f;

    // 준비 구간 — 빌드: 첫 메모리 조사 프레임까지(플레이어가 봇 시작 + 준비 시간 뒤에 찍는다)
    //            에디터: 조사한 프레임 번호까지 / 둘 다 없으면 누적 시간 (긴 로딩 프레임 하나가 준비 시간을 다 먹지 않게 프레임당 상한)
    private bool m_bWarm = false;
    private bool m_bWarmupByCensus = false;
    private int m_iWarmupEnd = -1;
    private double m_dElapsedMs = 0.0;
    private int m_iWarmupFrames = 0;
    private int m_iCensusSeen = 0;
    private readonly HashSet<int> m_hashForceExclude = new HashSet<int>();

    // 구간 표시 (StudioPerfMarks) — 이름을 적은 프레임 번호와 이름
    private const string MARK_OWNER = "StudioPerfMarks.";
    private const string BEFORE_MARK_LABEL = "(구간 표시 전)";
    private readonly List<int> m_listMarkFrame = new List<int>();
    private readonly List<string> m_listMarkLabel = new List<string>();
    private string m_strFrameMark = null;

    public int FrameCount => m_listFrameMs.Count;
    public int AnalyzedCount => m_listAnalyzed.Count;

    public StudioPerfAnalyzer(float _fTargetMs, float _fWarmupSeconds, bool _bCallstacks)
    {
        m_fTargetMs = _fTargetMs;
        m_fWarmupMs = _fWarmupSeconds * 1000.0f;
        m_bCallstacks = _bCallstacks;
        for (int i = 0; i < m_arrCounterSeries.Length; ++i)
            m_arrCounterSeries[i] = new List<float>(2048);

        // 게임 코드에 OnGUI 가 없으면 IMGUI 의 매 프레임 할당은 개발 빌드에 붙는 표시(Unity CLI 연결)의 것이다
        m_bImguiIsTool = StudioPerfRules.FindRuntimeOnGui().Count == 0;
    }

    public float ToolMsAvg => m_listAnalyzed.Count > 0 ? (float)(m_dToolMs / m_listAnalyzed.Count) : 0.0f;
    public float ToolGcAvg => m_listAnalyzed.Count > 0 ? (float)(m_dToolGc / m_listAnalyzed.Count) : 0.0f;
    public bool ImguiIsTool => m_bImguiIsTool;

    // 빌드 진단: 첫 조사(StudioPerf.Census) 프레임까지가 준비, 두 번째 조사(끝) 부터는 뺀다
    public void UseCensusWarmup()
    {
        m_bWarmupByCensus = true;
    }

    // 에디터 바로 진단: 조사가 에디터 루프에서 돌아 마커로 못 찾으니 프레임 번호로 준다
    public void SetWarmupEnd(int _iFrame)
    {
        m_iWarmupEnd = _iFrame;
    }

    public void ExcludeFrame(int _iFrame)
    {
        m_hashForceExclude.Add(_iFrame);
    }

    public void AddFrame(HierarchyFrameDataView _refView)
    {
        int iFrame = m_listFrameMs.Count;
        Array.Clear(m_arrFrameCat, 0, CAT_COUNT);
        m_hashFrameMarker.Clear();
        m_hashFrameGc.Clear();
        m_bFrameCensus = false;
        m_iFrameCollects = 0;
        m_fFrameCollectMs = 0.0f;
        m_fFrameToolMs = 0.0f;
        m_fFrameToolGc = 0.0f;
        m_strFrameMark = null;
        m_hashFrameSpawn.Clear();

        Walk(_refView, _refView.GetRootItemID(), 0, null, false, "");
        if (m_strFrameMark != null)
        {
            m_listMarkFrame.Add(iFrame);
            m_listMarkLabel.Add(m_strFrameMark);
        }

        MergeSpawns();

        float fFrameMs = Mathf.Max(0.01f, _refView.frameTimeMs - m_fFrameToolMs);
        m_listFrameMs.Add(fFrameMs);
        for (int i = 0; i < CAT_COUNT; ++i)
            m_listCat.Add(m_arrFrameCat[i]);

        float fGcBytes = 0.0f;
        string strTopGcKey = "";
        float fTopGc = 0.0f;
        foreach (KeyValuePair<string, tFrameGc> tPair in m_hashFrameGc)
        {
            fGcBytes += tPair.Value.Bytes;
            if (tPair.Value.Bytes > fTopGc)
            {
                fTopGc = tPair.Value.Bytes;
                strTopGcKey = tPair.Key;
            }
        }

        m_listGcKB.Add(fGcBytes / BYTES_PER_KB);
        m_listTopGcKey.Add(strTopGcKey);
        ReadCounters(_refView);
        AddTopMarkers();

        if (m_iFrameCollects > 0)
            m_listCollect.Add(iFrame);

        if (m_bFrameCensus == true)
            ++m_iCensusSeen;

        UpdateWarmup(iFrame);
        bool bEnded = m_bWarmupByCensus == true && m_iCensusSeen >= 2;
        bool bExcluded = m_bFrameCensus == true || bEnded == true || m_hashForceExclude.Contains(iFrame) == true;
        if (bExcluded == true)
            m_listExcluded.Add(iFrame);

        if (m_bWarm == true && bExcluded == false)
            Commit(iFrame);
    }

    private void UpdateWarmup(int _iFrame)
    {
        if (m_bWarm == true)
            return;

        m_dElapsedMs += Mathf.Min(m_listFrameMs[_iFrame], MAX_WARMUP_STEP_MS);
        bool bDone;
        if (m_iWarmupEnd >= 0)
            bDone = _iFrame >= m_iWarmupEnd;
        else if (m_bWarmupByCensus == true)
            bDone = m_bFrameCensus == true || m_dElapsedMs >= m_fWarmupMs + CENSUS_FALLBACK_MS;
        else
            bDone = m_dElapsedMs >= m_fWarmupMs;

        if (bDone == false)
            return;

        m_bWarm = true;
        m_iWarmupFrames = _iFrame;
    }

    private void Walk(HierarchyFrameDataView _refView, int _iId, int _iDepth, string _strOwner, bool _bOwnerUser, string _strParent)
    {
        List<int> listChild = ChildList(_iDepth);
        _refView.GetItemChildren(_iId, listChild);
        for (int i = 0; i < listChild.Count; ++i)
        {
            int iChild = listChild[i];
            string strRaw = _refView.GetItemName(iChild);
            if (strRaw == GC_ALLOC)
            {
                AddGc(_refView, iChild, _strOwner, _strParent);
                continue;
            }

            if (strRaw == StudioPerfCensus.MARKER_NAME)
            {
                m_bFrameCensus = true;
                continue;
            }

            if (strRaw.StartsWith(StudioPerfMarks.MARKER_PREFIX, StringComparison.Ordinal) == true)
            {
                m_strFrameMark = strRaw.Substring(StudioPerfMarks.MARKER_PREFIX.Length);
                continue;
            }

            NameInfo refInfo = Info(strRaw);
            if (refInfo.Tool == true)
            {
                // 자식까지 통째로 — GC 칸은 자식 할당을 포함한 값이다
                m_fFrameToolMs += _refView.GetItemColumnDataAsFloat(iChild, HierarchyFrameDataView.columnTotalTime);
                m_fFrameToolGc += _refView.GetItemColumnDataAsFloat(iChild, HierarchyFrameDataView.columnGcMemory);
                if (m_bFrameCensus == false && HasCensus(_refView, iChild, _iDepth + 1) == true)
                    m_bFrameCensus = true;

                // 구간 표시 마커는 StudioPerfMarks.Update() 밑에 찍힌다 — 도구라 통째로 건너뛰니 여기서 찾는다
                if (refInfo.Pretty.StartsWith(MARK_OWNER, StringComparison.Ordinal) == true)
                {
                    string strMark = FindMark(_refView, iChild, _iDepth + 1);
                    if (strMark != null)
                        m_strFrameMark = strMark;
                }

                continue;
            }

            string strName = refInfo.Pretty;
            float fSelf = _refView.GetItemColumnDataAsFloat(iChild, HierarchyFrameDataView.columnSelfTime);
            int iCalls = (int)_refView.GetItemColumnDataAsFloat(iChild, HierarchyFrameDataView.columnCalls);
            int iCat = Classify(_refView, iChild, strRaw, refInfo);
            m_arrFrameCat[iCat] += fSelf;
            if (strRaw == GC_COLLECT)
            {
                m_iFrameCollects += Mathf.Max(1, iCalls);
                m_fFrameCollectMs += _refView.GetItemColumnDataAsFloat(iChild, HierarchyFrameDataView.columnTotalTime);
            }

            m_hashFrameMarker.TryGetValue(strName, out tFrameMarker tMarker);
            tMarker.Self += fSelf;
            tMarker.Calls += iCalls;
            tMarker.Category = iCat;
            if (tMarker.Owner == null)
                tMarker.Owner = _strOwner ?? "";

            m_hashFrameMarker[strName] = tMarker;

            // Instantiate 묶음의 맨 위 (부모가 Instantiate* 가 아닌 것) — 주인 코드별로 센다
            if (strName.StartsWith(INSTANTIATE, StringComparison.Ordinal) == true && _strParent.StartsWith(INSTANTIATE, StringComparison.Ordinal) == false && string.IsNullOrEmpty(_strOwner) == false)
            {
                m_hashFrameSpawn.TryGetValue(_strOwner, out tFrameSpawn tSpawn);
                tSpawn.Ms += _refView.GetItemColumnDataAsFloat(iChild, HierarchyFrameDataView.columnTotalTime);
                if (strName == INSTANTIATE || strName == INSTANTIATE_COPY)
                    tSpawn.Calls += iCalls;

                m_hashFrameSpawn[_strOwner] = tSpawn;
            }

            if (_refView.HasItemChildren(iChild) == false)
                continue;

            // 주인 = 가장 가까운 게임 코드 마커 (없으면 가장 가까운 엔진 쪽 스크립트 마커)
            string strOwner = _strOwner;
            bool bOwnerUser = _bOwnerUser;
            if (refInfo.Script == true && (refInfo.User == true || _bOwnerUser == false))
            {
                strOwner = strName;
                bOwnerUser = refInfo.User;
            }

            Walk(_refView, iChild, _iDepth + 1, strOwner, bOwnerUser, strName);
        }
    }

    private NameInfo Info(string _strRaw)
    {
        if (m_hashNameInfo.TryGetValue(_strRaw, out NameInfo refInfo) == true)
            return refInfo;

        string strPretty = Pretty(_strRaw, out string strAssembly);
        refInfo = new NameInfo { Pretty = strPretty, Script = IsScriptMarker(strPretty) };
        refInfo.User = refInfo.Script == true && IsEngineAssembly(strAssembly) == false;
        refInfo.Tool = IsTool(strPretty, strAssembly) == true || (m_bImguiIsTool == true && strPretty.StartsWith(IMGUI_MARKER, StringComparison.Ordinal) == true);
        refInfo.Category = NameCategory(strPretty, strAssembly);
        m_hashNameInfo.Add(_strRaw, refInfo);
        return refInfo;
    }

    // "Assembly-CSharp.dll!::DinoGame.Update() [Invoke]" → "DinoGame.Update()" · "UnityEngine.UI.dll!UnityEngine.EventSystems::EventSystem.Update()" → "EventSystem.Update()"
    public static string Pretty(string _strRaw, out string _strAssembly)
    {
        _strAssembly = "";
        string strName = _strRaw;
        if (strName.Length == 0)
            return strName;

        if (strName.EndsWith(INVOKE_SUFFIX, StringComparison.Ordinal) == true)
            strName = strName.Substring(0, strName.Length - INVOKE_SUFFIX.Length);

        int iDll = strName.IndexOf(DLL_MARK, StringComparison.Ordinal);
        if (iDll > 0)
        {
            _strAssembly = strName.Substring(0, iDll);
            strName = strName.Substring(iDll + DLL_MARK.Length);
        }

        int iParen = strName.IndexOf('(');
        int iColon = strName.LastIndexOf("::", iParen >= 0 ? iParen : strName.Length - 1, StringComparison.Ordinal);
        if (iColon >= 0)
            strName = strName.Substring(iColon + 2);

        return strName;
    }

    private static bool IsEngineAssembly(string _strAssembly)
    {
        return _strAssembly.StartsWith("UnityEngine", StringComparison.Ordinal) == true
            || _strAssembly.StartsWith("Unity.", StringComparison.Ordinal) == true
            || _strAssembly.StartsWith("System", StringComparison.Ordinal) == true
            || _strAssembly == "mscorlib";
    }

    // 줄인 이름으로 본다 — "Assembly-CSharp.dll!::StudioPerfProbe.Update() [Invoke]" 도 "StudioPerfProbe.Update()" 로 걸린다
    private static bool IsTool(string _strPretty, string _strAssembly)
    {
        for (int i = 0; i < m_arrToolPrefix.Length; ++i)
        {
            if (_strPretty.StartsWith(m_arrToolPrefix[i], StringComparison.Ordinal) == true)
                return true;
        }

        for (int i = 0; i < m_arrToolAssembly.Length; ++i)
        {
            if (_strAssembly.StartsWith(m_arrToolAssembly[i], StringComparison.Ordinal) == true)
                return true;
        }

        return false;
    }

    // 프로파일러 범주가 "Scripts" 로 붙지만 실제로는 렌더링 · UI 인 것 (URP 의 Inl_ 마커 · UGUI)
    private static int NameCategory(string _strPretty, string _strAssembly)
    {
        if (_strPretty.StartsWith("Inl_", StringComparison.Ordinal) == true
            || _strPretty.Contains("RenderPipeline") == true
            || _strPretty.Contains("RenderGraph") == true
            || _strPretty.Contains("ScriptableRender") == true)
            return CAT_RENDER;

        if (_strAssembly.StartsWith("UnityEngine.UI", StringComparison.Ordinal) == true || _strAssembly.StartsWith("Unity.TextMeshPro", StringComparison.Ordinal) == true)
            return CAT_UI;

        return -1;
    }

    // 깊이마다 목록 하나 — 재귀가 같은 목록을 덮어쓰지 않게
    // 시작 조사는 StudioPerfCapture.Update(도구 마커) 안에서 돈다 — 도구 마커는 들어가 보지 않으니 조사 마커만 따로 찾는다
    private bool HasCensus(HierarchyFrameDataView _refView, int _iId, int _iDepth)
    {
        List<int> listChild = ChildList(_iDepth);
        _refView.GetItemChildren(_iId, listChild);
        for (int i = 0; i < listChild.Count; ++i)
        {
            if (_refView.GetItemName(listChild[i]) == StudioPerfCensus.MARKER_NAME)
                return true;
        }

        for (int i = 0; i < listChild.Count; ++i)
        {
            if (HasCensus(_refView, listChild[i], _iDepth + 1) == true)
                return true;
        }

        return false;
    }

    private string FindMark(HierarchyFrameDataView _refView, int _iId, int _iDepth)
    {
        List<int> listChild = ChildList(_iDepth);
        _refView.GetItemChildren(_iId, listChild);
        for (int i = 0; i < listChild.Count; ++i)
        {
            string strName = _refView.GetItemName(listChild[i]);
            if (strName.StartsWith(StudioPerfMarks.MARKER_PREFIX, StringComparison.Ordinal) == true)
                return strName.Substring(StudioPerfMarks.MARKER_PREFIX.Length);
        }

        for (int i = 0; i < listChild.Count; ++i)
        {
            string strMark = FindMark(_refView, listChild[i], _iDepth + 1);
            if (strMark != null)
                return strMark;
        }

        return null;
    }

    private List<int> ChildList(int _iDepth)
    {
        while (m_listChildPool.Count <= _iDepth)
            m_listChildPool.Add(new List<int>(32));

        return m_listChildPool[_iDepth];
    }

    // "DinoGame.Update()" · "Foo.Bar.OnTriggerEnter() [Invoke]" 처럼 사용자 코드로 보이는 마커
    public static bool IsScriptMarker(string _strName)
    {
        int iParen = _strName.IndexOf("()", StringComparison.Ordinal);
        if (iParen <= 0)
            return false;

        int iDot = _strName.LastIndexOf('.', iParen);
        if (iDot <= 0)
            return false;

        for (int i = 0; i < iParen; ++i)
        {
            char c = _strName[i];
            if (char.IsLetterOrDigit(c) == false && c != '_' && c != '.' && c != '`')
                return false;
        }

        return true;
    }

    private void AddGc(HierarchyFrameDataView _refView, int _iId, string _strOwner, string _strParent)
    {
        float fBytes = _refView.GetItemColumnDataAsFloat(_iId, HierarchyFrameDataView.columnGcMemory);
        int iCalls = (int)_refView.GetItemColumnDataAsFloat(_iId, HierarchyFrameDataView.columnCalls);
        m_arrFrameCat[CAT_GC] += _refView.GetItemColumnDataAsFloat(_iId, HierarchyFrameDataView.columnSelfTime);
        string strOwner = string.IsNullOrEmpty(_strOwner) == true ? _strParent : _strOwner;
        string strKey = strOwner + KEY_SEPARATOR + _strParent;

        m_hashFrameGc.TryGetValue(strKey, out tFrameGc tGc);
        tGc.Owner = strOwner;
        tGc.Parent = _strParent;
        tGc.Bytes += fBytes;
        tGc.Calls += Mathf.Max(1, iCalls);
        m_hashFrameGc[strKey] = tGc;

        if (m_bCallstacks == true && m_hashExact.ContainsKey(strKey) == false)
            TryResolve(_refView, _iId, strKey);
    }

    // 콜스택에서 가장 안쪽의 프로젝트 코드 줄 (Assets/ 아래, 측정 도구 폴더 PerfDoctorEnv.TOOL_FOLDER 는 뺀다)
    private void TryResolve(HierarchyFrameDataView _refView, int _iId, string _strKey)
    {
        m_hashResolveTry.TryGetValue(_strKey, out int iTry);
        if (iTry >= MAX_RESOLVE_PER_SITE)
            return;

        m_hashResolveTry[_strKey] = iTry + 1;
        m_listAddr.Clear();
        try
        {
            _refView.GetItemMergedSampleCallstack(_iId, 0, m_listAddr);
        }
        catch (Exception)
        {
            return;
        }

        for (int i = 0; i < m_listAddr.Count; ++i)
        {
            FrameDataView.MethodInfo tInfo = _refView.ResolveMethodInfo(m_listAddr[i]);
            string strFile = tInfo.sourceFileName;
            if (string.IsNullOrEmpty(strFile) == true)
                continue;

            strFile = strFile.Replace('\\', '/');
            int iAssets = strFile.IndexOf("/Assets/", StringComparison.Ordinal);
            if (iAssets < 0)
                continue;

            string strRel = strFile.Substring(iAssets + 1);
            if (strRel.Contains(PerfDoctorEnv.TOOL_FOLDER) == true)
                continue;

            m_hashExact[_strKey] = new ExactLine { Path = strRel, Line = (int)tInfo.sourceFileLine, Method = tInfo.methodName };
            return;
        }
    }

    private int Classify(HierarchyFrameDataView _refView, int _iId, string _strName, NameInfo _refInfo)
    {
        if (m_hashWaitMarker.Contains(_strName) == true)
            return CAT_WAIT;

        if (_strName.StartsWith("GC.", StringComparison.Ordinal) == true)
            return CAT_GC;

        if (_refInfo.Category >= 0)
            return _refInfo.Category;

        ushort uIndex = _refView.GetItemCategoryIndex(_iId);
        if (m_hashCategoryMap.TryGetValue(uIndex, out int iCat) == true)
            return iCat;

        // 기록에 정보가 없는 카테고리 번호가 섞이면 GetCategoryInfo 가 IndexOutOfRangeException 을 던진다 — 기타로 센다
        string strCategory = "";
        try
        {
            strCategory = _refView.GetCategoryInfo(uIndex).name;
        }
        catch (IndexOutOfRangeException)
        {
        }

        iCat = MapCategory(strCategory);
        m_hashCategoryMap.Add(uIndex, iCat);
        return iCat;
    }

    private static int MapCategory(string _strCategory)
    {
        switch (_strCategory)
        {
            case "Scripts":
                return CAT_SCRIPTS;
            case "Render":
            case "Lighting":
            case "GPU":
            case "Particles":
            case "Virtual Texturing":
            case "Video":
                return CAT_RENDER;
            case "Physics":
            case "Physics 2D":
            case "Physics2D":
                return CAT_PHYSICS;
            case "Animation":
                return CAT_ANIM;
            case "GUI":
            case "UI":
                return CAT_UI;
            case "Loading":
            case "FileIO":
                return CAT_LOADING;
            case "Memory":
                return CAT_GC;
            case "VSync":
                return CAT_WAIT;
            default:
                return CAT_OTHER;
        }
    }

    private void ReadCounters(HierarchyFrameDataView _refView)
    {
        for (int i = 0; i < m_arrCounter.Length; ++i)
        {
            float fValue = 0.0f;
            int iMarker = _refView.GetMarkerId(m_arrCounter[i]);
            if (iMarker != FrameDataView.invalidMarkerId && _refView.HasCounterValue(iMarker) == true)
            {
                long lValue = _refView.GetCounterValueAsLong(iMarker);
                fValue = i <= CTR_MESH ? lValue / BYTES_PER_MB : lValue;
            }

            m_arrCounterSeries[i].Add(fValue);
        }
    }

    // 이 프레임에서 자기 시간이 가장 큰 마커 셋 (대기 · 루트 껍데기는 빼고)
    private void AddTopMarkers()
    {
        string str1 = null;
        string str2 = null;
        string str3 = null;
        float f1 = 0.0f;
        float f2 = 0.0f;
        float f3 = 0.0f;
        foreach (KeyValuePair<string, tFrameMarker> tPair in m_hashFrameMarker)
        {
            if (tPair.Value.Category == CAT_WAIT)
                continue;

            float fSelf = tPair.Value.Self;
            if (fSelf > f1)
            {
                str3 = str2;
                f3 = f2;
                str2 = str1;
                f2 = f1;
                str1 = tPair.Key;
                f1 = fSelf;
            }
            else if (fSelf > f2)
            {
                str3 = str2;
                f3 = f2;
                str2 = tPair.Key;
                f2 = fSelf;
            }
            else if (fSelf > f3)
            {
                str3 = tPair.Key;
                f3 = fSelf;
            }
        }

        m_listTopName.Add(NameIndex(str1));
        m_listTopName.Add(NameIndex(str2));
        m_listTopName.Add(NameIndex(str3));
        m_listTopOwner.Add(str1 != null && m_hashFrameMarker.TryGetValue(str1, out tFrameMarker tTop) == true ? tTop.Owner ?? "" : "");
        m_listTopMs.Add(f1);
        m_listTopMs.Add(f2);
        m_listTopMs.Add(f3);
    }

    private int NameIndex(string _strName)
    {
        if (_strName == null)
            return -1;

        if (m_hashNameIndex.TryGetValue(_strName, out int iIndex) == true)
            return iIndex;

        iIndex = m_listNames.Count;
        m_listNames.Add(_strName);
        m_hashNameIndex.Add(_strName, iIndex);
        return iIndex;
    }

    private void Commit(int _iFrame)
    {
        m_listAnalyzed.Add(_iFrame);
        m_dToolMs += m_fFrameToolMs;
        m_dToolGc += m_fFrameToolGc;
        for (int i = 0; i < CAT_COUNT; ++i)
            m_arrCatTotal[i] += m_arrFrameCat[i];

        m_iCollects += m_iFrameCollects;
        m_dCollectMs += m_fFrameCollectMs;

        foreach (KeyValuePair<string, tFrameMarker> tPair in m_hashFrameMarker)
        {
            if (m_hashMarker.TryGetValue(tPair.Key, out MarkerAgg refAgg) == false)
            {
                refAgg = new MarkerAgg { Category = tPair.Value.Category };
                m_hashMarker.Add(tPair.Key, refAgg);
            }

            refAgg.TotalMs += tPair.Value.Self;
            refAgg.Calls += tPair.Value.Calls;
            ++refAgg.Frames;
            if (tPair.Value.Self > refAgg.MaxMs)
                refAgg.MaxMs = tPair.Value.Self;
        }

        foreach (KeyValuePair<string, tFrameGc> tPair in m_hashFrameGc)
        {
            if (m_hashGc.TryGetValue(tPair.Key, out GcAgg refAgg) == false)
            {
                refAgg = new GcAgg { Owner = tPair.Value.Owner, Parent = tPair.Value.Parent };
                m_hashGc.Add(tPair.Key, refAgg);
            }

            refAgg.TotalBytes += tPair.Value.Bytes;
            refAgg.Calls += tPair.Value.Calls;
            ++refAgg.Frames;
            if (tPair.Value.Bytes > refAgg.MaxBytes)
                refAgg.MaxBytes = tPair.Value.Bytes;
        }
    }

    // ───────────── 보고서 채우기 ─────────────

    public void Fill(PerfDoctorReport _refReport)
    {
        int iN = m_listAnalyzed.Count;
        _refReport.Frames = m_listFrameMs.Count;
        _refReport.WarmupFrames = m_iWarmupFrames;
        _refReport.TargetMs = m_fTargetMs;
        _refReport.Categories = CATEGORIES;

        float[] arrSorted = new float[iN];
        double dSeconds = 0.0;
        for (int i = 0; i < iN; ++i)
        {
            arrSorted[i] = m_listFrameMs[m_listAnalyzed[i]];
            dSeconds += arrSorted[i] / 1000.0;
        }

        Array.Sort(arrSorted);
        PerfDoctorSummary refSum = _refReport.Stats;
        refSum.FrameP50Ms = Percentile(arrSorted, 0.50f);
        refSum.FrameP95Ms = Percentile(arrSorted, 0.95f);
        refSum.FrameP99Ms = Percentile(arrSorted, 0.99f);
        refSum.FrameMaxMs = iN > 0 ? arrSorted[iN - 1] : 0.0f;
        refSum.Fps = refSum.FrameP50Ms > 0.0f ? 1000.0f / refSum.FrameP50Ms : 0.0f;
        _refReport.Seconds = (float)dSeconds;
        _refReport.HitchMs = Mathf.Max(m_fTargetMs * 2.0f, refSum.FrameP50Ms * 2.0f);

        FillFrameStats(_refReport, refSum, iN);
        FillSeries(_refReport.Series);
        FillSegments(_refReport);
        FillSpawns(_refReport);
        FillCategories(_refReport, iN);
        FillMarkers(_refReport, iN);
        FillGc(_refReport, iN);
    }

    private void FillFrameStats(PerfDoctorReport _refReport, PerfDoctorSummary _refSum, int _iN)
    {
        double dGc = 0.0;
        float fGcMax = 0.0f;
        int iGcFrames = 0;
        double dDraw = 0.0;
        double dSetPass = 0.0;
        double dBatches = 0.0;
        double dTris = 0.0;
        for (int i = 0; i < _iN; ++i)
        {
            int iFrame = m_listAnalyzed[i];
            float fFrameMs = m_listFrameMs[iFrame];
            if (fFrameMs > m_fTargetMs * SLOW_TOLERANCE)
                ++_refSum.SlowFrames;

            if (fFrameMs > _refReport.HitchMs)
            {
                ++_refSum.Hitches;
                int iTop = m_listTopName[iFrame * TOP_PER_FRAME];
                if (iTop >= 0 && m_hashMarker.TryGetValue(m_listNames[iTop], out MarkerAgg refAgg) == true)
                {
                    ++refAgg.HitchCount;
                    refAgg.HitchMs += m_listTopMs[iFrame * TOP_PER_FRAME];
                    string strOwner = m_listTopOwner[iFrame];
                    if (strOwner.Length > 0)
                    {
                        refAgg.HitchOwners.TryGetValue(strOwner, out int iSeen);
                        refAgg.HitchOwners[strOwner] = iSeen + 1;
                    }
                }
            }

            float fGc = m_listGcKB[iFrame] * BYTES_PER_KB;
            dGc += fGc;
            if (fGc > 0.0f)
                ++iGcFrames;

            if (fGc > fGcMax)
                fGcMax = fGc;

            dDraw += m_arrCounterSeries[CTR_DRAW][iFrame];
            dSetPass += m_arrCounterSeries[CTR_SETPASS][iFrame];
            dBatches += m_arrCounterSeries[CTR_BATCHES][iFrame];
            dTris += m_arrCounterSeries[CTR_TRIS][iFrame];
        }

        float fInv = _iN > 0 ? 1.0f / _iN : 0.0f;
        _refSum.GcAvgBytes = (float)(dGc * fInv);
        _refSum.GcMaxBytes = fGcMax;
        _refSum.GcFramesPct = iGcFrames * fInv * 100.0f;
        _refSum.GcCollects = m_iCollects;
        _refSum.GcCollectMs = (float)m_dCollectMs;
        _refSum.DrawCallsAvg = (float)(dDraw * fInv);
        _refSum.SetPassAvg = (float)(dSetPass * fInv);
        _refSum.BatchesAvg = (float)(dBatches * fInv);
        _refSum.TrianglesAvg = (float)(dTris * fInv);
        _refSum.WaitAvgMs = (float)(m_arrCatTotal[CAT_WAIT] * fInv);
        _refSum.ToolMsAvg = ToolMsAvg;
        _refSum.ToolGcAvgBytes = ToolGcAvg;
        if (_iN == 0)
            return;

        _refSum.ObjectsStart = (int)m_arrCounterSeries[CTR_OBJECTS][m_listAnalyzed[0]];
        _refSum.ObjectsMid = (int)m_arrCounterSeries[CTR_OBJECTS][m_listAnalyzed[_iN / 2]];
        _refSum.ObjectsEnd = (int)m_arrCounterSeries[CTR_OBJECTS][m_listAnalyzed[_iN - 1]];

        int iFirst = m_listAnalyzed[0];
        int iLast = m_listAnalyzed[_iN - 1];
        _refSum.HeapStartMB = m_arrCounterSeries[CTR_HEAP][iFirst];
        _refSum.HeapEndMB = m_arrCounterSeries[CTR_HEAP][iLast];
        _refSum.TotalStartMB = m_arrCounterSeries[CTR_TOTAL][iFirst];
        _refSum.TotalEndMB = m_arrCounterSeries[CTR_TOTAL][iLast];
        _refSum.TextureMB = m_arrCounterSeries[CTR_TEXTURE][iLast];
        _refSum.MeshMB = m_arrCounterSeries[CTR_MESH][iLast];
    }

    private void FillSeries(PerfDoctorSeries _refSeries)
    {
        _refSeries.FrameMs = Round(m_listFrameMs, 100.0f);
        _refSeries.Cat = Round(m_listCat, 100.0f);
        _refSeries.GcKB = Round(m_listGcKB, 100.0f);
        _refSeries.HeapMB = Round(m_arrCounterSeries[CTR_HEAP], 100.0f);
        _refSeries.TotalMB = Round(m_arrCounterSeries[CTR_TOTAL], 10.0f);
        _refSeries.TextureMB = Round(m_arrCounterSeries[CTR_TEXTURE], 100.0f);
        _refSeries.MeshMB = Round(m_arrCounterSeries[CTR_MESH], 100.0f);
        _refSeries.DrawCalls = Round(m_arrCounterSeries[CTR_DRAW], 1.0f);
        _refSeries.GameObjects = Round(m_arrCounterSeries[CTR_OBJECTS], 1.0f);
        _refSeries.Collects = m_listCollect.ToArray();
        _refSeries.Excluded = m_listExcluded.ToArray();
        _refSeries.Names = m_listNames.ToArray();
        _refSeries.TopName = m_listTopName.ToArray();
        _refSeries.TopMs = Round(m_listTopMs, 100.0f);
    }

    private void MergeSpawns()
    {
        foreach (KeyValuePair<string, tFrameSpawn> tPair in m_hashFrameSpawn)
        {
            if (m_hashSpawn.TryGetValue(tPair.Key, out SpawnAgg refAgg) == false)
            {
                refAgg = new SpawnAgg();
                m_hashSpawn.Add(tPair.Key, refAgg);
            }

            refAgg.Calls += tPair.Value.Calls;
            refAgg.TotalMs += tPair.Value.Ms;
            ++refAgg.Frames;
            if (tPair.Value.Ms > refAgg.MaxFrameMs)
            {
                refAgg.MaxFrameMs = tPair.Value.Ms;
                refAgg.MaxFrameCalls = tPair.Value.Calls;
            }
        }
    }

    private static string TopOwner(Dictionary<string, int> _hashOwner)
    {
        string strBest = "";
        int iBest = 0;
        foreach (KeyValuePair<string, int> tPair in _hashOwner)
        {
            if (tPair.Value > iBest)
            {
                iBest = tPair.Value;
                strBest = tPair.Key;
            }
        }

        return strBest;
    }

    private void FillSpawns(PerfDoctorReport _refReport)
    {
        _refReport.SpawnTop.Clear();
        foreach (KeyValuePair<string, SpawnAgg> tPair in m_hashSpawn)
        {
            SpawnAgg refAgg = tPair.Value;
            _refReport.SpawnTop.Add(new PerfDoctorSpawn
            {
                Owner = tPair.Key,
                Calls = refAgg.Calls,
                TotalMs = (float)refAgg.TotalMs,
                MaxFrameMs = refAgg.MaxFrameMs,
                MaxFrameCalls = refAgg.MaxFrameCalls,
                Frames = refAgg.Frames,
            });
        }

        _refReport.SpawnTop.Sort((_refA, _refB) => _refB.TotalMs.CompareTo(_refA.TotalMs));
        if (_refReport.SpawnTop.Count > SPAWN_TOP)
            _refReport.SpawnTop.RemoveRange(SPAWN_TOP, _refReport.SpawnTop.Count - SPAWN_TOP);
    }

    // 구간: 적은 이름부터 다음 이름 앞까지 — 첫 이름 앞에 분석 프레임이 있으면 '(구간 표시 전)' 으로 따로
    private void FillSegments(PerfDoctorReport _refReport)
    {
        _refReport.Series.MarkFrames = m_listMarkFrame.ToArray();
        _refReport.Series.MarkLabels = m_listMarkLabel.ToArray();
        _refReport.Segments.Clear();
        if (m_listMarkFrame.Count == 0)
            return;

        // 같은 이름이 여러 번 나오면(봇이 시나리오를 되풀이) 한 줄로 합친다 — 처음 나온 순서대로
        int iEnd = m_listFrameMs.Count - 1;
        List<string> listOrder = new List<string>();
        Dictionary<string, List<Vector2Int>> hashRange = new Dictionary<string, List<Vector2Int>>();
        if (m_listMarkFrame[0] > 0)
        {
            listOrder.Add(BEFORE_MARK_LABEL);
            hashRange[BEFORE_MARK_LABEL] = new List<Vector2Int> { new Vector2Int(0, m_listMarkFrame[0] - 1) };
        }

        for (int i = 0; i < m_listMarkFrame.Count; ++i)
        {
            int iLast = i + 1 < m_listMarkFrame.Count ? m_listMarkFrame[i + 1] - 1 : iEnd;
            string strLabel = m_listMarkLabel[i];
            if (hashRange.TryGetValue(strLabel, out List<Vector2Int> listRange) == false)
            {
                listRange = new List<Vector2Int>();
                hashRange[strLabel] = listRange;
                listOrder.Add(strLabel);
            }

            listRange.Add(new Vector2Int(m_listMarkFrame[i], iLast));
        }

        for (int i = 0; i < listOrder.Count; ++i)
            AddSegment(_refReport, listOrder[i], hashRange[listOrder[i]]);
    }

    private static bool InRanges(List<Vector2Int> _listRange, int _iFrame)
    {
        for (int i = 0; i < _listRange.Count; ++i)
        {
            if (_iFrame >= _listRange[i].x && _iFrame <= _listRange[i].y)
                return true;
        }

        return false;
    }

    private void AddSegment(PerfDoctorReport _refReport, string _strLabel, List<Vector2Int> _listRange)
    {
        int iFirst = _listRange[0].x;
        int iLast = _listRange[_listRange.Count - 1].y;
        List<float> listMs = new List<float>();
        double dMs = 0.0;
        double dGc = 0.0;
        float fGcMax = 0.0f;
        double dDraw = 0.0;
        double[] arrCat = new double[CAT_COUNT];
        Dictionary<int, double> hashTop = new Dictionary<int, double>();
        PerfDoctorSegment refSeg = new PerfDoctorSegment { Label = _strLabel, StartFrame = iFirst, EndFrame = iLast, Times = _listRange.Count };
        for (int a = 0; a < m_listAnalyzed.Count; ++a)
        {
            int iFrame = m_listAnalyzed[a];
            if (iFrame < iFirst)
                continue;

            if (iFrame > iLast)
                break;

            if (InRanges(_listRange, iFrame) == false)
                continue;

            float fMs = m_listFrameMs[iFrame];
            listMs.Add(fMs);
            dMs += fMs;
            if (fMs > m_fTargetMs * SLOW_TOLERANCE)
                ++refSeg.SlowFrames;

            if (fMs > _refReport.HitchMs)
                ++refSeg.Hitches;

            float fGc = m_listGcKB[iFrame] * BYTES_PER_KB;
            dGc += fGc;
            if (fGc > fGcMax)
                fGcMax = fGc;

            dDraw += m_arrCounterSeries[CTR_DRAW][iFrame];
            for (int c = 0; c < CAT_COUNT; ++c)
                arrCat[c] += m_listCat[iFrame * CAT_COUNT + c];

            for (int k = 0; k < TOP_PER_FRAME; ++k)
            {
                int iName = m_listTopName[iFrame * TOP_PER_FRAME + k];
                if (iName < 0)
                    continue;

                hashTop.TryGetValue(iName, out double dTop);
                hashTop[iName] = dTop + m_listTopMs[iFrame * TOP_PER_FRAME + k];
            }
        }

        for (int i = 0; i < m_listCollect.Count; ++i)
        {
            if (InRanges(_listRange, m_listCollect[i]) == true)
                ++refSeg.GcCollects;
        }

        int iN = listMs.Count;
        if (iN == 0)
            return;

        float[] arrSorted = listMs.ToArray();
        Array.Sort(arrSorted);
        float fInv = 1.0f / iN;
        refSeg.Frames = iN;
        refSeg.Seconds = (float)(dMs / 1000.0);
        refSeg.AvgMs = (float)(dMs * fInv);
        refSeg.P50Ms = Percentile(arrSorted, 0.50f);
        refSeg.P95Ms = Percentile(arrSorted, 0.95f);
        refSeg.P99Ms = Percentile(arrSorted, 0.99f);
        refSeg.MaxMs = arrSorted[iN - 1];
        refSeg.Fps = refSeg.P50Ms > 0.0f ? 1000.0f / refSeg.P50Ms : 0.0f;
        refSeg.GcAvgBytes = (float)(dGc * fInv);
        refSeg.GcMaxBytes = fGcMax;
        refSeg.DrawCallsAvg = (float)(dDraw * fInv);
        refSeg.CatAvgMs = new float[CAT_COUNT];
        for (int c = 0; c < CAT_COUNT; ++c)
            refSeg.CatAvgMs[c] = Mathf.Round((float)(arrCat[c] * fInv) * 100.0f) / 100.0f;

        List<KeyValuePair<int, double>> listTop = new List<KeyValuePair<int, double>>(hashTop);
        listTop.Sort((tA, tB) => tB.Value.CompareTo(tA.Value));
        int iTop = Mathf.Min(SEGMENT_TOP, listTop.Count);
        refSeg.TopNames = new string[iTop];
        refSeg.TopAvgMs = new float[iTop];
        for (int i = 0; i < iTop; ++i)
        {
            refSeg.TopNames[i] = m_listNames[listTop[i].Key];
            refSeg.TopAvgMs[i] = Mathf.Round((float)(listTop[i].Value * fInv) * 100.0f) / 100.0f;
        }

        _refReport.Segments.Add(refSeg);
    }

    // JSON 이 커지지 않게 소수 둘째 자리까지만
    private static float[] Round(List<float> _listValue, float _fScale)
    {
        float[] arrOut = new float[_listValue.Count];
        for (int i = 0; i < arrOut.Length; ++i)
            arrOut[i] = Mathf.Round(_listValue[i] * _fScale) / _fScale;

        return arrOut;
    }

    private void FillCategories(PerfDoctorReport _refReport, int _iN)
    {
        double dWork = 0.0;
        for (int i = 0; i < CAT_COUNT; ++i)
            dWork += m_arrCatTotal[i];

        for (int i = 0; i < CAT_COUNT; ++i)
        {
            _refReport.CategoryAvg.Add(new PerfDoctorCategory
            {
                Name = CATEGORIES[i],
                AvgMs = _iN > 0 ? (float)(m_arrCatTotal[i] / _iN) : 0.0f,
                Share = dWork > 0.0 ? (float)(m_arrCatTotal[i] / dWork) : 0.0f,
            });
        }
    }

    private void FillMarkers(PerfDoctorReport _refReport, int _iN)
    {
        List<PerfDoctorMarker> listAll = new List<PerfDoctorMarker>(m_hashMarker.Count);
        List<PerfDoctorMarker> listHitch = new List<PerfDoctorMarker>();
        foreach (KeyValuePair<string, MarkerAgg> tPair in m_hashMarker)
        {
            MarkerAgg refAgg = tPair.Value;
            PerfDoctorMarker refMarker = new PerfDoctorMarker
            {
                Name = tPair.Key,
                Category = CATEGORIES[refAgg.Category],
                AvgMs = _iN > 0 ? (float)(refAgg.TotalMs / _iN) : 0.0f,
                MaxMs = refAgg.MaxMs,
                CallsPerFrame = _iN > 0 ? (float)refAgg.Calls / _iN : 0.0f,
                FramesPct = _iN > 0 ? refAgg.Frames * 100.0f / _iN : 0.0f,
                HitchCount = refAgg.HitchCount,
            };

            if (refAgg.Category != CAT_WAIT)
                listAll.Add(refMarker);

            if (refAgg.HitchCount > 0)
                listHitch.Add(new PerfDoctorMarker { Name = refMarker.Name, Category = refMarker.Category, AvgMs = (float)(refAgg.HitchMs / refAgg.HitchCount), MaxMs = refAgg.MaxMs, HitchCount = refAgg.HitchCount, Owner = TopOwner(refAgg.HitchOwners) });
        }

        listAll.Sort((_refA, _refB) => _refB.AvgMs.CompareTo(_refA.AvgMs));
        listHitch.Sort((_refA, _refB) => _refB.HitchCount != _refA.HitchCount ? _refB.HitchCount.CompareTo(_refA.HitchCount) : _refB.AvgMs.CompareTo(_refA.AvgMs));
        _refReport.CpuTop.AddRange(listAll.GetRange(0, Mathf.Min(30, listAll.Count)));
        _refReport.HitchCauses.AddRange(listHitch.GetRange(0, Mathf.Min(10, listHitch.Count)));
    }

    private void FillGc(PerfDoctorReport _refReport, int _iN)
    {
        List<PerfDoctorGcSite> listSite = new List<PerfDoctorGcSite>(m_hashGc.Count);
        foreach (KeyValuePair<string, GcAgg> tPair in m_hashGc)
        {
            GcAgg refAgg = tPair.Value;
            PerfDoctorGcSite refSite = new PerfDoctorGcSite
            {
                Owner = refAgg.Owner,
                Parent = refAgg.Parent,
                AvgBytes = _iN > 0 ? (float)(refAgg.TotalBytes / _iN) : 0.0f,
                MaxBytes = refAgg.MaxBytes,
                CallsPerFrame = _iN > 0 ? (float)refAgg.Calls / _iN : 0.0f,
                FramesPct = _iN > 0 ? refAgg.Frames * 100.0f / _iN : 0.0f,
            };

            if (m_hashExact.TryGetValue(tPair.Key, out ExactLine refExact) == true)
            {
                refSite.Exact = true;
                refSite.Script = refExact.Path;
                refSite.Line = refExact.Line;
                refSite.Code = refExact.Method;
            }

            listSite.Add(refSite);
        }

        listSite.Sort((_refA, _refB) => _refB.AvgBytes.CompareTo(_refA.AvgBytes));
        _refReport.GcTop.AddRange(listSite.GetRange(0, Mathf.Min(25, listSite.Count)));
    }

    // 가장 큰 한 프레임 할당의 프레임 번호와 그 프레임에서 가장 많이 할당한 곳 (Owner › Parent)
    public int BiggestGcFrame(out string _strSite)
    {
        int iBest = -1;
        float fBest = 0.0f;
        for (int i = 0; i < m_listAnalyzed.Count; ++i)
        {
            int iFrame = m_listAnalyzed[i];
            if (m_listGcKB[iFrame] > fBest)
            {
                fBest = m_listGcKB[iFrame];
                iBest = iFrame;
            }
        }

        _strSite = iBest >= 0 ? m_listTopGcKey[iBest].Replace(KEY_SEPARATOR.ToString(), " › ") : "";
        return iBest;
    }

    private static float Percentile(float[] _arrSorted, float _fP)
    {
        if (_arrSorted.Length == 0)
            return 0.0f;

        int iIndex = Mathf.Clamp(Mathf.RoundToInt(_fP * (_arrSorted.Length - 1)), 0, _arrSorted.Length - 1);
        return _arrSorted[iIndex];
    }
}
