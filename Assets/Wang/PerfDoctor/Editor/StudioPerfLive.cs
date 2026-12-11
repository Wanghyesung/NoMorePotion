using System.Collections.Generic;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;
using Object = UnityEngine.Object;

/*///////////////////////////////////////////
            StudioPerfLive
기능 : 에디터에서 바로 진단 — 빌드 없이 Play 모드에서 N초 동안 프로파일러로 기록하고 같은 분석 · 진단에 넣는다
       사람이 직접 플레이하는 동안 잰다 (봇 없음). 에디터라 빌드보다 느리고 메모리도 크게 나온다 — 확정은 빌드 진단으로
       Play 진입 때 도메인 리로드가 있어도 이어지게 SessionState 에 남은 일을 적어 둔다
 *///////////////////////////////////////////

[InitializeOnLoad]
public static class StudioPerfLive
{
    private const string KEY_SECONDS = "StudioPerfLive.Seconds";
    private const string KEY_ENTERED = "StudioPerfLive.Entered";
    private const float WARMUP_SECONDS = 1.0f;
    private const int HISTORY_FRAMES = 2000;

    public enum eState
    {
        Idle,
        Waiting,
        Recording,
    }

    private static eState m_eState = eState.Idle;
    private static double m_dStart = 0.0;
    private static float m_fSeconds = 0.0f;
    private static int m_iFirstFrame = 0;
    private static PerfCensus m_refCensusStart = null;
    private static readonly List<int> m_listCensusFrame = new List<int>();

    public static eState State => m_eState;
    public static float Remaining => m_eState == eState.Recording ? Mathf.Max(0.0f, m_fSeconds - (float)(EditorApplication.timeSinceStartup - m_dStart)) : m_fSeconds;

    static StudioPerfLive()
    {
        EditorApplication.playModeStateChanged += OnPlayModeChanged;
        if (EditorApplication.isPlaying == true && SessionState.GetInt(KEY_SECONDS, 0) > 0)
            Begin();
    }

    public static void Start(int _iSeconds)
    {
        if (m_eState != eState.Idle)
            return;

        SessionState.SetInt(KEY_SECONDS, Mathf.Clamp(_iSeconds, 5, 120));
        if (EditorApplication.isPlaying == true)
        {
            Begin();
            return;
        }

        m_eState = eState.Waiting;
        SessionState.SetBool(KEY_ENTERED, true);
        EditorApplication.EnterPlaymode();
    }

    public static void Cancel()
    {
        if (m_eState == eState.Idle)
            return;

        EditorApplication.update -= Tick;
        ProfilerDriver.enabled = false;
        SessionState.EraseInt(KEY_SECONDS);
        m_eState = eState.Idle;
    }

    private static void OnPlayModeChanged(PlayModeStateChange _eChange)
    {
        if (_eChange == PlayModeStateChange.EnteredPlayMode && SessionState.GetInt(KEY_SECONDS, 0) > 0 && m_eState != eState.Recording)
            Begin();
        else if (_eChange == PlayModeStateChange.ExitingPlayMode && m_eState == eState.Recording)
            Stop(true);
    }

    private static void Begin()
    {
        m_fSeconds = SessionState.GetInt(KEY_SECONDS, 10);
        StudioPerfDoctor.TrySetHistory(HISTORY_FRAMES);
        ProfilerDriver.ClearAllFrames();
        ProfilerDriver.profileEditor = false;
        ProfilerDriver.enabled = true;
        m_iFirstFrame = ProfilerDriver.lastFrameIndex + 1;
        m_dStart = EditorApplication.timeSinceStartup;
        m_refCensusStart = null;
        m_listCensusFrame.Clear();
        m_eState = eState.Recording;
        EditorApplication.update -= Tick;
        EditorApplication.update += Tick;
    }

    private static void Tick()
    {
        if (m_eState != eState.Recording)
            return;

        float fElapsed = (float)(EditorApplication.timeSinceStartup - m_dStart);
        if (m_refCensusStart == null && fElapsed >= WARMUP_SECONDS)
        {
            m_listCensusFrame.Add(ProfilerDriver.lastFrameIndex + 1);
            m_refCensusStart = StudioPerfCensus.Take("start", fElapsed, KeepInEditor);
        }

        if (fElapsed >= m_fSeconds)
            Stop(false);
    }

    // _bExiting: 사람이 먼저 Play 를 껐다 — 오브젝트가 사라지기 전이라 끝 조사는 아직 된다
    private static void Stop(bool _bExiting)
    {
        EditorApplication.update -= Tick;
        float fElapsed = (float)(EditorApplication.timeSinceStartup - m_dStart);
        m_listCensusFrame.Add(ProfilerDriver.lastFrameIndex + 1);
        PerfCensus refCensusEnd = StudioPerfCensus.Take("end", fElapsed, KeepInEditor);
        ProfilerDriver.enabled = false;
        int iLast = ProfilerDriver.lastFrameIndex;
        bool bEntered = SessionState.GetBool(KEY_ENTERED, false);
        SessionState.EraseInt(KEY_SECONDS);
        SessionState.EraseBool(KEY_ENTERED);
        m_eState = eState.Idle;

        PerfCensus refCensusStart = m_refCensusStart ?? new PerfCensus();
        int iFirst = Mathf.Max(m_iFirstFrame, ProfilerDriver.firstFrameIndex);
        EditorApplication.delayCall += () => Analyze(iFirst, iLast, refCensusStart, refCensusEnd);
        if (bEntered == true && _bExiting == false && EditorApplication.isPlaying == true)
            EditorApplication.ExitPlaymode();
    }

    private static void Analyze(int _iFirst, int _iLast, PerfCensus _refStart, PerfCensus _refEnd)
    {
        PerfDoctorReport refReport = StudioPerfDoctor.NewReport("editor", "에디터 Play 모드 · 사람 플레이");
        refReport.Notes = "에디터 측정 — 에디터 자체 비용 · 에디터가 올린 리소스가 섞여 빌드보다 느리고 메모리가 크다. 확정은 '빌드로 정확하게'";
        refReport.CensusStart = _refStart;
        refReport.CensusEnd = _refEnd;
        refReport.Capture = new PerfCaptureInfo
        {
            Unity = Application.unityVersion,
            Cpu = SystemInfo.processorType,
            Gpu = SystemInfo.graphicsDeviceName,
            SystemMemoryMB = SystemInfo.systemMemorySize,
            WarmupSeconds = WARMUP_SECONDS,
        };

        StudioPerfAnalyzer refAnalyzer = new StudioPerfAnalyzer(PerfDoctorEnv.TargetMs(), WARMUP_SECONDS, false);
        if (m_listCensusFrame.Count > 0)
            refAnalyzer.SetWarmupEnd(Mathf.Max(0, m_listCensusFrame[0] - _iFirst));

        for (int i = 0; i < m_listCensusFrame.Count; ++i)
        {
            // 조사는 에디터 루프에서 돌아 마커로 안 잡힌다 — 그 언저리 프레임을 번호로 뺀다
            for (int d = -1; d <= 1; ++d)
                refAnalyzer.ExcludeFrame(m_listCensusFrame[i] - _iFirst + d);
        }

        EditorUtility.DisplayProgressBar("성능 진단", "기록 읽는 중…", 0.5f);
        try
        {
            StudioPerfDoctor.AddFrames(refAnalyzer, _iFirst, _iLast);
        }
        finally
        {
            EditorUtility.ClearProgressBar();
        }

        if (refAnalyzer.AnalyzedCount == 0)
        {
            Debug.LogWarning("[성능 진단] 기록된 프레임이 없다 — Play 모드에서 몇 초 이상 돌았는지 확인");
            return;
        }

        StudioPerfDoctor.Finish(refReport, refAnalyzer, PerfDoctorEnv.Stamp());
    }

    // 에디터가 스스로 올린 리소스(아이콘 · 에디터 UI)는 빼고 게임 것만
    private static bool KeepInEditor(Object _refObj)
    {
        if ((_refObj.hideFlags & HideFlags.HideAndDontSave) == HideFlags.HideAndDontSave)
            return false;

        string strPath = AssetDatabase.GetAssetPath(_refObj);
        if (string.IsNullOrEmpty(strPath) == true)
            return true;

        if (strPath.Contains("/Editor/") == true)
            return false;

        return strPath.StartsWith("Assets/", System.StringComparison.Ordinal) == true || strPath.StartsWith("Packages/", System.StringComparison.Ordinal) == true;
    }
}
