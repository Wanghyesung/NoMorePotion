using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

/*///////////////////////////////////////////
            StudioPerfRules (메모리 · 생성 출처)
기능 : "언제 · 무엇이 · 어디서" 를 정확히 짚는 진단 — StudioPerfRules.Diagnose 가 부른다
       ① 씬 로딩: 씬 조사(PerfDoctorReport.CensusScenes) 앞뒤를 비교해 그 씬이 올린 에셋(이름 · 경로 · 크기) · 한꺼번에 만든 오브젝트
       ② 판 도중: 마지막 씬 조사(없으면 시작 조사)부터 끝까지 새로 올라온 에셋 — 그 에셋을 쓰는 프리팹 · 씬 · Resources.Load 줄
       ③ 생성 출처: SpawnTop(누가 Instantiate 를 불렀나)의 메서드에서 실제 Instantiate 줄을 찾아 링크
       로딩 때 한 번 올라온 것은 누수가 아니다 — '판 도중' 비교에서 뺀다 (타이틀 → 게임 씬 로딩을 누수로 잘못 보던 문제)
 *///////////////////////////////////////////

public static partial class StudioPerfRules
{
    private const float SCENE_INFO_MB = 50.0f;
    private const float SCENE_WARN_MB = 300.0f;
    private const int MASS_OBJECTS = 200;
    private const int MASS_WARN_OBJECTS = 1000;
    private const float MIDPLAY_MB = 50.0f;
    private const int SHOW_ASSETS = 6;
    private const int SPAWN_MIN_CALLS = 50;
    private const float SPAWN_MIN_FRAME_MS = 50.0f;
    private const int CALL_SEARCH_DEPTH = 3;
    private const string IMPORTS_FOLDER = "Assets/imports/";

    private static readonly Regex m_refInstantiateCall = new Regex(@"\bInstantiate\s*[<(]", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex m_refResourcesLoad = new Regex(@"\bResources\.Load\w*\s*[<(]", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static Dictionary<string, HashSet<string>> m_hashDeps = null;

    // '판 도중' 의 기준 — 마지막으로 불러온 씬이 자리 잡은 때 (씬 조사가 없으면 시작 조사)
    public static PerfCensus PlayBaseline(PerfDoctorReport _refReport)
    {
        if (_refReport.CensusScenes != null && _refReport.CensusScenes.Count > 0)
            return _refReport.CensusScenes[_refReport.CensusScenes.Count - 1];

        return _refReport.CensusStart;
    }

    public static string CensusName(PerfCensus _refCensus)
    {
        if (_refCensus == null || string.IsNullOrEmpty(_refCensus.Label) == true)
            return "";

        if (_refCensus.Label.StartsWith(StudioPerfCensus.SCENE_LABEL_PREFIX, StringComparison.Ordinal) == true)
            return $"'{_refCensus.Label.Substring(StudioPerfCensus.SCENE_LABEL_PREFIX.Length)}' 로딩 뒤";

        return _refCensus.Label == "start" ? "시작" : _refCensus.Label == "end" ? "끝" : _refCensus.Label;
    }

    // 진단 창의 자동 개선도 같은 길로 에셋 경로를 찾는다
    public static string AssetPathOf(PerfAssetRow _refRow)
    {
        return FindAssetPath(_refRow);
    }

    // ───────────── ① 씬 로딩 ─────────────

    private static void SceneLoadFindings(PerfDoctorReport _refReport, List<PerfDoctorFinding> _listOut)
    {
        if (_refReport.CensusScenes == null)
            return;

        for (int i = 0; i < _refReport.CensusScenes.Count; ++i)
        {
            PerfCensus refPrev = i == 0 ? _refReport.CensusStart : _refReport.CensusScenes[i - 1];
            PerfCensus refCur = _refReport.CensusScenes[i];
            if (refPrev == null || string.IsNullOrEmpty(refPrev.Label) == true)
                continue;

            string strScene = refCur.Label.Substring(StudioPerfCensus.SCENE_LABEL_PREFIX.Length);
            float fGrowMB = (refCur.TotalAllocatedBytes - refPrev.TotalAllocatedBytes) / MB;
            List<PerfAssetRow> listNew = NewAssets(refPrev, refCur);
            List<PerfDoctorGrowth> listMass = ObjectDeltas(refPrev, refCur, MASS_OBJECTS);
            int iMass = 0;
            for (int k = 0; k < listMass.Count; ++k)
                iMass = Mathf.Max(iMass, listMass[k].End - listMass[k].Start);

            if (fGrowMB < SCENE_INFO_MB && listMass.Count == 0)
                continue;

            PerfDoctorFinding refFind = new PerfDoctorFinding
            {
                Severity = fGrowMB >= SCENE_WARN_MB || iMass >= MASS_WARN_OBJECTS ? SEV_WARNING : SEV_INFO,
                Area = "메모리",
                Title = $"'{strScene}' 씬을 불러오며 {fGrowMB:+0;-0}MB 올라왔다 (로딩분 — 판 도중 누수 아님)",
                Evidence = $"{CensusName(refPrev)} {refPrev.TotalAllocatedBytes / MB:F0}MB → '{strScene}' 로딩 뒤 {refCur.TotalAllocatedBytes / MB:F0}MB · {TypeDeltaText(refPrev, refCur)} · GameObject {refPrev.GameObjects} → {refCur.GameObjects}",
                Impact = fGrowMB / 10.0f + iMass / 100.0f,
            };

            StringBuilder refCause = new StringBuilder();
            StringBuilder refFix = new StringBuilder();
            AppendAssetCause(refCause, listNew, "가장 큰 것: ");
            if (listMass.Count > 0)
            {
                AppendLine(refCause, "한꺼번에 생긴 오브젝트: " + GrowthText(listMass, 5));
                PerfDoctorSpawn refSpawn = BiggestSpawn(_refReport);
                if (refSpawn != null)
                    AppendLine(refCause, $"만든 곳: {refSpawn.Owner} — Instantiate {refSpawn.Calls}번 · 한 프레임에 최대 {refSpawn.MaxFrameCalls}개 {Ms(refSpawn.MaxFrameMs)}");
            }

            AppendAssetFixes(refFix, listNew);
            if (listMass.Count > 0)
            {
                AppendLine(refFix, $"같은 오브젝트를 {iMass}개 넘게 만든다 — 개수를 줄이거나, 무거운 자식(피드백 · NavMeshObstacle · 콜라이더)을 가까이 올 때만 켠다");
                AppendLine(refFix, "한 프레임에 다 만들지 말고 여러 프레임에 나눠 만든다 (로딩 화면 동안 · UniTask.Yield)");
            }

            AppendLine(refFix, "로딩 때 한 번 올라온 것이라 판 도중에 다시 늘지 않으면 누수는 아니다 — 줄이는 목적은 로딩 시간 · 최대 메모리");
            refFind.Cause = refCause.Length > 0 ? refCause.ToString() : "에셋 목록(종류별 상위 40개) 밖이다 — 종류별 합계 참고";
            refFind.Fix = refFix.ToString();

            AddSpawnLink(refFind, _refReport);
            AddAssetLinks(refFind, listNew);
            AddSceneLink(refFind, strScene);
            _listOut.Add(refFind);
        }
    }

    // ───────────── ② 판 도중 ─────────────

    private static void MidPlayFinding(PerfDoctorReport _refReport, List<PerfDoctorFinding> _listOut)
    {
        PerfCensus refBase = PlayBaseline(_refReport);
        PerfCensus refEnd = _refReport.CensusEnd;
        if (refBase == null || refEnd == null || string.IsNullOrEmpty(refBase.Label) == true || string.IsNullOrEmpty(refEnd.Label) == true)
            return;

        float fGrowMB = (refEnd.TotalAllocatedBytes - refBase.TotalAllocatedBytes) / MB;
        if (fGrowMB < MIDPLAY_MB)
            return;

        List<PerfAssetRow> listNew = NewAssets(refBase, refEnd);
        float fNewMB = 0.0f;
        for (int i = 0; i < listNew.Count; ++i)
            fNewMB += listNew[i].Bytes * Mathf.Max(1, listNew[i].Copies) / MB;

        PerfDoctorFinding refFind = new PerfDoctorFinding
        {
            Severity = SEV_WARNING,
            Area = "메모리",
            Title = "판 도중에 메모리가 늘었다",
            Evidence = $"{CensusName(refBase)}({refBase.Seconds:F0}초) {refBase.TotalAllocatedBytes / MB:F0}MB → 끝({refEnd.Seconds:F0}초) {refEnd.TotalAllocatedBytes / MB:F0}MB (+{fGrowMB:F0}MB) · {TypeDeltaText(refBase, refEnd)}",
            Impact = fGrowMB / 10.0f,
        };

        StringBuilder refCause = new StringBuilder();
        StringBuilder refFix = new StringBuilder();
        AppendAssetCause(refCause, listNew, "판 도중 새로 올라온 에셋: ");
        if (listNew.Count > 0 && fNewMB < fGrowMB * 0.5f)
            AppendLine(refCause, $"목록에 잡힌 새 에셋은 {fNewMB:F0}MB 뿐 — 나머지는 목록(종류별 상위 40개) 밖이거나 네이티브(그래픽 드라이버 {(refEnd.GfxDriverBytes - refBase.GfxDriverBytes) / MB:+0;-0}MB)");
        else if (listNew.Count == 0)
            AppendLine(refCause, $"새 에셋은 없다 — 그래픽 드라이버 {(refEnd.GfxDriverBytes - refBase.GfxDriverBytes) / MB:+0;-0}MB · 관리 힙 {(refEnd.MonoUsedBytes - refBase.MonoUsedBytes) / MB:+0.0;-0.0}MB · 종류별 합계를 본다");

        int iShown = Mathf.Min(SHOW_ASSETS, listNew.Count);
        for (int i = 0; i < iShown; ++i)
        {
            string strPath = FindAssetPath(listNew[i]);
            string strWho = WhoUses(strPath, out string strWhoPath, out int iWhoLine);
            if (strWho.Length > 0)
                AppendLine(refCause, $"  {listNew[i].Name} ← {strWho}");

            if (strWhoPath.Length > 0 && strWhoPath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) == true)
                AddLink(refFind, strWhoPath, iWhoLine, listNew[i].Name);
            else if (strWhoPath.Length > 0)
                AddPathLink(refFind, strWhoPath, $"{listNew[i].Name} 을 쓰는 곳");
        }

        AppendLine(refFix, "판 시작 전(로딩 화면)에 미리 불러 둔다 — 위 에셋을 쓰는 프리팹을 로딩 때 한 번 만들어 두거나 Addressables 로 미리 로드");
        AppendAssetFixes(refFix, listNew);
        refFind.Cause = refCause.ToString();
        refFind.Fix = refFix.ToString();
        AddAssetLinks(refFind, listNew);
        _listOut.Add(refFind);
    }

    // ───────────── 봇 플레이 ─────────────

    // 봇이 못 한 단계는 숫자보다 먼저 봐야 한다 — 그 구간의 숫자는 의도한 플레이가 아니다
    private static void BotFindings(PerfDoctorReport _refReport, List<PerfDoctorFinding> _listOut)
    {
        PerfBotLog refBot = _refReport.Bot;
        if (refBot == null || refBot.Steps == null || refBot.Steps.Count == 0)
            return;

        StringBuilder refCause = new StringBuilder();
        for (int i = 0; i < refBot.Steps.Count; ++i)
        {
            PerfBotResult refStep = refBot.Steps[i];
            if (refStep.Ok == false)
                AppendLine(refCause, $"{refStep.Index}. {refStep.Do}{(string.IsNullOrEmpty(refStep.Label) == false ? $" [{refStep.Label}]" : "")} — {refStep.Message}");
        }

        bool bBad = refBot.Failed > 0 || refBot.Finished == false;
        _listOut.Add(new PerfDoctorFinding
        {
            Severity = bBad == true ? SEV_WARNING : SEV_INFO,
            Area = "봇",
            Title = bBad == true ? $"봇이 시나리오의 {refBot.Failed}단계를 못 했다{(refBot.Finished == false ? " (끝까지 못 감)" : "")}" : $"봇이 시나리오 '{refBot.Title}' 를 끝까지 플레이했다",
            Evidence = $"{refBot.Steps.Count}단계 · {refBot.Seconds:F0}초 · 던짐 {refBot.Thrown} · 떨어짐 {refBot.Landed} · 마심 {refBot.Drunk} · 보스 타격 {refBot.BossHits} · 처치 {refBot.BossKills} · 사망 {refBot.Deaths} · 부활 {refBot.Respawns}",
            Cause = refCause.Length > 0 ? refCause.ToString() : "모든 단계 성공",
            Fix = bBad == true ? "실패한 단계의 이유를 보고 시나리오를 고친다 (목표 이름 · 포션 이름은 Logs/PerfDoctor/scenario/catalog.json)\n그 구간 숫자는 의도한 플레이가 아니니 비교에서 뺀다" : "구간별 표에서 단계마다 숫자를 본다",
            Impact = bBad == true ? 50.0f : 0.0f,
        });
    }

    // ───────────── ③ 생성 출처 ─────────────

    private static void AnnotateSpawns(PerfDoctorReport _refReport)
    {
        for (int i = 0; i < _refReport.SpawnTop.Count; ++i)
        {
            PerfDoctorSpawn refSpawn = _refReport.SpawnTop[i];
            if (TryScript(refSpawn.Owner, out string strPath, out string strMethod) == false)
                continue;

            refSpawn.Script = strPath;
            refSpawn.Line = FindCallLine(strPath, strMethod, m_refInstantiateCall, out string strCode);
            refSpawn.Code = strCode;
            if (refSpawn.Line <= 0)
                refSpawn.Line = MethodLine(strPath, strMethod);
        }
    }

    private static void SpawnFindings(PerfDoctorReport _refReport, List<PerfDoctorFinding> _listOut)
    {
        for (int i = 0; i < _refReport.SpawnTop.Count; ++i)
        {
            PerfDoctorSpawn refSpawn = _refReport.SpawnTop[i];
            if (refSpawn.Calls < SPAWN_MIN_CALLS && refSpawn.MaxFrameMs < SPAWN_MIN_FRAME_MS)
                continue;

            bool bBurst = refSpawn.MaxFrameMs >= SPAWN_MIN_FRAME_MS;
            PerfDoctorFinding refFind = new PerfDoctorFinding
            {
                Severity = refSpawn.MaxFrameMs >= 200.0f ? SEV_WARNING : SEV_INFO,
                Area = "프레임",
                Title = bBurst == true ? $"{ShortName(refSpawn.Owner)} 가 한 프레임에 몰아서 만든다" : $"{ShortName(refSpawn.Owner)} 가 플레이 중 계속 만든다",
                Evidence = $"Instantiate {refSpawn.Calls}번 · 합계 {Ms(refSpawn.TotalMs)} · {refSpawn.Frames} 프레임에 걸침 · 가장 몰린 프레임 {refSpawn.MaxFrameCalls}개 {Ms(refSpawn.MaxFrameMs)}",
                Cause = string.IsNullOrEmpty(refSpawn.Code) == false ? $"{Path.GetFileName(refSpawn.Script)}:{refSpawn.Line}  {refSpawn.Code}" : $"{refSpawn.Owner} 안의 Instantiate",
                Fix = bBurst == true
                    ? "한 프레임에 다 만들지 말고 프레임당 N개씩 나눠 만든다 (로딩 화면 동안 · UniTask.Yield)\n만든 직후 Awake 가 무거운 자식(피드백 · 셰이커 · 콜라이더)을 프리팹에서 빼거나 필요할 때 켠다"
                    : "자주 만드는 것이면 오브젝트 풀에서 꺼내 쓰고 다 쓰면 돌려준다 (판 시작 전에 채워 둔다)",
                Impact = refSpawn.MaxFrameMs / 10.0f,
            };

            if (string.IsNullOrEmpty(refSpawn.Script) == false)
                AddLink(refFind, refSpawn.Script, refSpawn.Line, refSpawn.Owner);

            _listOut.Add(refFind);
        }
    }

    // 그 메서드 → 같은 파일에서 부르는 메서드를 CALL_SEARCH_DEPTH 단계까지 내려가며 패턴이 맞는 첫 줄
    private static int FindCallLine(string _strPath, string _strMethod, Regex _refPattern, out string _strCode)
    {
        _strCode = "";
        ScriptFile refFile = LoadScript(_strPath);
        if (refFile == null || refFile.Methods.ContainsKey(_strMethod) == false)
            return 0;

        List<string> listQueue = new List<string> { _strMethod };
        HashSet<string> hashSeen = new HashSet<string> { _strMethod };
        for (int depth = 0; depth <= CALL_SEARCH_DEPTH && listQueue.Count > 0; ++depth)
        {
            List<string> listNext = new List<string>();
            for (int m = 0; m < listQueue.Count; ++m)
            {
                Vector2Int vRange = refFile.Methods[listQueue[m]];
                for (int i = vRange.x + 1; i <= vRange.y && i < refFile.Lines.Length; ++i)
                {
                    string strLine = m_refString.Replace(StripComment(refFile.Lines[i]), "\"\"");
                    if (_refPattern.IsMatch(strLine) == true)
                    {
                        _strCode = refFile.Lines[i].Trim();
                        return i + 1;
                    }

                    MatchCollection refCalls = m_refCall.Matches(strLine);
                    for (int c = 0; c < refCalls.Count; ++c)
                    {
                        string strCallee = refCalls[c].Groups[1].Value;
                        if (refFile.Methods.ContainsKey(strCallee) == true && hashSeen.Add(strCallee) == true)
                            listNext.Add(strCallee);
                    }
                }
            }

            listQueue = listNext;
        }

        return 0;
    }

    // ───────────── 누가 그 에셋을 쓰나 ─────────────

    // Resources 폴더면 그 이름을 읽는 Resources.Load 줄, 아니면 그 에셋을 쓰는 (외부 에셋 폴더 밖) 프리팹 · 빌드 씬
    private static string WhoUses(string _strAssetPath, out string _strWhoPath, out int _iLine)
    {
        _strWhoPath = "";
        _iLine = 0;
        if (string.IsNullOrEmpty(_strAssetPath) == true)
            return "";

        if (_strAssetPath.Contains("/Resources/") == true)
        {
            string strName = Path.GetFileNameWithoutExtension(_strAssetPath);
            foreach (KeyValuePair<string, string> tPair in m_hashScriptPath)
            {
                ScriptFile refFile = LoadScript(tPair.Value);
                if (refFile == null)
                    continue;

                for (int i = 0; i < refFile.Lines.Length; ++i)
                {
                    string strLine = refFile.Lines[i];
                    if (m_refResourcesLoad.IsMatch(strLine) == true && strLine.Contains(strName) == true)
                    {
                        _strWhoPath = tPair.Value;
                        _iLine = i + 1;
                        return $"Resources.Load — {Path.GetFileName(tPair.Value)}:{i + 1}";
                    }
                }
            }

            return "Resources 폴더 (부르는 줄은 이름으로 못 찾음 — 경로를 문자열로 조립하는 곳을 본다)";
        }

        BuildDependencyIndex();
        string strPrefab = "";
        string strScene = "";
        foreach (KeyValuePair<string, HashSet<string>> tPair in m_hashDeps)
        {
            if (tPair.Value.Contains(_strAssetPath) == false)
                continue;

            if (tPair.Key.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) == true && strPrefab.Length == 0)
                strPrefab = tPair.Key;
            else if (tPair.Key.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) == true && strScene.Length == 0)
                strScene = tPair.Key;
        }

        if (strPrefab.Length > 0)
        {
            _strWhoPath = strPrefab;
            return $"프리팹 {Path.GetFileName(strPrefab)}{(strScene.Length > 0 ? $" (씬 {Path.GetFileNameWithoutExtension(strScene)} 에도)" : "")} — 판 도중 이 프리팹을 만들 때 올라온다";
        }

        if (strScene.Length > 0)
        {
            _strWhoPath = strScene;
            return $"씬 {Path.GetFileNameWithoutExtension(strScene)} — 처음엔 꺼져 있다가 켜질 때 GPU 로 올라왔을 수 있다";
        }

        return "쓰는 프리팹 · 씬을 못 찾음 (외부 에셋 폴더 안 · Addressables · 코드가 만든 것)";
    }

    // 빌드 씬 + 우리 프리팹(외부 에셋 폴더 밖)의 의존성 — 진단 한 번에 한 번만 모은다
    private static void BuildDependencyIndex()
    {
        if (m_hashDeps != null)
            return;

        m_hashDeps = new Dictionary<string, HashSet<string>>();
        EditorBuildSettingsScene[] arrScene = EditorBuildSettings.scenes;
        for (int i = 0; i < arrScene.Length; ++i)
        {
            if (arrScene[i].enabled == true)
                m_hashDeps[arrScene[i].path] = new HashSet<string>(AssetDatabase.GetDependencies(arrScene[i].path, true));
        }

        string[] arrGuid = AssetDatabase.FindAssets("t:Prefab", new[] { "Assets" });
        for (int i = 0; i < arrGuid.Length; ++i)
        {
            string strPath = AssetDatabase.GUIDToAssetPath(arrGuid[i]);
            if (strPath.StartsWith(IMPORTS_FOLDER, StringComparison.OrdinalIgnoreCase) == true || strPath.Contains("/Plugins/") == true || IsStudio(strPath) == true)
                continue;

            m_hashDeps[strPath] = new HashSet<string>(AssetDatabase.GetDependencies(strPath, true));
        }
    }

    // ───────────── 비교 도우미 ─────────────

    // 뒤 조사에만 있는 에셋 (종류 + 이름으로 같은 것을 본다) — 큰 순서
    private static List<PerfAssetRow> NewAssets(PerfCensus _refBefore, PerfCensus _refAfter)
    {
        HashSet<string> hashBefore = new HashSet<string>();
        for (int i = 0; i < _refBefore.Assets.Count; ++i)
            hashBefore.Add(_refBefore.Assets[i].Type + "/" + _refBefore.Assets[i].Name);

        List<PerfAssetRow> listOut = new List<PerfAssetRow>();
        for (int i = 0; i < _refAfter.Assets.Count; ++i)
        {
            PerfAssetRow refRow = _refAfter.Assets[i];
            if (refRow.Type == nameof(Material) || hashBefore.Contains(refRow.Type + "/" + refRow.Name) == true)
                continue;

            listOut.Add(refRow);
        }

        listOut.Sort((_refA, _refB) => (_refB.Bytes * Mathf.Max(1, _refB.Copies)).CompareTo(_refA.Bytes * Mathf.Max(1, _refA.Copies)));
        return listOut;
    }

    private static List<PerfDoctorGrowth> ObjectDeltas(PerfCensus _refBefore, PerfCensus _refAfter, int _iMin)
    {
        Dictionary<string, int> hashBefore = new Dictionary<string, int>();
        for (int i = 0; i < _refBefore.Objects.Count; ++i)
            hashBefore[_refBefore.Objects[i].Name] = _refBefore.Objects[i].Count;

        List<PerfDoctorGrowth> listOut = new List<PerfDoctorGrowth>();
        for (int i = 0; i < _refAfter.Objects.Count; ++i)
        {
            PerfNameCount refObj = _refAfter.Objects[i];
            hashBefore.TryGetValue(refObj.Name, out int iBefore);
            if (refObj.Count - iBefore >= _iMin)
                listOut.Add(new PerfDoctorGrowth { Name = refObj.Name, Start = iBefore, End = refObj.Count });
        }

        listOut.Sort((_refA, _refB) => (_refB.End - _refB.Start).CompareTo(_refA.End - _refA.Start));
        return listOut;
    }

    // 종류별 합계 차이 (텍스처 +683MB · 메시 +163MB …) — 목록 밖 에셋까지 다 센 숫자다
    private static string TypeDeltaText(PerfCensus _refBefore, PerfCensus _refAfter)
    {
        List<KeyValuePair<string, float>> listDelta = new List<KeyValuePair<string, float>>();
        for (int i = 0; i < _refAfter.Totals.Count; ++i)
        {
            PerfTypeTotal refTotal = _refAfter.Totals[i];
            float fBefore = TotalMB(_refBefore, refTotal.Type);
            float fDelta = refTotal.Bytes / MB - fBefore;
            if (Mathf.Abs(fDelta) >= 1.0f)
                listDelta.Add(new KeyValuePair<string, float>(refTotal.Type, fDelta));
        }

        listDelta.Sort((_tA, _tB) => Mathf.Abs(_tB.Value).CompareTo(Mathf.Abs(_tA.Value)));
        StringBuilder refText = new StringBuilder("종류별 ");
        for (int i = 0; i < listDelta.Count && i < 4; ++i)
        {
            if (i > 0)
                refText.Append(" · ");

            refText.Append($"{TypeWord(listDelta[i].Key)} {listDelta[i].Value:+0;-0}MB");
        }

        return listDelta.Count > 0 ? refText.ToString() : "종류별 합계는 거의 그대로";
    }

    private static string TypeWord(string _strType)
    {
        switch (_strType)
        {
            case nameof(Texture2D):
                return "텍스처";
            case nameof(RenderTexture):
                return "렌더 텍스처";
            case nameof(Mesh):
                return "메시";
            case nameof(AudioClip):
                return "소리";
            case nameof(AnimationClip):
                return "애니메이션";
            case nameof(Shader):
                return "셰이더";
            default:
                return _strType;
        }
    }

    private static void AppendAssetCause(StringBuilder _refCause, List<PerfAssetRow> _listNew, string _strHead)
    {
        if (_listNew.Count == 0)
            return;

        StringBuilder refLine = new StringBuilder(_strHead);
        for (int i = 0; i < _listNew.Count && i < SHOW_ASSETS; ++i)
        {
            if (i > 0)
                refLine.Append(" · ");

            refLine.Append($"{_listNew[i].Name} {Bytes(_listNew[i].Bytes * Mathf.Max(1, _listNew[i].Copies))} ({AssetShape(_listNew[i])})");
        }

        AppendLine(_refCause, refLine.ToString());
    }

    private static string AssetShape(PerfAssetRow _refRow)
    {
        if (_refRow.Width > 0)
            return $"{_refRow.Width}×{_refRow.Height} {_refRow.Format}";

        if (_refRow.Vertices > 0)
            return $"정점 {_refRow.Vertices / 1000}K";

        if (_refRow.Length > 0.0f)
            return $"{_refRow.Length:F0}초 {_refRow.LoadType}";

        return _refRow.Type;
    }

    // 새로 올라온 에셋 중 반입 설정으로 줄일 수 있는 것 — 진단 창 '자동 개선' 이 같은 기준으로 고친다
    private static void AppendAssetFixes(StringBuilder _refFix, List<PerfAssetRow> _listNew)
    {
        int iHuge = 0;
        float fHugeMB = 0.0f;
        int iRaw = 0;
        float fRawMB = 0.0f;
        int iAudio = 0;
        float fAudioMB = 0.0f;
        for (int i = 0; i < _listNew.Count; ++i)
        {
            PerfAssetRow refRow = _listNew[i];
            float fMB = refRow.Bytes * Mathf.Max(1, refRow.Copies) / MB;
            if (refRow.Width > 0 && Mathf.Max(refRow.Width, refRow.Height) >= 4096)
            {
                ++iHuge;
                fHugeMB += fMB * (1.0f - 4194304.0f / ((float)refRow.Width * refRow.Height));
            }
            else if (refRow.Width > 0 && IsUncompressed(refRow.Format) == true && refRow.Bytes >= MB)
            {
                ++iRaw;
                fRawMB += fMB * 0.75f;
            }
            else if (refRow.Type == nameof(AudioClip) && refRow.LoadType == nameof(AudioClipLoadType.DecompressOnLoad) && refRow.Length >= 10.0f)
            {
                ++iAudio;
                fAudioMB += fMB * 0.8f;
            }
        }

        if (iHuge > 0)
            AppendLine(_refFix, $"4096 이상 텍스처 {iHuge}장 → Max Size 2048 로 약 {fHugeMB:F0}MB 준다 — 진단 창 '자동 개선' 에서 바로 고칠 수 있다");

        if (iRaw > 0)
            AppendLine(_refFix, $"압축 안 된 텍스처 {iRaw}장 → 압축 켜면 약 {fRawMB:F0}MB 준다 — '자동 개선'");

        if (iAudio > 0)
            AppendLine(_refFix, $"풀어서 올린 긴 소리 {iAudio}개 → Streaming 으로 약 {fAudioMB:F0}MB 준다 — '자동 개선'");
    }

    private static void AddAssetLinks(PerfDoctorFinding _refFind, List<PerfAssetRow> _listNew)
    {
        for (int i = 0; i < _listNew.Count && _refFind.Links.Count < MAX_LINKS; ++i)
        {
            string strPath = FindAssetPath(_listNew[i]);
            if (string.IsNullOrEmpty(strPath) == false)
                AddPathLink(_refFind, strPath, $"{_listNew[i].Name} · {Bytes(_listNew[i].Bytes * Mathf.Max(1, _listNew[i].Copies))} · {AssetShape(_listNew[i])}");
        }
    }

    private static void AddSpawnLink(PerfDoctorFinding _refFind, PerfDoctorReport _refReport)
    {
        PerfDoctorSpawn refSpawn = BiggestSpawn(_refReport);
        if (refSpawn != null && string.IsNullOrEmpty(refSpawn.Script) == false)
            AddLink(_refFind, refSpawn.Script, refSpawn.Line, refSpawn.Owner);
    }

    private static void AddSceneLink(PerfDoctorFinding _refFind, string _strScene)
    {
        EditorBuildSettingsScene[] arrScene = EditorBuildSettings.scenes;
        for (int i = 0; i < arrScene.Length; ++i)
        {
            if (Path.GetFileNameWithoutExtension(arrScene[i].path) == _strScene)
            {
                AddPathLink(_refFind, arrScene[i].path, $"씬 {_strScene}");
                return;
            }
        }
    }

    // 스크립트가 아닌 에셋 · 씬 링크 (줄 없음) — AddLink 는 스크립트 줄을 읽으려 해서 따로 둔다
    private static void AddPathLink(PerfDoctorFinding _refFind, string _strPath, string _strLabel)
    {
        if (_refFind.Links.Count >= MAX_LINKS || string.IsNullOrEmpty(_strPath) == true)
            return;

        for (int i = 0; i < _refFind.Links.Count; ++i)
        {
            if (_refFind.Links[i].Path == _strPath)
                return;
        }

        _refFind.Links.Add(new PerfDoctorLink { Label = _strLabel, Path = _strPath, Line = 0, Code = "" });
    }

    private static PerfDoctorSpawn BiggestSpawn(PerfDoctorReport _refReport)
    {
        PerfDoctorSpawn refBest = null;
        for (int i = 0; i < _refReport.SpawnTop.Count; ++i)
        {
            if (refBest == null || _refReport.SpawnTop[i].MaxFrameCalls > refBest.MaxFrameCalls)
                refBest = _refReport.SpawnTop[i];
        }

        return refBest != null && refBest.MaxFrameCalls >= 10 ? refBest : null;
    }

    private static string GrowthText(List<PerfDoctorGrowth> _listGrowth, int _iMax)
    {
        StringBuilder refText = new StringBuilder();
        for (int i = 0; i < _listGrowth.Count && i < _iMax; ++i)
        {
            if (i > 0)
                refText.Append(" · ");

            refText.Append($"{_listGrowth[i].Name} ×{_listGrowth[i].End - _listGrowth[i].Start}");
        }

        return refText.ToString();
    }

    private static string ShortName(string _strMarker)
    {
        int iParen = _strMarker.IndexOf('(');
        return iParen > 0 ? _strMarker.Substring(0, iParen) : _strMarker;
    }
}
