using System.Collections.Generic;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

/*///////////////////////////////////////////
            StudioPerfLive
기능 : 에디터에서 바로 진단 — 빌드 없이 Play 모드에서 N초 동안 프로파일러로 기록하고 같은 분석 · 진단에 넣는다
       사람이 직접 플레이하는 동안 잰다 (봇 없음). 에디터라 빌드보다 느리고 메모리도 크게 나온다 — 확정은 빌드 진단으로
       Play 진입 때 도메인 리로드가 있어도 이어지게 SessionState 에 남은 일을 적어 둔다
       게임이 프레임 수를 정하지 않았으면 기록 동안 목표 fps 로 묶는다 — 빌드(VSync)와 같은 조건
       에디터 Profiler 기록 칸은 2000 프레임 — 밀린 프레임이 DRAIN_FRAMES 가 되면 그만큼 미리 분석해 둔다 (최대 123초도 담게)
       미리 분석하는 프레임은 잠깐 멈춰 끊김이 되므로 조사 프레임처럼 통계에서 뺀다
       기록하는 동안 StudioPerfMarks 를 켠다 — 게임 창 Enter 또는 진단 창 '구간' 칸으로 구간 이름을 적는다
       기록 중에 씬을 불러오면 '씬 <이름>' 구간을 찍고, 자리 잡은 뒤 씬 조사를 남긴다 (빌드 진단과 같다)
 *///////////////////////////////////////////

[InitializeOnLoad]
public static class StudioPerfLive
{
    private const string KEY_SECONDS = "StudioPerfLive.Seconds";
    private const string KEY_ENTERED = "StudioPerfLive.Entered";
    private const float WARMUP_SECONDS = 1.0f;
    private const int HISTORY_FRAMES = 2000;
    private const int DRAIN_FRAMES = 900;
    private const float SCENE_SETTLE_SECONDS = 2.0f;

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
    private static int m_iNextFrame = 0;
    private static StudioPerfAnalyzer m_refAnalyzer = null;
    private static PerfCensus m_refCensusStart = null;
    private static bool m_bHistoryFull = false;
    private static int m_iSavedTargetFps = -1;
    private static int m_iCappedFps = 0;
    private static int m_iDrains = 0;
    private static double m_dDrainSeconds = 0.0;
    private static string m_strPendingScene = null;
    private static double m_dSceneLoaded = 0.0;
    private static readonly List<PerfCensus> m_listSceneCensus = new List<PerfCensus>();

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

        SessionState.SetInt(KEY_SECONDS, Mathf.Clamp(_iSeconds, 5, StudioPerfDoctor.MAX_SECONDS));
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
        if (m_iCappedFps > 0 && Application.targetFrameRate == m_iCappedFps)
            Application.targetFrameRate = m_iSavedTargetFps;

        StudioPerfMarks.Uninstall();
        SceneManager.sceneLoaded -= OnSceneLoaded;
        SessionState.EraseInt(KEY_SECONDS);
        m_refAnalyzer = null;
        m_eState = eState.Idle;
    }

    private static void OnSceneLoaded(Scene _tScene, LoadSceneMode _eMode)
    {
        if (m_eState != eState.Recording)
            return;

        StudioPerfMarks.MarkScene(_tScene.name);
        if (m_refCensusStart == null)
            return;

        m_strPendingScene = _tScene.name;
        m_dSceneLoaded = EditorApplication.timeSinceStartup;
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
        m_refAnalyzer = new StudioPerfAnalyzer(PerfDoctorEnv.TargetMs(), WARMUP_SECONDS, false);
        StudioPerfDoctor.TrySetHistory(HISTORY_FRAMES);
        ProfilerDriver.ClearAllFrames();
        ProfilerDriver.profileEditor = false;
        ProfilerDriver.enabled = true;
        m_iFirstFrame = ProfilerDriver.lastFrameIndex + 1;
        m_iNextFrame = m_iFirstFrame;
        m_dStart = EditorApplication.timeSinceStartup;
        m_refCensusStart = null;
        m_bHistoryFull = false;
        m_iDrains = 0;
        m_dDrainSeconds = 0.0;
        m_strPendingScene = null;
        m_listSceneCensus.Clear();
        m_iSavedTargetFps = Application.targetFrameRate;
        m_iCappedFps = 0;
        if (m_iSavedTargetFps <= 0)
        {
            m_iCappedFps = Mathf.RoundToInt(1000.0f / PerfDoctorEnv.TargetMs());
            Application.targetFrameRate = m_iCappedFps;
        }

        StudioPerfMarks.Install();
        SceneManager.sceneLoaded -= OnSceneLoaded;
        SceneManager.sceneLoaded += OnSceneLoaded;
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
            // 조사는 에디터 루프에서 돌아 마커로 안 잡힌다 — 그 언저리 프레임을 번호로 뺀다 (분석 전에 알려 둔다)
            int iCensus = ProfilerDriver.lastFrameIndex + 1;
            m_refAnalyzer.SetWarmupEnd(Mathf.Max(0, iCensus - m_iFirstFrame));
            ExcludeAround(iCensus);
            m_refCensusStart = StudioPerfCensus.Take("start", fElapsed, KeepInEditor);
        }

        if (m_strPendingScene != null && EditorApplication.timeSinceStartup - m_dSceneLoaded >= SCENE_SETTLE_SECONDS)
        {
            ExcludeAround(ProfilerDriver.lastFrameIndex + 1);
            m_listSceneCensus.Add(StudioPerfCensus.TakeScene(m_strPendingScene, fElapsed, KeepInEditor));
            m_strPendingScene = null;
        }

        // 분석하기 전에 기록 칸에서 밀려난 프레임이 있으면 이어 붙일 수 없다 — 거기서 멈춘다
        if (ProfilerDriver.firstFrameIndex > m_iNextFrame)
        {
            m_bHistoryFull = true;
            Stop(false);
            return;
        }

        if (fElapsed >= m_fSeconds)
        {
            Stop(false);
            return;
        }

        if (m_refCensusStart != null && ProfilerDriver.lastFrameIndex - m_iNextFrame + 1 >= DRAIN_FRAMES)
            Drain();
    }

    // 밀린 프레임을 지금 분석한다 — 이 일이 끼는 지금 프레임(과 앞뒤)은 통계에서 뺀다
    private static void Drain()
    {
        int iLast = ProfilerDriver.lastFrameIndex;
        ExcludeAround(iLast + 1);
        double dStart = EditorApplication.timeSinceStartup;
        StudioPerfDoctor.AddFrames(m_refAnalyzer, m_iNextFrame, iLast);
        m_dDrainSeconds += EditorApplication.timeSinceStartup - dStart;
        ++m_iDrains;
        m_iNextFrame = iLast + 1;
    }

    private static void ExcludeAround(int _iProfilerFrame)
    {
        for (int d = -1; d <= 1; ++d)
            m_refAnalyzer.ExcludeFrame(_iProfilerFrame - m_iFirstFrame + d);
    }

    // _bExiting: 사람이 먼저 Play 를 껐다 — 오브젝트가 사라지기 전이라 끝 조사는 아직 된다
    private static void Stop(bool _bExiting)
    {
        EditorApplication.update -= Tick;
        float fElapsed = (float)(EditorApplication.timeSinceStartup - m_dStart);
        ExcludeAround(ProfilerDriver.lastFrameIndex + 1);
        PerfCensus refCensusEnd = StudioPerfCensus.Take("end", fElapsed, KeepInEditor);
        ProfilerDriver.enabled = false;
        int iLast = ProfilerDriver.lastFrameIndex;
        if (m_iCappedFps > 0 && Application.targetFrameRate == m_iCappedFps)
            Application.targetFrameRate = m_iSavedTargetFps;

        StudioPerfMarks.Uninstall();
        SceneManager.sceneLoaded -= OnSceneLoaded;
        List<PerfCensus> listScene = new List<PerfCensus>(m_listSceneCensus);
        bool bEntered = SessionState.GetBool(KEY_ENTERED, false);
        SessionState.EraseInt(KEY_SECONDS);
        SessionState.EraseBool(KEY_ENTERED);
        m_eState = eState.Idle;

        StudioPerfAnalyzer refAnalyzer = m_refAnalyzer;
        m_refAnalyzer = null;
        PerfCensus refCensusStart = m_refCensusStart ?? new PerfCensus();
        int iFirst = Mathf.Max(m_iNextFrame, ProfilerDriver.firstFrameIndex);
        string strCut = m_bHistoryFull == true
            ? $"\n분석이 기록을 따라가지 못해 기록 칸({HISTORY_FRAMES} 프레임)이 {fElapsed:F0}초 만에 찼다 — 거기서 멈췄다. 더 길게는 '빌드로 정확하게'"
            : "";
        if (m_iCappedFps > 0)
            strCut = $"\n게임이 프레임 수를 정하지 않아 기록 동안 {m_iCappedFps}fps 로 묶었다 (빌드의 VSync 와 같은 조건)" + strCut;

        if (m_iDrains > 0)
            strCut += $"\n기록 칸({HISTORY_FRAMES} 프레임)을 넘기려고 도중에 {m_iDrains}번 미리 분석했다 (한 번에 약 {m_dDrainSeconds / m_iDrains:F1}초 멈춤) — 그 프레임은 통계에서 뺐다";

        EditorApplication.delayCall += () => Analyze(refAnalyzer, iFirst, iLast, refCensusStart, refCensusEnd, listScene, strCut);
        if (bEntered == true && _bExiting == false && EditorApplication.isPlaying == true)
            EditorApplication.ExitPlaymode();
    }

    private static void Analyze(StudioPerfAnalyzer _refAnalyzer, int _iFirst, int _iLast, PerfCensus _refStart, PerfCensus _refEnd, List<PerfCensus> _listScene, string _strCut)
    {
        PerfDoctorReport refReport = StudioPerfDoctor.NewReport("editor", "에디터 Play 모드 · 사람 플레이");
        refReport.Notes = "에디터 측정 — 에디터 자체 비용 · 에디터가 올린 리소스가 섞여 빌드보다 느리고 메모리가 크다. 확정은 '빌드로 정확하게'" + _strCut;
        refReport.CensusStart = _refStart;
        refReport.CensusEnd = _refEnd;
        refReport.CensusScenes = _listScene;
        refReport.Capture = new PerfCaptureInfo
        {
            Unity = Application.unityVersion,
            Cpu = SystemInfo.processorType,
            Gpu = SystemInfo.graphicsDeviceName,
            SystemMemoryMB = SystemInfo.systemMemorySize,
            WarmupSeconds = WARMUP_SECONDS,
        };

        EditorUtility.DisplayProgressBar("성능 진단", "기록 읽는 중…", 0.5f);
        try
        {
            StudioPerfDoctor.AddFrames(_refAnalyzer, _iFirst, _iLast);
        }
        finally
        {
            EditorUtility.ClearProgressBar();
        }

        if (_refAnalyzer.AnalyzedCount == 0)
        {
            Debug.LogWarning("[성능 진단] 기록된 프레임이 없다 — Play 모드에서 몇 초 이상 돌았는지 확인");
            return;
        }

        StudioPerfDoctor.Finish(refReport, _refAnalyzer, PerfDoctorEnv.Stamp());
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
