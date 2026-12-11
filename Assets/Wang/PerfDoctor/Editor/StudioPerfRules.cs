using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

/*///////////////////////////////////////////
            StudioPerfRules
기능 : 분석 숫자 → 진단 (무엇이 문제 · 근거 · 원인 · 개선 방향 · 바로 가기)
       ① 프레임: 범주별 시간 · 가장 비싼 마커 · 끊김 원인  ② GC: 어느 스크립트 어느 줄이 매 프레임 할당하나
       ③ 메모리: 압축 안 된 · 너무 큰 · Read/Write · 중복 에셋, 계속 늘어나는 오브젝트 · 힙
       스크립트 줄은 콜스택(정확) → 없으면 그 메서드 본문의 정적 검사(의심 줄)로 찾는다
       기준: 게임 중 매 프레임 할당 0 · 목표 프레임(PerfDoctorEnv.TargetMs)
 *///////////////////////////////////////////

public static partial class StudioPerfRules
{
    public const string SEV_CRITICAL = "critical";
    public const string SEV_WARNING = "warning";
    public const string SEV_INFO = "info";
    public const string SEV_GOOD = "good";

    private const float KB = 1024.0f;
    private const float MB = 1024.0f * 1024.0f;
    private const int MAX_LINKS = 6;
    private const int NEAR_LINES = 3;

    // ───────────── 정적 검사 규칙 (핫 메서드 본문 한 줄씩) ─────────────

    private sealed class ScanRule
    {
        public readonly Regex Pattern;
        public readonly string Title;
        public readonly string Fix;
        public readonly bool Gc;
        public readonly bool Cpu;

        public ScanRule(string _strPattern, string _strTitle, string _strFix, bool _bGc, bool _bCpu)
        {
            Pattern = new Regex(_strPattern, RegexOptions.Compiled | RegexOptions.CultureInvariant);
            Title = _strTitle;
            Fix = _strFix;
            Gc = _bGc;
            Cpu = _bCpu;
        }
    }

    private sealed class Suspect
    {
        public string Path;
        public int Line;
        public string Code;
        public ScanRule Rule;
    }

    private sealed class ScriptFile
    {
        public string Path;
        public string[] Lines;
        public bool UsesLinq;
        public readonly Dictionary<string, Vector2Int> Methods = new Dictionary<string, Vector2Int>();
    }

    private static readonly ScanRule m_refRuleMaterial = new ScanRule(@"\.materials?\b", "재질 복제(.material)", "sharedMaterial 로 읽고, 바꿀 값은 MaterialPropertyBlock", true, true);
    private static readonly ScanRule m_refRuleLinq = new ScanRule(@"(?<!\b(Mathf|Math|Vector[234]|Color))\.(Where|Select|SelectMany|Any|All|First|FirstOrDefault|Last|OrderBy|OrderByDescending|GroupBy|ToDictionary|Sum|Max|Min|Count|Distinct|Contains)\s*\(", "LINQ", "게임플레이 코드에서 LINQ 금지 — 인덱스 for 로", true, true);

    // 위가 더 흔한 범인 — 한 줄에 여러 개가 맞으면 위의 것 하나만
    private static readonly ScanRule[] m_arrRule =
    {
        new ScanRule(@"\b(Instantiate|Destroy)\s*[<(]", "플레이 중 생성 · 파괴", "오브젝트 풀에서 꺼내 쓰고, 다 쓰면 Destroy 대신 풀로 돌려준다", true, true),
        new ScanRule(@"\bnew\s+(List|Dictionary|HashSet|Queue|Stack|LinkedList|SortedList|SortedDictionary|StringBuilder)\s*<?", "매번 새 컬렉션", "필드로 한 번 만들고 Clear() 해서 다시 쓴다", true, false),
        new ScanRule(@"\bnew\s+[A-Za-z_][\w\.]*\s*\[\s*[^\]\s]", "매번 새 배열", "필드 배열을 미리 만들어 다시 쓴다 (Physics 는 *NonAlloc)", true, false),
        new ScanRule(@"\$""|""\s*\+|\+\s*""|\bstring\.(Format|Concat|Join)\s*\(", "문자열 만들기", "값이 바뀔 때만 만든다 · TMP 는 SetText(\"{0}\", 값) · 로그용이면 지운다", true, false),
        new ScanRule(@"\.ToString\s*\(", "ToString", "값이 바뀔 때만 문자열로 바꾼다 (숫자 표시는 SetText(\"{0}\", 값))", true, false),
        new ScanRule(@"\.(Split|Substring|Replace|ToUpper|ToLower|Trim)\s*\(", "문자열 함수", "매 프레임 부르지 말고 결과를 캐싱한다", true, false),
        new ScanRule(@"\.To(Array|List)\s*\(", "복사본 만들기", "복사하지 말고 원본을 인덱스 for 로 읽는다", true, false),
        new ScanRule(@"=>", "람다(클로저)", "지역 변수를 잡는 람다는 부를 때마다 할당 — 메서드를 필드 델리게이트로 한 번 만들어 둔다", true, false),
        new ScanRule(@"\bStartCoroutine\s*\(|\bnew\s+WaitFor\w+", "코루틴", "UniTask 로 바꾼다 — 코루틴 · WaitFor 객체를 매번 만들지 않는다", true, true),
        new ScanRule(@"\bDebug\.Log\w*\s*\(", "로그", "로그는 문자열 · 스택을 만든다 — 지우거나 [Conditional(\"UNITY_EDITOR\")] 래퍼로", true, true),
        new ScanRule(@"\.tag\s*[!=]=", "tag 비교", "tag 읽기는 문자열 할당 — CompareTag 또는 레이어마스크", true, true),
        new ScanRule(@"\b(gameObject|transform)\.name\b", "name 읽기", "name 은 읽을 때마다 문자열 할당 — 캐싱한다", true, false),
        new ScanRule(@"\bPhysics2?D?\.(RaycastAll|OverlapSphere|OverlapBox|OverlapCapsule|SphereCastAll|CapsuleCastAll|BoxCastAll|OverlapCircleAll|OverlapAreaAll|OverlapPointAll|CircleCastAll|LinecastAll)\s*\(", "할당하는 물리 쿼리", "*NonAlloc + 미리 만든 버퍼 — physics 스킬", true, true),
        new ScanRule(@"\bAddComponent\s*<", "AddComponent", "프리팹에 미리 붙여 두고 켜고 끈다", true, true),
        new ScanRule(@"\bnew\s+(?!(Vector[234](Int)?|Quaternion|Color(32)?|Rect(Int)?|Bounds(Int)?|Ray(2D)?|Matrix4x4|LayerMask|Keyframe|Plane|RaycastHit2?D?|ContactFilter2D|TimeSpan|DateTime|CancellationToken|Guid|KeyValuePair|ValueTuple|Unit|NativeArray|NativeList|JobHandle|float[234]|int[234]|quaternion|Span|ReadOnlySpan|ProfilerMarker|List|Dictionary|HashSet|Queue|Stack|StringBuilder|WaitFor\w*)\b)([A-Z]\w*)\s*\(", "객체 만들기", "클래스라면 매번 힙 할당 — 필드로 한 번 만들어 값만 바꾼다 (값 묶음은 struct)", true, false),
        new ScanRule(@"\bGetComponents?(InChildren|InParent)?\s*[<(]", "GetComponent 반복", "Awake 에서 한 번 찾아 필드에 둔다", true, true),
        new ScanRule(@"\bCamera\.main\b", "Camera.main", "Awake 에서 캐싱한다", false, true),
        new ScanRule(@"\b(GameObject\.Find\w*|FindObjectOfType|FindObjectsOfType|FindObjectsByType|FindFirstObjectByType|FindAnyObjectByType)\s*[<(]", "씬 전체 찾기", "[SerializeField] 참조나 Awake 캐싱으로 — 매 프레임 씬을 뒤지지 않는다", true, true),
        m_refRuleMaterial,
        new ScanRule(@"\.text\s*=", "매 프레임 텍스트", "값이 바뀔 때만 바꾼다 (R3 ReactiveProperty 구독) — 바꿀 때마다 캔버스가 다시 그려진다", true, true),
        new ScanRule(@"\b(SendMessage|BroadcastMessage)\s*\(", "SendMessage", "직접 참조나 R3 Subject 로", true, true),
        new ScanRule(@"\bResources\.Load\w*\s*\(", "플레이 중 로드", "시작할 때 미리 로드한다 (Addressables 프리워밍)", true, true),
        m_refRuleLinq,
    };

    private static readonly Regex m_refMethodSig = new Regex(
        @"^\s*(?:\[[^\]]*\]\s*)*(?:(?:public|private|protected|internal|static|override|virtual|abstract|async|sealed|new|unsafe|extern|partial)\s+)*(?!(?:return|new|else|if|for|foreach|while|switch|using|lock|catch|await|throw|case|var)\b)[\w<>\[\],\.\?]+\s+(\w+)\s*(?:<[^>()]*>)?\s*\(",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex m_refCall = new Regex(@"\b([A-Z]\w*)\s*\(", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex m_refString = new Regex(@"""(?:\\.|[^""\\])*""|'(?:\\.|[^'\\])'", RegexOptions.Compiled);

    private static readonly Regex m_refOnGui = new Regex(@"\bvoid\s+OnGUI\s*\(", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly string[] m_arrOneTimeHitch = { "Mono.JIT", "Loading.", "Shader.", "CreateGPUProgram", "Preload", "AsyncUpload", "Resources.Load", "AssetBundle" };
    private static Dictionary<string, string> m_hashScriptPath = null;
    private static readonly Dictionary<string, ScriptFile> m_hashFile = new Dictionary<string, ScriptFile>();

    // ───────────── 진입점 ─────────────

    public static void Diagnose(PerfDoctorReport _refReport, StudioPerfAnalyzer _refAnalyzer)
    {
        BuildScriptIndex();
        m_hashFile.Clear();
        m_hashDeps = null;
        AnnotateMarkers(_refReport);
        AnnotateGc(_refReport);
        AnnotateSpawns(_refReport);

        ToolNote(_refReport, _refAnalyzer);
        List<PerfDoctorFinding> listOut = _refReport.Findings;
        FrameFinding(_refReport, listOut);
        HitchFinding(_refReport, listOut);
        GcFindings(_refReport, listOut);
        BigAllocFinding(_refReport, _refAnalyzer, listOut);
        CategoryFindings(_refReport, listOut);
        RenderFinding(_refReport, listOut);
        GrowthFindings(_refReport, listOut);
        SceneLoadFindings(_refReport, listOut);
        SpawnFindings(_refReport, listOut);
        BotFindings(_refReport, listOut);
        AssetFindings(_refReport, listOut);
        MaterialInstanceFinding(_refReport, listOut);

        int iBad = 0;
        for (int i = 0; i < listOut.Count; ++i)
        {
            if (listOut[i].Severity == SEV_CRITICAL || listOut[i].Severity == SEV_WARNING)
                ++iBad;
        }

        if (iBad == 0)
        {
            listOut.Add(new PerfDoctorFinding
            {
                Severity = SEV_GOOD,
                Area = "전체",
                Title = "목표 안에서 돈다",
                Evidence = $"p95 {Ms(_refReport.Stats.FrameP95Ms)} (목표 {Ms(_refReport.TargetMs)}) · GC {Bytes(_refReport.Stats.GcAvgBytes)}/프레임 · 끊김 {_refReport.Stats.Hitches}번",
                Cause = "큰 문제를 찾지 못했다",
                Fix = "콘텐츠가 늘 때마다(적 수 · 이펙트 · UI) 다시 돌려 숫자를 비교한다",
            });
        }

        listOut.Sort(CompareFinding);
        for (int i = 0; i < listOut.Count; ++i)
        {
            if (listOut[i].Severity == SEV_CRITICAL)
                ++_refReport.Stats.Critical;
            else if (listOut[i].Severity == SEV_WARNING)
                ++_refReport.Stats.Warning;
            else if (listOut[i].Severity == SEV_INFO)
                ++_refReport.Stats.Info;
        }
    }

    // 측정 · 개발 도구 몫을 뺐다는 것을 보고서 머리에 남긴다 (숫자가 Profiler 창과 다른 이유)
    private static void ToolNote(PerfDoctorReport _refReport, StudioPerfAnalyzer _refAnalyzer)
    {
        PerfDoctorSummary refSum = _refReport.Stats;
        if (refSum.ToolMsAvg < 0.01f && refSum.ToolGcAvgBytes < 1.0f)
            return;

        string strWho = _refAnalyzer.ImguiIsTool == true ? "측정 도구(프로파일러 · 개발용 OnGUI 표시)" : "측정 도구(프로파일러 등)";
        string strNote = $"{strWho}가 쓴 프레임당 {Ms(refSum.ToolMsAvg)} · {Bytes(refSum.ToolGcAvgBytes)} 는 프레임 · GC 숫자에서 뺐다 — 출시 빌드엔 없다";
        _refReport.Notes = string.IsNullOrEmpty(_refReport.Notes) == true ? strNote : _refReport.Notes + "\n" + strNote;
    }

    // 게임 코드(Editor · 도구 폴더 · Plugins 밖)에서 OnGUI 를 가진 스크립트 — 있으면 IMGUI 할당은 게임 몫이다
    public static List<string> FindRuntimeOnGui()
    {
        List<string> listOut = new List<string>();
        string[] arrGuid = AssetDatabase.FindAssets("t:MonoScript", new[] { "Assets" });
        for (int i = 0; i < arrGuid.Length; ++i)
        {
            string strPath = AssetDatabase.GUIDToAssetPath(arrGuid[i]);
            if (strPath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) == false || strPath.Contains("/Editor/") == true || strPath.Contains("/Plugins/") == true || IsStudio(strPath) == true)
                continue;

            string strFull = Path.GetFullPath(Path.Combine(Application.dataPath, "..", strPath));
            if (File.Exists(strFull) == true && m_refOnGui.IsMatch(File.ReadAllText(strFull)) == true)
                listOut.Add(strPath);
        }

        return listOut;
    }

    private static int CompareFinding(PerfDoctorFinding _refA, PerfDoctorFinding _refB)
    {
        int iA = SeverityRank(_refA.Severity);
        int iB = SeverityRank(_refB.Severity);
        if (iA != iB)
            return iA.CompareTo(iB);

        return _refB.Impact.CompareTo(_refA.Impact);
    }

    private static int SeverityRank(string _strSeverity)
    {
        switch (_strSeverity)
        {
            case SEV_CRITICAL:
                return 0;
            case SEV_WARNING:
                return 1;
            case SEV_INFO:
                return 2;
            default:
                return 3;
        }
    }

    // ───────────── 프레임 ─────────────

    private static void FrameFinding(PerfDoctorReport _refReport, List<PerfDoctorFinding> _listOut)
    {
        PerfDoctorSummary refSum = _refReport.Stats;
        float fTarget = _refReport.TargetMs;
        if (refSum.FrameP95Ms <= fTarget * 1.05f)
            return;

        bool bGpu = refSum.WaitAvgMs > fTarget * 0.3f && WorkMs(_refReport) < fTarget;
        PerfDoctorFinding refFind = new PerfDoctorFinding
        {
            Severity = refSum.FrameP95Ms > fTarget * 1.5f ? SEV_CRITICAL : SEV_WARNING,
            Area = "프레임",
            Title = bGpu == true ? "프레임이 느리다 — CPU 가 아니라 GPU(그리기)를 기다린다" : "프레임이 목표보다 느리다",
            Evidence = $"보통 {Ms(refSum.FrameP50Ms)} ({refSum.Fps:F0}fps) · 느린 5% {Ms(refSum.FrameP95Ms)} · 목표 {Ms(fTarget)} ({1000.0f / fTarget:F0}fps) · 목표를 넘은 프레임 {refSum.SlowFrames}/{_refReport.Frames - _refReport.WarmupFrames}",
            Impact = refSum.FrameP95Ms - fTarget,
        };

        // 원인: 범주 큰 순서 + 그 범주에서 가장 비싼 마커
        List<PerfDoctorCategory> listCat = new List<PerfDoctorCategory>(_refReport.CategoryAvg);
        listCat.Sort((_refA, _refB) => _refB.AvgMs.CompareTo(_refA.AvgMs));
        StringBuilder refCause = new StringBuilder();
        StringBuilder refFix = new StringBuilder();
        int iShown = 0;
        for (int i = 0; i < listCat.Count && iShown < 3; ++i)
        {
            if (listCat[i].AvgMs < 0.5f)
                break;

            if (iShown > 0)
                refCause.Append(" · ");

            refCause.Append($"{listCat[i].Name} {Ms(listCat[i].AvgMs)}");
            PerfDoctorMarker refTop = TopMarkerOf(_refReport, listCat[i].Name);
            if (refTop != null)
                refCause.Append($" (가장 큰 것 {refTop.Name} {Ms(refTop.AvgMs)})");

            AppendLine(refFix, $"{listCat[i].Name}: {CategoryFix(listCat[i].Name)}");
            if (refTop != null && string.IsNullOrEmpty(refTop.Script) == false)
                AddLink(refFind, refTop.Script, refTop.Line, refTop.Name);

            ++iShown;
        }

        refFind.Cause = $"프레임당 평균 {refCause}";
        refFind.Fix = refFix.ToString();
        _listOut.Add(refFind);
    }

    private static float WorkMs(PerfDoctorReport _refReport)
    {
        float fSum = 0.0f;
        for (int i = 0; i < _refReport.CategoryAvg.Count; ++i)
        {
            if (i != StudioPerfAnalyzer.CAT_WAIT)
                fSum += _refReport.CategoryAvg[i].AvgMs;
        }

        return fSum;
    }

    private static PerfDoctorMarker TopMarkerOf(PerfDoctorReport _refReport, string _strCategory)
    {
        for (int i = 0; i < _refReport.CpuTop.Count; ++i)
        {
            if (_refReport.CpuTop[i].Category == _strCategory)
                return _refReport.CpuTop[i];
        }

        return null;
    }

    private static string CategoryFix(string _strCategory)
    {
        switch (_strCategory)
        {
            case "스크립트":
                return "가장 비싼 스크립트의 Update 부터 — GetComponent · Find · LINQ · 문자열을 치우고, 매 프레임 할 필요 없는 일은 이벤트(R3)나 몇 프레임마다로. 대량 이동은 Job+Burst(jobs-burst 스킬)";
            case "렌더링":
                return "드로우콜을 줄인다 — SRP Batcher · 같은 재질 공유(.material 금지) · GPU Instancing · 스프라이트/UI 아틀라스 · 그림자 거리 · 포스트프로세싱 확인(urp-pipeline 스킬)";
            case "물리":
                return "Fixed Timestep 확인 · 레이어 충돌 매트릭스로 필요 없는 쌍 끄기 · 콜라이더 단순화 · NonAlloc 쿼리. 서로 판정하는 게 1500개를 넘으면 collider-system 스킬";
            case "애니메이션":
                return "Animator Culling Mode 를 Cull Update Transforms 로 · 화면 밖은 끄기 · 단순한 움직임은 Animator 대신 DOTween/셰이더";
            case "UI":
                return "캔버스를 갱신 빈도별로 나눈다(HUD/정적/팝업) · 매 프레임 text 나 레이아웃을 바꾸지 않는다 · 클릭 없는 그림은 Raycast Target 끄기";
            case "로딩":
                return "플레이 중에 에셋을 읽지 않는다 — 판 시작 전에 Addressables 프리워밍 · 풀 미리 채우기";
            case "GC":
                return "GC.Collect 는 할당이 쌓여서 생긴다 — 아래 GC 할당을 0 으로. Player Settings 의 Incremental GC 확인";
            case "대기":
                return "CPU 가 GPU · 수직 동기를 기다린다 — GPU 가 병목이면 해상도 · 렌더 스케일 · 포스트프로세싱 · 그림자 · 겹친 투명(파티클/UI) 오버드로우를 줄인다";
            default:
                return "아래 'CPU 상위' 표에서 이 범주의 마커를 본다 — Profiler 창에서 같은 이름으로 찾는다";
        }
    }

    // ───────────── 끊김 ─────────────

    private static void HitchFinding(PerfDoctorReport _refReport, List<PerfDoctorFinding> _listOut)
    {
        PerfDoctorSummary refSum = _refReport.Stats;
        if (refSum.Hitches == 0)
            return;

        float fPerMin = _refReport.Seconds > 0.0f ? refSum.Hitches * 60.0f / _refReport.Seconds : 0.0f;
        bool bOneTime = IsOneTimeHitch(_refReport);
        string strSeverity = SEV_WARNING;
        if (bOneTime == true)
            strSeverity = SEV_INFO;
        else if (refSum.Hitches >= 3 && fPerMin >= 6.0f)
            strSeverity = SEV_CRITICAL;

        PerfDoctorFinding refFind = new PerfDoctorFinding
        {
            Severity = strSeverity,
            Area = "프레임",
            Title = bOneTime == true ? "처음 한 번씩 끊긴다 (JIT · 로딩 · 셰이더 준비)" : "가끔 화면이 툭 끊긴다",
            Evidence = $"{Ms(_refReport.HitchMs)} 넘는 프레임 {refSum.Hitches}번 (분당 {fPerMin:F1}번) · 가장 긴 프레임 {Ms(refSum.FrameMaxMs)}",
            Impact = refSum.FrameMaxMs,
        };

        StringBuilder refCause = new StringBuilder("끊긴 프레임에서 가장 오래 걸린 것: ");
        StringBuilder refFix = new StringBuilder();
        HashSet<string> hashFix = new HashSet<string>();
        int iShown = Mathf.Min(4, _refReport.HitchCauses.Count);
        for (int i = 0; i < iShown; ++i)
        {
            PerfDoctorMarker refCauseMarker = _refReport.HitchCauses[i];
            if (i > 0)
                refCause.Append(" · ");

            bool bOwner = string.IsNullOrEmpty(refCauseMarker.Owner) == false && refCauseMarker.Owner != refCauseMarker.Name;
            refCause.Append($"{refCauseMarker.Name} {refCauseMarker.HitchCount}번(평균 {Ms(refCauseMarker.AvgMs)}){(bOwner == true ? " ← " + refCauseMarker.Owner : "")}");
            string strFix = HitchFix(refCauseMarker.Name);
            if (hashFix.Add(strFix) == true)
                AppendLine(refFix, $"{refCauseMarker.Name}: {strFix}");

            if (StudioPerfAnalyzer.IsScriptMarker(refCauseMarker.Name) == true && TryScript(refCauseMarker.Name, out string strPath, out string strMethod) == true)
                AddLink(refFind, strPath, MethodLine(strPath, strMethod), refCauseMarker.Name);
            else if (bOwner == true && TryScript(refCauseMarker.Owner, out string strOwnerPath, out string strOwnerMethod) == true)
            {
                // 엔진 마커(Instantiate.Copy 등)면 그것을 부른 게임 코드 줄로 — Instantiate 면 실제 Instantiate 줄까지 찾는다
                int iLine = refCauseMarker.Name.StartsWith("Instantiate", StringComparison.Ordinal) == true ? FindCallLine(strOwnerPath, strOwnerMethod, m_refInstantiateCall, out _) : 0;
                AddLink(refFind, strOwnerPath, iLine > 0 ? iLine : MethodLine(strOwnerPath, strOwnerMethod), refCauseMarker.Owner);
            }
        }

        if (iShown == 0)
            refCause.Append("기록이 없다");

        AppendLine(refFix, "프로파일러 창에서 그 프레임을 열어 보려면: 진단 창의 'Profiler 에서 보기'");
        refFind.Cause = refCause.ToString();
        refFind.Fix = refFix.ToString();
        _listOut.Add(refFind);
    }

    // 끊김의 주원인이 모두 "처음 한 번" 생기는 일인가 — 그러면 판 도중에 반복되는 끊김이 아니다
    private static bool IsOneTimeHitch(PerfDoctorReport _refReport)
    {
        if (_refReport.HitchCauses.Count == 0)
            return false;

        for (int i = 0; i < _refReport.HitchCauses.Count; ++i)
        {
            string strName = _refReport.HitchCauses[i].Name;
            bool bOneTime = false;
            for (int k = 0; k < m_arrOneTimeHitch.Length; ++k)
            {
                if (strName.StartsWith(m_arrOneTimeHitch[k], StringComparison.Ordinal) == true)
                    bOneTime = true;
            }

            if (bOneTime == false)
                return false;
        }

        return true;
    }

    private static string HitchFix(string _strMarker)
    {
        if (_strMarker == "Mono.JIT")
            return "처음 실행하는 메서드를 그 자리에서 기계어로 바꾼다(Mono JIT) — 첫 판 · 첫 등장에만 생긴다. 출시 빌드를 IL2CPP 로 하면 사라지고, Mono 로 낸다면 로딩 화면에서 그 코드를 한 번 미리 돌린다";
        if (_strMarker.StartsWith("GC.", StringComparison.Ordinal) == true)
            return "GC 수거 — 매 프레임 할당을 0 으로 만들면 사라진다 (Incremental GC 로 잘게 나눌 수도 있다)";
        if (Has(_strMarker, "Loading") == true || Has(_strMarker, "AsyncUpload") == true || Has(_strMarker, "Resources.Load") == true || Has(_strMarker, "AssetBundle") == true)
            return "플레이 중 에셋 로드 — 판 시작 전에 미리 로드한다 (Addressables 프리워밍)";
        if (Has(_strMarker, "Instantiate") == true || Has(_strMarker, "AwakeFromLoad") == true || Has(_strMarker, "Produce") == true)
            return "플레이 중 생성 — 오브젝트 풀을 시작할 때 채워 두고 꺼내 쓴다";
        if (Has(_strMarker, "Destroy") == true)
            return "플레이 중 파괴 — 풀로 돌려준다";
        if (Has(_strMarker, "Shader") == true || Has(_strMarker, "GPUProgram") == true)
            return "처음 그리는 셰이더 컴파일 — ShaderVariantCollection 으로 시작할 때 워밍업";
        if (Has(_strMarker, "Physics") == true)
            return "물리가 한 번에 몰린다 — 한꺼번에 생기는 콜라이더 · 큰 이동을 나눈다";
        if (Has(_strMarker, "Canvas") == true || Has(_strMarker, "Layout") == true)
            return "UI 전체 다시 그리기 — 큰 캔버스를 쪼개고 레이아웃 그룹을 줄인다";
        if (Has(_strMarker, "Texture") == true || Has(_strMarker, "Upload") == true)
            return "텍스처 올리기 — 미리 로드하고 크기를 줄인다";
        if (StudioPerfAnalyzer.IsScriptMarker(_strMarker) == true)
            return "이 스크립트가 가끔 무거운 일을 한 번에 한다 — 여러 프레임으로 나누거나(UniTask.Yield) 미리 계산해 둔다";

        return "Profiler 창에서 그 프레임을 열어 이 마커의 자식을 본다";
    }

    // ───────────── GC ─────────────

    private static void GcFindings(PerfDoctorReport _refReport, List<PerfDoctorFinding> _listOut)
    {
        PerfDoctorSummary refSum = _refReport.Stats;
        if (refSum.GcAvgBytes <= 0.0f || refSum.GcFramesPct < 20.0f)
            return;

        float fFps = _refReport.Seconds > 0.0f ? (_refReport.Frames - _refReport.WarmupFrames) / _refReport.Seconds : 60.0f;
        float fPerMinMB = refSum.GcAvgBytes * fFps * 60.0f / MB;
        PerfDoctorFinding refFind = new PerfDoctorFinding
        {
            Severity = refSum.GcAvgBytes >= 4.0f * KB ? SEV_CRITICAL : SEV_WARNING,
            Area = "GC",
            Title = "매 프레임 쓰레기(GC 할당)를 만든다",
            Evidence = $"프레임의 {refSum.GcFramesPct:F0}% 에서 할당 · 평균 {Bytes(refSum.GcAvgBytes)}/프레임 (분당 약 {fPerMinMB:F1}MB) · GC.Collect {refSum.GcCollects}번 ({Ms(refSum.GcCollectMs)}) — 규칙은 매 프레임 0",
            Impact = refSum.GcAvgBytes / 100.0f,
        };

        StringBuilder refCause = new StringBuilder("가장 많이 할당하는 곳: ");
        StringBuilder refFix = new StringBuilder();
        int iShown = 0;
        for (int i = 0; i < _refReport.GcTop.Count && iShown < 5; ++i)
        {
            PerfDoctorGcSite refSite = _refReport.GcTop[i];
            if (refSite.FramesPct < 20.0f || IsStudio(refSite.Script) == true)
                continue;

            if (iShown > 0)
                refCause.Append(" · ");

            refCause.Append($"{SiteName(refSite)} {Bytes(refSite.AvgBytes)}/프레임");
            AppendLine(refFix, $"{SiteName(refSite)}: {refSite.Fix}");
            if (string.IsNullOrEmpty(refSite.Script) == false)
                AddLink(refFind, refSite.Script, refSite.Line, refSite.Exact == true ? "할당한 줄" : "의심 줄");

            if (Has(refSite.Owner, "BeginGUI") == true)
            {
                List<string> listOnGui = FindRuntimeOnGui();
                for (int k = 0; k < listOnGui.Count; ++k)
                    AddLink(refFind, listOnGui[k], MethodLine(listOnGui[k], "OnGUI"), "OnGUI");
            }

            ++iShown;
        }

        if (iShown == 0)
            refCause.Append("매 프레임 도는 곳은 못 찾았다 — 아래 'GC 상위' 표 참고");

        refFind.Cause = refCause.ToString();
        refFind.Fix = refFix.ToString();
        _listOut.Add(refFind);
    }

    private static string SiteName(PerfDoctorGcSite _refSite)
    {
        if (string.IsNullOrEmpty(_refSite.Parent) == true || _refSite.Parent == _refSite.Owner)
            return _refSite.Owner;

        return $"{_refSite.Owner} › {_refSite.Parent}";
    }

    private static string ApiFix(string _strName)
    {
        if (string.IsNullOrEmpty(_strName) == true)
            return "";
        if (Has(_strName, "BeginGUI") == true || Has(_strName, "OnGUI") == true)
            return "OnGUI(IMGUI)가 있으면 매 프레임 할당한다 — 디버그 표시면 개발 빌드에서만 붙이고, 게임 화면은 UGUI · TMP 로";
        if (Has(_strName, "Instantiate") == true || Has(_strName, "AddComponent") == true)
            return "플레이 중 생성이 할당한다 — 오브젝트 풀에서 꺼내 쓴다";
        if (Has(_strName, "TMP") == true || Has(_strName, "TextMesh") == true || Has(_strName, "Text.") == true || Has(_strName, "SetText") == true)
            return "텍스처 · 메시 다시 만들기 — 글자가 바뀔 때만 text 를 바꾼다";
        if (Has(_strName, "Canvas") == true || Has(_strName, "Layout") == true || Has(_strName, "Graphic") == true)
            return "UI 다시 그리기 — 바뀌는 요소만 따로 캔버스에 두고, 바뀔 때만 건드린다";
        if (Has(_strName, "Raycast") == true || Has(_strName, "Overlap") == true || Has(_strName, "Physics") == true)
            return "결과 배열을 매번 만드는 쿼리 — *NonAlloc + 미리 만든 버퍼";
        if (Has(_strName, "Coroutine") == true || Has(_strName, "WaitFor") == true)
            return "코루틴 · Wait 객체 — UniTask 로 바꾼다";
        if (Has(_strName, "Debug.Log") == true || Has(_strName, "Logger") == true)
            return "로그가 문자열을 만든다 — 지운다";
        if (Has(_strName, "UniTask") == true)
            return "매 프레임 새 async 를 시작한다 — 루프 하나(await UniTask.Yield)로 바꾼다";
        if (Has(_strName, "DOTween") == true || Has(_strName, "Tween") == true)
            return "트윈을 매번 새로 만든다 — SetAutoKill(false) 로 만들어 두고 Restart";
        if (Has(_strName, "Observable") == true || Has(_strName, "Subscribe") == true || Has(_strName, "R3") == true)
            return "구독을 매 프레임 만든다 — Start 에서 한 번 구독(AddTo)";
        if (Has(_strName, "Animator") == true)
            return "Animator 파라미터를 문자열로 — Animator.StringToHash 로 static readonly int 캐싱";

        return "";
    }

    private static void BigAllocFinding(PerfDoctorReport _refReport, StudioPerfAnalyzer _refAnalyzer, List<PerfDoctorFinding> _listOut)
    {
        if (_refReport.Stats.GcMaxBytes < 256.0f * KB)
            return;

        int iFrame = _refAnalyzer.BiggestGcFrame(out string strSite);
        _listOut.Add(new PerfDoctorFinding
        {
            Severity = _refReport.Stats.GcMaxBytes >= MB ? SEV_WARNING : SEV_INFO,
            Area = "GC",
            Title = "한 프레임에 큰 할당이 한 번에 났다",
            Evidence = $"프레임 #{iFrame} 에서 {Bytes(_refReport.Stats.GcMaxBytes)}",
            Cause = string.IsNullOrEmpty(strSite) == true ? "그 프레임의 할당 위치를 못 찾았다" : $"그 프레임에서 가장 많이 할당한 곳: {strSite}",
            Fix = "판 도중이라면 시작 때 미리 만들어 둔다 (풀 · 배열 · 문자열)\n큰 할당 뒤엔 GC.Collect 가 따라와 끊김이 된다",
            Impact = _refReport.Stats.GcMaxBytes / MB,
        });
    }

    // 프레임이 목표 안이어도 한 범주가 예산의 30% 를 넘게 먹으면 미리 알린다
    private static void CategoryFindings(PerfDoctorReport _refReport, List<PerfDoctorFinding> _listOut)
    {
        int[] arrWatch = { StudioPerfAnalyzer.CAT_PHYSICS, StudioPerfAnalyzer.CAT_ANIM, StudioPerfAnalyzer.CAT_UI, StudioPerfAnalyzer.CAT_LOADING };
        for (int i = 0; i < arrWatch.Length; ++i)
        {
            if (arrWatch[i] >= _refReport.CategoryAvg.Count)
                continue;

            PerfDoctorCategory refCat = _refReport.CategoryAvg[arrWatch[i]];
            if (refCat.AvgMs < _refReport.TargetMs * 0.3f)
                continue;

            PerfDoctorMarker refTop = TopMarkerOf(_refReport, refCat.Name);
            PerfDoctorFinding refFind = new PerfDoctorFinding
            {
                Severity = refCat.AvgMs >= _refReport.TargetMs * 0.5f ? SEV_WARNING : SEV_INFO,
                Area = refCat.Name,
                Title = $"{refCat.Name}이(가) 프레임 예산을 많이 쓴다",
                Evidence = $"프레임당 {Ms(refCat.AvgMs)} — 목표 {Ms(_refReport.TargetMs)} 의 {refCat.AvgMs * 100.0f / _refReport.TargetMs:F0}%",
                Cause = refTop != null ? $"가장 큰 것 {refTop.Name} {Ms(refTop.AvgMs)} (프레임당 {refTop.CallsPerFrame:F0}번)" : "",
                Fix = CategoryFix(refCat.Name),
                Impact = refCat.AvgMs,
            };

            if (refTop != null && string.IsNullOrEmpty(refTop.Script) == false)
                AddLink(refFind, refTop.Script, refTop.Line, refTop.Name);

            _listOut.Add(refFind);
        }
    }

    private static void RenderFinding(PerfDoctorReport _refReport, List<PerfDoctorFinding> _listOut)
    {
        PerfDoctorSummary refSum = _refReport.Stats;
        float fDraw = Mathf.Max(refSum.DrawCallsAvg, refSum.BatchesAvg);
        if (fDraw < 1000.0f && refSum.SetPassAvg < 150.0f)
            return;

        _listOut.Add(new PerfDoctorFinding
        {
            Severity = fDraw >= 2000.0f || refSum.SetPassAvg >= 250.0f ? SEV_WARNING : SEV_INFO,
            Area = "렌더링",
            Title = "그리기 호출(드로우콜)이 많다",
            Evidence = $"드로우콜 평균 {refSum.DrawCallsAvg:F0} · 배치 {refSum.BatchesAvg:F0} · SetPass {refSum.SetPassAvg:F0} · 삼각형 {refSum.TrianglesAvg / 1000.0f:F0}K",
            Cause = "재질 · 메시 조합이 많거나 재질이 복제돼 배칭이 깨진다",
            Fix = "같은 재질을 공유한다 (renderer.material 금지 → MaterialPropertyBlock)\n반복 메시는 GPU Instancing · 스프라이트/UI 는 아틀라스\nURP 에셋에서 SRP Batcher 가 켜져 있는지 확인",
            Impact = fDraw / 1000.0f,
        });
    }

    // ───────────── 메모리 ─────────────

    private static void GrowthFindings(PerfDoctorReport _refReport, List<PerfDoctorFinding> _listOut)
    {
        // 씬을 불러왔으면 그 뒤부터 본다 — 씬 로딩분은 SceneLoadFindings 가 따로 낸다
        PerfCensus refStart = PlayBaseline(_refReport);
        string strFrom = CensusName(refStart);
        PerfCensus refEnd = _refReport.CensusEnd;
        if (refStart == null || refEnd == null || string.IsNullOrEmpty(refEnd.Label) == true || string.IsNullOrEmpty(refStart.Label) == true)
            return;

        Dictionary<string, int> hashStart = new Dictionary<string, int>();
        for (int i = 0; i < refStart.Objects.Count; ++i)
            hashStart[refStart.Objects[i].Name] = refStart.Objects[i].Count;

        int iMinStart = refStart.Objects.Count > 0 ? refStart.Objects[refStart.Objects.Count - 1].Count : 0;
        for (int i = 0; i < refEnd.Objects.Count; ++i)
        {
            PerfNameCount refObj = refEnd.Objects[i];
            if (hashStart.TryGetValue(refObj.Name, out int iStart) == false)
                iStart = 0;

            if (refObj.Count - iStart >= 10 && refObj.Count >= iStart * 1.5f)
                _refReport.Growth.Add(new PerfDoctorGrowth { Name = refObj.Name, Start = iStart, End = refObj.Count });
        }

        _refReport.Growth.Sort((_refA, _refB) => (_refB.End - _refB.Start).CompareTo(_refA.End - _refA.Start));
        int iGoGrowth = refEnd.GameObjects - refStart.GameObjects;

        // 프로파일러의 Game Object Count 로 앞 절반 · 뒤 절반을 나눠 본다 — 처음에만 늘고 멈췄으면 풀 채우기 · 화면 위 수일 뿐 누수가 아니다
        PerfDoctorSummary refSum = _refReport.Stats;
        ObjectsAfterBaseline(_refReport, refStart, out int iObjStart, out int iObjMid, out int iObjEnd);
        bool bCounter = iObjEnd > 0;
        int iFirstHalf = iObjMid - iObjStart;
        int iSecondHalf = iObjEnd - iObjMid;
        bool bStillGrowing = bCounter == false || iSecondHalf >= Mathf.Max(10, iObjMid / 20);
        string strHalves = bCounter == true ? $" · 앞 절반 {iFirstHalf:+#;-#;0} · 뒤 절반 {iSecondHalf:+#;-#;0}" : "";
        if (_refReport.Growth.Count > 0 && bStillGrowing == false)
        {
            _listOut.Add(new PerfDoctorFinding
            {
                Severity = SEV_INFO,
                Area = "메모리",
                Title = "오브젝트가 처음에 늘고 멈췄다 (풀 채우기 · 화면 위 수)",
                Evidence = $"GameObject {strFrom} {refStart.GameObjects} → 끝 {refEnd.GameObjects}{strHalves}",
                Cause = GrowthNames(_refReport),
                Fix = "뒤 절반에 더 늘지 않으니 누수는 아니다 — 판 도중 풀이 커진 것이면 풀의 미리 채우기 수를 이만큼으로 올려 판 시작 전에 만든다\n측정 초를 늘려 (60초 이상) 다시 봐도 멈춰 있는지 확인한다",
                Impact = 0.0f,
            });
        }
        else if (_refReport.Growth.Count > 0 || (bCounter == true && iSecondHalf >= 20 && iObjEnd - iObjStart >= 30))
        {
            _listOut.Add(new PerfDoctorFinding
            {
                Severity = iGoGrowth >= 500 ? SEV_CRITICAL : SEV_WARNING,
                Area = "메모리",
                Title = "오브젝트 수가 계속 늘어난다 (안 지우거나 풀이 없다)",
                Evidence = $"GameObject {strFrom} {refStart.GameObjects} → 끝 {refEnd.GameObjects} ({iGoGrowth:+#;-#;0}){strHalves} {(iMinStart > 0 ? $"· 시작 때 {iMinStart}개 미만인 이름은 0 으로 셌다" : "")}",
                Cause = _refReport.Growth.Count > 0 ? GrowthNames(_refReport) : "이름별로는 고르게 늘었다 — 아래 '늘어난 오브젝트' 표 참고",
                Fix = "Instantiate 한 것을 Destroy 하지 않거나, 비활성으로 두고 다시 새로 만든다\n자주 생기는 것(탄 · 이펙트 · 적 · 텍스트)은 풀에서 꺼내고 다 쓰면 풀로 돌려준다 — 풀 API 를 거치지 않고 SetActive(false) 만 하면 풀이 다시 쓰지 못한다\n판이 끝날 때 남은 것을 한 번에 정리한다",
                Impact = iGoGrowth,
            });
        }

        float fHeapGrowMB = (refEnd.MonoUsedBytes - refStart.MonoUsedBytes) / MB;
        if (fHeapGrowMB >= 5.0f)
        {
            bool bCollected = _refReport.Stats.GcCollects > 0;
            _listOut.Add(new PerfDoctorFinding
            {
                Severity = bCollected == true && fHeapGrowMB >= 20.0f ? SEV_CRITICAL : SEV_WARNING,
                Area = "메모리",
                Title = bCollected == true ? "GC 가 돌아도 관리 힙이 줄지 않는다 (누수 의심)" : "관리 힙이 계속 커진다",
                Evidence = $"관리 힙 {strFrom} {refStart.MonoUsedBytes / MB:F1}MB → 끝 {refEnd.MonoUsedBytes / MB:F1}MB (+{fHeapGrowMB:F1}MB) · GC.Collect {_refReport.Stats.GcCollects}번",
                Cause = bCollected == true ? "치우지 못하는 참조가 쌓인다 — static 목록 · 해제 안 한 구독(R3 Subscribe 에 AddTo 없음) · 캐시가 계속 커짐" : "매 프레임 할당이 쌓여 아직 수거 전이다 (위 GC 진단과 같은 원인)",
                Fix = "static 컬렉션 · 이벤트 구독의 해제 짝을 확인 (구독은 AddTo(this) 또는 OnDisable 에서 Dispose)\n오래 돌려 보려면 진단 창에서 측정 초를 늘린다\n정확한 객체는 Memory Profiler 패키지로 스냅샷 두 장(처음 · 나중)을 찍어 Compare",
                Impact = fHeapGrowMB,
            });
        }

        float fTotalGrowMB = (refEnd.TotalAllocatedBytes - refStart.TotalAllocatedBytes) / MB;
        if (fTotalGrowMB >= 50.0f && _refReport.Mode == "editor")
        {
            // 에디터는 프로파일러가 프레임 기록을 메모리에 들고 있다 (시험 프로젝트 실측: 2000 프레임에 +1.1GB) — 게임 몫과 못 가른다
            _listOut.Add(new PerfDoctorFinding
            {
                Severity = SEV_INFO,
                Area = "메모리",
                Title = "전체 메모리가 늘었다 (에디터 — 프로파일러 기록 몫이 섞임)",
                Evidence = $"{refStart.TotalAllocatedBytes / MB:F0}MB → {refEnd.TotalAllocatedBytes / MB:F0}MB (+{fTotalGrowMB:F0}MB)",
                Cause = "에디터 측정에서는 프로파일러가 기록한 프레임을 메모리에 들고 있어 이 숫자에 섞인다 — 게임이 늘린 것인지 알 수 없다",
                Fix = "게임 메모리는 '빌드로 정확하게' 로 잰다 (빌드는 기록을 파일로 내보내 섞이지 않는다)\n그 전까지는 위 '관리 힙' · '오브젝트 수' 숫자를 본다",
                Impact = 0.0f,
            });
        }
        else
        {
            MidPlayFinding(_refReport, _listOut);
        }
    }

    // 오브젝트 수의 앞 절반 · 뒤 절반 — 씬을 불러왔으면 마지막 '씬 …' 구간부터 (프로파일러 Game Object Count)
    private static void ObjectsAfterBaseline(PerfDoctorReport _refReport, PerfCensus _refBase, out int _iStart, out int _iMid, out int _iEnd)
    {
        PerfDoctorSummary refSum = _refReport.Stats;
        _iStart = refSum.ObjectsStart;
        _iMid = refSum.ObjectsMid;
        _iEnd = refSum.ObjectsEnd;
        float[] arrCount = _refReport.Series.GameObjects;
        string[] arrLabel = _refReport.Series.MarkLabels;
        if (_refBase == _refReport.CensusStart || arrCount == null || arrCount.Length == 0 || arrLabel == null)
            return;

        int iFrom = -1;
        for (int i = arrLabel.Length - 1; i >= 0; --i)
        {
            if (arrLabel[i].StartsWith(StudioPerfMarks.SCENE_MARK_PREFIX, StringComparison.Ordinal) == true && i < _refReport.Series.MarkFrames.Length)
            {
                iFrom = _refReport.Series.MarkFrames[i];
                break;
            }
        }

        if (iFrom < 0 || iFrom >= arrCount.Length - 2)
            return;

        _iStart = _refBase.GameObjects;
        _iMid = (int)arrCount[(iFrom + arrCount.Length) / 2];
        _iEnd = (int)arrCount[arrCount.Length - 1];
    }

    private static string GrowthNames(PerfDoctorReport _refReport)
    {
        StringBuilder refCause = new StringBuilder();
        int iShown = Mathf.Min(5, _refReport.Growth.Count);
        for (int i = 0; i < iShown; ++i)
        {
            PerfDoctorGrowth refGrow = _refReport.Growth[i];
            if (i > 0)
                refCause.Append(" · ");

            refCause.Append($"{refGrow.Name} {refGrow.Start}→{refGrow.End}");
        }

        return refCause.ToString();
    }

    private static void AssetFindings(PerfDoctorReport _refReport, List<PerfDoctorFinding> _listOut)
    {
        PerfCensus refEnd = _refReport.CensusEnd;
        if (refEnd == null || refEnd.Assets == null || refEnd.Assets.Count == 0)
            return;

        PerfDoctorFinding refUncompressed = NewAssetFinding("압축 안 된 텍스처", "GPU 메모리를 4~8배 쓴다");
        PerfDoctorFinding refReadable = NewAssetFinding("Read/Write 가 켜진 에셋", "CPU 쪽 사본이 하나 더 남아 메모리가 2배");
        PerfDoctorFinding refHuge = NewAssetFinding("필요보다 큰 텍스처", "화면(1280×720~1920×1080)에서 그 크기로 보일 일이 드물다");
        PerfDoctorFinding refUiMip = NewAssetFinding("UI · 스프라이트에 밉맵", "화면 크기 그대로 쓰는 그림이라 밉맵(+33%)이 필요 없다");
        PerfDoctorFinding refDuplicate = NewAssetFinding("같은 에셋이 여러 번 올라왔다", "같은 그림 · 메시가 두 벌 이상 메모리에 있다");
        PerfDoctorFinding refAudio = NewAssetFinding("긴 소리를 풀어서 올렸다", "Decompress On Load 는 길이만큼 PCM 으로 풀어 둔다");
        PerfDoctorFinding refMesh = NewAssetFinding("폴리곤이 많은 메시", "정점이 많으면 메모리 · 그리기 둘 다 비싸다");
        float[] arrMB = new float[7];

        for (int i = 0; i < refEnd.Assets.Count; ++i)
        {
            PerfAssetRow refRow = refEnd.Assets[i];
            float fMB = refRow.Bytes * refRow.Copies / MB;
            string strPath = FindAssetPath(refRow);
            bool bTexture = refRow.Type == nameof(Texture2D) || refRow.Type == nameof(Cubemap) || refRow.Type == nameof(Texture2DArray);
            TextureImporter refTexImp = string.IsNullOrEmpty(strPath) == false ? AssetImporter.GetAtPath(strPath) as TextureImporter : null;

            if (bTexture == true && IsUncompressed(refRow.Format) == true && refRow.Bytes >= MB)
            {
                AddAsset(refUncompressed, strPath, refRow, $"{refRow.Format} → Compression 켜기 (PC: BC7 · 알파 없으면 DXT1/BC1)");
                arrMB[0] += fMB;
            }

            if (refRow.Readable == true && refRow.Bytes >= 256.0f * KB && IsReadableImport(strPath) == true)
            {
                AddAsset(refReadable, strPath, refRow, "Import Settings 에서 Read/Write 끄기");
                arrMB[1] += fMB * 0.5f;
            }

            if (bTexture == true && Mathf.Max(refRow.Width, refRow.Height) >= 2048 && refRow.Bytes >= 4.0f * MB)
            {
                string strTo = refTexImp != null && refTexImp.textureType == TextureImporterType.Sprite ? "1024" : "2048 (가까이 크게 보이는 게 아니면 1024)";
                AddAsset(refHuge, strPath, refRow, $"{refRow.Width}×{refRow.Height} → Max Size {strTo}");
                arrMB[2] += fMB * 0.75f;
            }

            if (refTexImp != null && (refTexImp.textureType == TextureImporterType.Sprite || refTexImp.textureType == TextureImporterType.GUI) && refTexImp.mipmapEnabled == true && refRow.Bytes >= 128.0f * KB)
            {
                AddAsset(refUiMip, strPath, refRow, "Generate Mip Maps 끄기");
                arrMB[3] += fMB * 0.25f;
            }

            if (refRow.Copies >= 2 && fMB >= 1.0f && refRow.Type != nameof(Material) && refRow.Type != nameof(Shader))
            {
                AddAsset(refDuplicate, strPath, refRow, $"{refRow.Copies}벌 — Addressables 번들 중복 · Instantiate(재질/메시) 확인");
                arrMB[4] += fMB - refRow.Bytes / MB;
            }

            if (refRow.Type == nameof(AudioClip) && refRow.LoadType == nameof(AudioClipLoadType.DecompressOnLoad) && refRow.Length >= 10.0f)
            {
                AddAsset(refAudio, strPath, refRow, $"{refRow.Length:F0}초 → 배경음은 Streaming, 효과음은 Compressed In Memory");
                arrMB[5] += fMB;
            }

            if (refRow.Type == nameof(Mesh) && refRow.Vertices >= 100000)
            {
                AddAsset(refMesh, strPath, refRow, $"정점 {refRow.Vertices / 1000}K → 아트팀 ASSET 티켓(LOD · 줄이기). 손으로 고치지 않는다");
                arrMB[6] += fMB;
            }
        }

        FinishAssetFinding(_listOut, refUncompressed, arrMB[0], "텍스처 Import Settings → Compression 을 켠다 (Normal/High Quality)\nUI · 픽셀 아트라 깨지면 그 그림만 예외로 두고 크기를 줄인다");
        FinishAssetFinding(_listOut, refReadable, arrMB[1], "Import Settings → Read/Write 를 끈다\n코드에서 GetPixels · mesh.vertices 를 읽는 경우만 켠다");
        FinishAssetFinding(_listOut, refHuge, arrMB[2], "Import Settings → Max Size 를 줄인다 (슬롯 규격 asset-spec budget.texture 와 맞춘다)\n아트 원본은 그대로 두고 반입 설정만 바꾼다 — developer 몫");
        FinishAssetFinding(_listOut, refUiMip, arrMB[3], "Import Settings → Generate Mip Maps 를 끈다");
        FinishAssetFinding(_listOut, refDuplicate, arrMB[4], "Addressables 그룹에서 같은 에셋이 여러 번들에 들어갔는지 본다 (Analyze → Check Duplicate Bundle Dependencies)\n코드에서 Instantiate(material) · mesh 복사를 하지 않는지 본다");
        FinishAssetFinding(_listOut, refAudio, arrMB[5], "AudioClip Import Settings → Load Type 을 바꾼다 (sound 스킬 기준)");
        FinishAssetFinding(_listOut, refMesh, arrMB[6], "아트팀 큐에 ASSET 티켓 (폴리곤 · LOD) — 메시는 손으로 고치지 않는다");

        float fTexMB = TotalMB(refEnd, nameof(Texture2D)) + TotalMB(refEnd, nameof(RenderTexture));
        if (fTexMB >= 512.0f)
        {
            _listOut.Add(new PerfDoctorFinding
            {
                Severity = SEV_WARNING,
                Area = "메모리",
                Title = "텍스처 메모리가 크다",
                Evidence = $"텍스처 + 렌더 텍스처 {fTexMB:F0}MB",
                Cause = "아래 '메모리 상위 에셋' 표의 위쪽 몇 장이 대부분이다",
                Fix = "큰 순서대로 Max Size · 압축을 확인한다",
                Impact = fTexMB / 100.0f,
            });
        }
    }

    private static PerfDoctorFinding NewAssetFinding(string _strTitle, string _strCause)
    {
        return new PerfDoctorFinding { Severity = SEV_INFO, Area = "메모리", Title = _strTitle, Cause = _strCause, Evidence = "" };
    }

    private static void AddAsset(PerfDoctorFinding _refFind, string _strPath, PerfAssetRow _refRow, string _strWhat)
    {
        if (_refFind.Links.Count >= MAX_LINKS)
            return;

        string strLabel = $"{_refRow.Name} · {Bytes(_refRow.Bytes * _refRow.Copies)}";
        _refFind.Links.Add(new PerfDoctorLink { Label = strLabel, Path = _strPath ?? "", Line = 0, Code = _strWhat });
    }

    private static void FinishAssetFinding(List<PerfDoctorFinding> _listOut, PerfDoctorFinding _refFind, float _fSaveMB, string _strFix)
    {
        if (_refFind.Links.Count == 0)
            return;

        _refFind.Severity = _fSaveMB >= 64.0f ? SEV_WARNING : SEV_INFO;
        _refFind.Evidence = $"{_refFind.Links.Count}개{(_refFind.Links.Count >= MAX_LINKS ? " 이상" : "")} · 고치면 약 {_fSaveMB:F1}MB 줄어든다";
        _refFind.Fix = _strFix;
        _refFind.Impact = _fSaveMB;
        _listOut.Add(_refFind);
    }

    private static float TotalMB(PerfCensus _refCensus, string _strType)
    {
        for (int i = 0; i < _refCensus.Totals.Count; ++i)
        {
            if (_refCensus.Totals[i].Type == _strType)
                return _refCensus.Totals[i].Bytes / MB;
        }

        return 0.0f;
    }

    private static bool IsUncompressed(string _strFormat)
    {
        switch (_strFormat)
        {
            case "RGBA32":
            case "ARGB32":
            case "BGRA32":
            case "RGB24":
            case "RGBAHalf":
            case "RGBAFloat":
            case "RGB48":
            case "RGBA64":
            case "R8G8B8A8_SRGB":
            case "R8G8B8A8_UNorm":
            case "B8G8R8A8_SRGB":
            case "B8G8R8A8_UNorm":
                return true;
            default:
                return false;
        }
    }

    // 런타임에 만든 텍스처 · 메시는 원래 읽을 수 있다 — 반입 설정에서 켠 것만 탓한다
    private static bool IsReadableImport(string _strPath)
    {
        if (string.IsNullOrEmpty(_strPath) == true)
            return false;

        AssetImporter refImp = AssetImporter.GetAtPath(_strPath);
        if (refImp is TextureImporter refTex)
            return refTex.isReadable;

        if (refImp is ModelImporter refModel)
            return refModel.isReadable;

        return false;
    }

    private static string FindAssetPath(PerfAssetRow _refRow)
    {
        if (string.IsNullOrEmpty(_refRow.Name) == true)
            return "";

        string strFilter = _refRow.Type == nameof(Texture2D) || _refRow.Type == nameof(Cubemap) ? "t:Texture" : $"t:{_refRow.Type}";
        string[] arrGuid = AssetDatabase.FindAssets($"\"{_refRow.Name}\" {strFilter}", new[] { "Assets" });
        for (int i = 0; i < arrGuid.Length; ++i)
        {
            string strPath = AssetDatabase.GUIDToAssetPath(arrGuid[i]);
            if (Path.GetFileNameWithoutExtension(strPath) == _refRow.Name)
                return strPath;
        }

        return arrGuid.Length > 0 && _refRow.Type == nameof(Mesh) ? AssetDatabase.GUIDToAssetPath(arrGuid[0]) : "";
    }

    private static void MaterialInstanceFinding(PerfDoctorReport _refReport, List<PerfDoctorFinding> _listOut)
    {
        PerfCensus refEnd = _refReport.CensusEnd;
        if (refEnd == null || refEnd.MaterialInstances < 10)
            return;

        PerfDoctorFinding refFind = new PerfDoctorFinding
        {
            Severity = refEnd.MaterialInstances >= 100 ? SEV_WARNING : SEV_INFO,
            Area = "렌더링",
            Title = "재질이 복제되고 있다 (renderer.material)",
            Evidence = $"'(Instance)' 재질 {refEnd.MaterialInstances}개 (시작 때 {_refReport.CensusStart.MaterialInstances}개)",
            Cause = "renderer.material 을 읽거나 쓰면 그 렌더러 전용 재질이 새로 생긴다 — 배칭이 깨지고 메모리가 는다",
            Fix = "읽기는 sharedMaterial, 오브젝트마다 다른 색 · 값은 MaterialPropertyBlock",
            Impact = refEnd.MaterialInstances / 10.0f,
        };

        // 프로젝트 스크립트 전체에서 .material 쓰는 줄
        foreach (KeyValuePair<string, string> tPair in m_hashScriptPath)
        {
            if (refFind.Links.Count >= MAX_LINKS)
                break;

            if (IsStudio(tPair.Value) == true || tPair.Value.Contains("/Plugins/") == true)
                continue;

            ScriptFile refFile = LoadScript(tPair.Value);
            if (refFile == null)
                continue;

            for (int i = 0; i < refFile.Lines.Length && refFind.Links.Count < MAX_LINKS; ++i)
            {
                string strLine = StripComment(refFile.Lines[i]);
                if (m_refRuleMaterial.Pattern.IsMatch(m_refString.Replace(strLine, "\"\"")) == true)
                    refFind.Links.Add(new PerfDoctorLink { Label = $"{Path.GetFileName(tPair.Value)}:{i + 1}", Path = tPair.Value, Line = i + 1, Code = refFile.Lines[i].Trim() });
            }
        }

        _listOut.Add(refFind);
    }

    // ───────────── 스크립트 찾기 · 정적 검사 ─────────────

    private static void AnnotateMarkers(PerfDoctorReport _refReport)
    {
        for (int i = 0; i < _refReport.CpuTop.Count; ++i)
        {
            PerfDoctorMarker refMarker = _refReport.CpuTop[i];
            if (StudioPerfAnalyzer.IsScriptMarker(refMarker.Name) == false)
                continue;

            if (TryScript(refMarker.Name, out string strPath, out string strMethod) == false)
                continue;

            refMarker.Script = strPath;
            refMarker.Line = MethodLine(strPath, strMethod);
        }
    }

    private static void AnnotateGc(PerfDoctorReport _refReport)
    {
        for (int i = 0; i < _refReport.GcTop.Count; ++i)
        {
            PerfDoctorGcSite refSite = _refReport.GcTop[i];
            if (refSite.Exact == true)
            {
                ScriptFile refExactFile = LoadScript(refSite.Script);
                if (refExactFile != null && refSite.Line > 0 && refSite.Line <= refExactFile.Lines.Length)
                    refSite.Code = refExactFile.Lines[refSite.Line - 1].Trim();

                ScanRule refLineRule = LineRule(refSite.Code);
                string strNear = "";
                if (refLineRule == null && refExactFile != null && NearAllocLine(refExactFile, refSite.Line, out int iNear) == true)
                {
                    strNear = $" — 콜스택은 {refSite.Line}줄, 할당하는 줄은 바로 옆";
                    refSite.Line = iNear;
                    refSite.Code = refExactFile.Lines[iNear - 1].Trim();
                    refLineRule = LineRule(refSite.Code);
                }

                refSite.Why = refLineRule != null ? refLineRule.Title + strNear : "할당한 줄 (콜스택)";
                refSite.Fix = refLineRule != null ? refLineRule.Fix : "";
            }
            else if (TryScript(refSite.Owner, out string strPath, out string strOwnerMethod) == true)
            {
                refSite.Script = strPath;
                refSite.Line = MethodLine(strPath, strOwnerMethod);
                List<Suspect> listSuspect = Scan(strPath, strOwnerMethod, true);
                if (listSuspect.Count > 0)
                {
                    refSite.Line = listSuspect[0].Line;
                    refSite.Code = listSuspect[0].Code;
                    refSite.Why = listSuspect[0].Rule.Title + " (의심)";
                    refSite.Fix = listSuspect[0].Rule.Fix;
                }
            }

            // Unity API 가 직접 할당했다면(Owner 밑의 Instantiate · TMP …) 그 처방이 더 정확하다
            string strApi = refSite.Parent != refSite.Owner ? ApiFix(refSite.Parent) : "";
            if (strApi.Length > 0)
                refSite.Fix = strApi;
            else if (string.IsNullOrEmpty(refSite.Fix) == true)
                refSite.Fix = ApiFix(refSite.Owner);

            if (string.IsNullOrEmpty(refSite.Fix) == true)
                refSite.Fix = "그 메서드 안의 new · 문자열 · LINQ · 람다를 찾아 필드 재사용으로 바꾼다";
        }
    }

    // 개발 빌드는 최적화된 C# 이라 콜스택 줄이 이웃 문장으로 밀리기도 한다 (실측: 할당 줄 바로 위 줄이 나옴)
    // 받은 줄이 할당 규칙에 안 맞으면 같은 메서드 안의 아래 NEAR_LINES 줄 → 위 1줄에서 할당하는 줄을 찾는다
    private static bool NearAllocLine(ScriptFile _refFile, int _iLine, out int _iFound)
    {
        _iFound = 0;
        if (_iLine <= 0 || _iLine > _refFile.Lines.Length)
            return false;

        for (int i = _iLine + 1; i <= Mathf.Min(_iLine + NEAR_LINES, _refFile.Lines.Length); ++i)
        {
            string strCode = _refFile.Lines[i - 1];
            if (m_refMethodSig.IsMatch(strCode) == true)
                break;

            if (LineRule(strCode.Trim()) != null)
            {
                _iFound = i;
                return true;
            }
        }

        if (_iLine > 1 && m_refMethodSig.IsMatch(_refFile.Lines[_iLine - 1]) == false && LineRule(_refFile.Lines[_iLine - 2].Trim()) != null)
        {
            _iFound = _iLine - 1;
            return true;
        }

        return false;
    }

    private static ScanRule LineRule(string _strCode)
    {
        if (string.IsNullOrEmpty(_strCode) == true)
            return null;

        string strCode = m_refString.Replace(StripComment(_strCode), "\"\"");
        for (int r = 0; r < m_arrRule.Length; ++r)
        {
            if (m_arrRule[r].Gc == true && m_arrRule[r].Pattern.IsMatch(strCode) == true)
                return m_arrRule[r];
        }

        return null;
    }

    private static void BuildScriptIndex()
    {
        m_hashScriptPath = new Dictionary<string, string>();
        string[] arrGuid = AssetDatabase.FindAssets("t:MonoScript", new[] { "Assets" });
        for (int i = 0; i < arrGuid.Length; ++i)
        {
            string strPath = AssetDatabase.GUIDToAssetPath(arrGuid[i]);
            if (strPath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) == false)
                continue;

            string strName = Path.GetFileNameWithoutExtension(strPath);
            if (m_hashScriptPath.ContainsKey(strName) == false)
                m_hashScriptPath.Add(strName, strPath);
        }
    }

    // "Game.DinoGame.Update() [Invoke]" → Assets/…/DinoGame.cs · Update
    private static bool TryScript(string _strMarker, out string _strPath, out string _strMethod)
    {
        _strPath = "";
        _strMethod = "";
        if (string.IsNullOrEmpty(_strMarker) == true)
            return false;

        int iParen = _strMarker.IndexOf("()", StringComparison.Ordinal);
        if (iParen <= 0)
            return false;

        string[] arrPart = _strMarker.Substring(0, iParen).Split('.');
        if (arrPart.Length < 2)
            return false;

        _strMethod = arrPart[arrPart.Length - 1];
        string strClass = arrPart[arrPart.Length - 2];
        int iTick = strClass.IndexOf('`');
        if (iTick > 0)
            strClass = strClass.Substring(0, iTick);

        return m_hashScriptPath.TryGetValue(strClass, out _strPath);
    }

    private static int MethodLine(string _strPath, string _strMethod)
    {
        ScriptFile refFile = LoadScript(_strPath);
        if (refFile == null || refFile.Methods.TryGetValue(_strMethod, out Vector2Int vRange) == false)
            return 1;

        return vRange.x + 1;
    }

    private static List<Suspect> Scan(string _strPath, string _strMethod, bool _bGc)
    {
        List<Suspect> listOut = new List<Suspect>();
        ScriptFile refFile = LoadScript(_strPath);
        if (refFile == null || refFile.Methods.ContainsKey(_strMethod) == false)
            return listOut;

        // 그 메서드 + 같은 파일에서 그 메서드가 부르는 메서드 한 단계
        List<string> listMethod = new List<string> { _strMethod };
        Vector2Int vRoot = refFile.Methods[_strMethod];
        for (int i = vRoot.x + 1; i <= vRoot.y; ++i)
        {
            MatchCollection refCalls = m_refCall.Matches(StripComment(refFile.Lines[i]));
            for (int c = 0; c < refCalls.Count; ++c)
            {
                string strCall = refCalls[c].Groups[1].Value;
                if (refFile.Methods.ContainsKey(strCall) == true && listMethod.Contains(strCall) == false)
                    listMethod.Add(strCall);
            }
        }

        for (int m = 0; m < listMethod.Count; ++m)
        {
            Vector2Int vRange = refFile.Methods[listMethod[m]];
            for (int i = vRange.x + 1; i <= vRange.y; ++i)
            {
                // 문자열 안의 글자는 규칙에 걸리지 않게 비운다 ("" 는 남겨 문자열 만들기 규칙은 걸린다)
                string strCode = m_refString.Replace(StripComment(refFile.Lines[i]), "\"\"");
                if (strCode.Trim().Length == 0)
                    continue;

                for (int r = 0; r < m_arrRule.Length; ++r)
                {
                    ScanRule refRule = m_arrRule[r];
                    if ((_bGc == true && refRule.Gc == false) || (_bGc == false && refRule.Cpu == false))
                        continue;

                    if (refRule == m_refRuleLinq && refFile.UsesLinq == false)
                        continue;

                    if (refRule.Pattern.IsMatch(strCode) == false)
                        continue;

                    listOut.Add(new Suspect { Path = _strPath, Line = i + 1, Code = refFile.Lines[i].Trim(), Rule = refRule });
                    break;
                }
            }
        }

        // 규칙 순서(위가 더 흔한 범인)대로 — 같은 순위면 위쪽 줄
        listOut.Sort((_refA, _refB) =>
        {
            int iA = Array.IndexOf(m_arrRule, _refA.Rule);
            int iB = Array.IndexOf(m_arrRule, _refB.Rule);
            return iA != iB ? iA.CompareTo(iB) : _refA.Line.CompareTo(_refB.Line);
        });
        return listOut;
    }

    private static ScriptFile LoadScript(string _strPath)
    {
        if (string.IsNullOrEmpty(_strPath) == true)
            return null;

        if (m_hashFile.TryGetValue(_strPath, out ScriptFile refFile) == true)
            return refFile;

        string strFull = Path.GetFullPath(Path.Combine(Application.dataPath, "..", _strPath));
        if (File.Exists(strFull) == false)
        {
            m_hashFile.Add(_strPath, null);
            return null;
        }

        refFile = new ScriptFile { Path = _strPath, Lines = File.ReadAllLines(strFull) };
        for (int i = 0; i < refFile.Lines.Length; ++i)
        {
            if (refFile.Lines[i].Contains("using System.Linq") == true)
                refFile.UsesLinq = true;
        }

        ParseMethods(refFile);
        m_hashFile.Add(_strPath, refFile);
        return refFile;
    }

    // 메서드 이름 → (시그니처 줄, 끝 줄). 중괄호를 세되 문자열 · 주석 안의 것은 뺀다
    private static void ParseMethods(ScriptFile _refFile)
    {
        string[] arrLine = _refFile.Lines;
        for (int i = 0; i < arrLine.Length; ++i)
        {
            string strLine = StripComment(arrLine[i]);
            Match refMatch = m_refMethodSig.Match(strLine);
            if (refMatch.Success == false || strLine.TrimEnd().EndsWith(";", StringComparison.Ordinal) == true)
                continue;

            string strName = refMatch.Groups[1].Value;
            int iEnd = FindBodyEnd(arrLine, i);
            if (iEnd < 0)
                continue;

            if (_refFile.Methods.ContainsKey(strName) == false)
                _refFile.Methods.Add(strName, new Vector2Int(i, iEnd));
        }
    }

    private static int FindBodyEnd(string[] _arrLine, int _iStart)
    {
        int iDepth = 0;
        bool bOpened = false;
        for (int i = _iStart; i < _arrLine.Length && i < _iStart + 2000; ++i)
        {
            string strLine = m_refString.Replace(StripComment(_arrLine[i]), "\"\"");
            if (bOpened == false && strLine.Contains("=>") == true && strLine.IndexOf('{') < 0)
            {
                for (int j = i; j < _arrLine.Length && j < i + 20; ++j)
                {
                    if (StripComment(_arrLine[j]).TrimEnd().EndsWith(";", StringComparison.Ordinal) == true)
                        return j;
                }

                return -1;
            }

            for (int c = 0; c < strLine.Length; ++c)
            {
                if (strLine[c] == '{')
                {
                    ++iDepth;
                    bOpened = true;
                }
                else if (strLine[c] == '}')
                {
                    --iDepth;
                    if (bOpened == true && iDepth == 0)
                        return i;
                }
            }

            if (bOpened == false && strLine.TrimEnd().EndsWith(";", StringComparison.Ordinal) == true)
                return -1;
        }

        return -1;
    }

    private static string StripComment(string _strLine)
    {
        int iComment = _strLine.IndexOf("//", StringComparison.Ordinal);
        return iComment >= 0 ? _strLine.Substring(0, iComment) : _strLine;
    }

    // ───────────── 작은 도우미 ─────────────

    private static void AddLink(PerfDoctorFinding _refFind, string _strPath, int _iLine, string _strCode)
    {
        if (_refFind.Links.Count >= MAX_LINKS || string.IsNullOrEmpty(_strPath) == true)
            return;

        for (int i = 0; i < _refFind.Links.Count; ++i)
        {
            if (_refFind.Links[i].Path == _strPath && _refFind.Links[i].Line == _iLine)
                return;
        }

        ScriptFile refFile = LoadScript(_strPath);
        string strCode = refFile != null && _iLine > 0 && _iLine <= refFile.Lines.Length ? refFile.Lines[_iLine - 1].Trim() : _strCode;
        _refFind.Links.Add(new PerfDoctorLink { Label = $"{Path.GetFileName(_strPath)}:{_iLine}", Path = _strPath, Line = _iLine, Code = strCode });
    }

    private static void AppendLine(StringBuilder _refSb, string _strLine)
    {
        if (_refSb.Length > 0)
            _refSb.Append('\n');

        _refSb.Append(_strLine);
    }

    private static bool IsStudio(string _strPath)
    {
        return string.IsNullOrEmpty(_strPath) == false && _strPath.Contains(PerfDoctorEnv.TOOL_FOLDER) == true;
    }

    private static bool Has(string _strText, string _strPart)
    {
        return _strText.IndexOf(_strPart, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    public static string Ms(float _fMs)
    {
        return _fMs.ToString("0.0", CultureInfo.InvariantCulture) + "ms";
    }

    public static string Bytes(float _fBytes)
    {
        if (_fBytes >= MB)
            return (_fBytes / MB).ToString("0.0", CultureInfo.InvariantCulture) + "MB";

        if (_fBytes >= KB)
            return (_fBytes / KB).ToString("0.0", CultureInfo.InvariantCulture) + "KB";

        return _fBytes.ToString("0", CultureInfo.InvariantCulture) + "B";
    }
}
