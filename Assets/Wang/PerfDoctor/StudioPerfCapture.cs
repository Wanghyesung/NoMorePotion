using System;
using System.IO;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.SceneManagement;

/*///////////////////////////////////////////
            PerfCaptureInfo
기능 : 성능 진단 한 번의 플레이어 쪽 기록 정보 — StudioPerfDoctor 가 capture.json 으로 읽는다
 *///////////////////////////////////////////

[Serializable]
public sealed class PerfCaptureInfo
{
    public int ChunkFrames;
    public int Chunks;
    public float WarmupSeconds;
    public float Seconds;
    public bool Callstacks;
    public string Unity;
    public string Cpu;
    public string Gpu;
    public int SystemMemoryMB;
    public int ScreenWidth;
    public int ScreenHeight;
    public int VSync;
    public int TargetFrameRate;
}

/*///////////////////////////////////////////
            StudioPerfCapture
기능 : 성능 진단 — 개발 빌드를 -studioDoctor <폴더> 로 켜면 스스로 생겨서
       프로파일러 기록을 CHUNK_FRAMES 프레임마다 새 .raw 로 나눠 쓰고 (에디터 Profiler 의 기록 칸이 300 프레임이라 한 파일엔 다 못 싣는다)
       준비 시간(-doctorWarmup) 뒤와 끝날 때 메모리 조사(StudioPerfCensus)를 남긴다
       준비 시간은 프레임당 WARMUP_STEP_MAX 까지만 센다 — 장면 로딩 프레임 하나(수 초)가 준비를 다 먹으면
       풀 채우기 · 첫 JIT 가 끝나기 전에 조사해 "늘어난 오브젝트" · "끊김" 으로 잘못 잡힌다 (GS-001 실측)
       봇 플레이 · 종료는 StudioPerfProbe(-studioAudit) 몫 — 여기선 종료 직전(Application.quitting)에 마무리만 한다
       봇이 없는 프로젝트는 -doctorSeconds N 을 준다: 사람이 플레이하고, 준비 뒤 N 초가 지나면 여기서 끝낸다
       기록하는 동안 StudioPerfMarks 를 켠다 — 게임 창에서 Enter 로 구간 이름을 적는다
       준비 뒤에 씬을 불러오면 '씬 <이름>' 구간을 찍고, 자리 잡은 뒤(SCENE_SETTLE) census-scene-NN.json 을 남긴다
       → 에디터가 '씬 로딩으로 올라온 것' 과 '판 도중 늘어난 것' 을 따로 본다
 *///////////////////////////////////////////

[DefaultExecutionOrder(-31000)]
public sealed class StudioPerfCapture : MonoBehaviour
{
    public const string ARG_DIR = "-studioDoctor";
    public const string ARG_WARMUP = "-doctorWarmup";
    public const string ARG_CALLSTACKS = "-doctorCallstacks";
    public const string ARG_SECONDS = "-doctorSeconds";
    public const string CHUNK_PREFIX = "chunk-";
    public const string CHUNK_EXT = ".raw";
    public const string CENSUS_START = "census-start.json";
    public const string CENSUS_END = "census-end.json";
    public const string INFO_FILE = "capture.json";
    public const string CENSUS_SCENE_PREFIX = "census-scene-";
    private const int CHUNK_FRAMES = 240;
    private const int MAX_CHUNKS = 300;
    private const long PROFILER_BUFFER_BYTES = 256L * 1024 * 1024;
    private const float WARMUP_STEP_MAX = 0.1f;
    private const int WARMUP_MIN_FRAMES = 60;
    private const float SCENE_SETTLE_SECONDS = 2.0f;
    private const int SCENE_SETTLE_MIN_FRAMES = 30;
    private const int MAX_SCENE_CENSUS = 20;

    private string m_strDir = string.Empty;
    private string[] m_arrChunkPath = null;
    private int m_iChunk = 0;
    private int m_iFrameInChunk = 0;
    private float m_fWarmup = 2.0f;
    private float m_fQuitAfter = 0.0f;
    private float m_fSinceCensus = 0.0f;
    private float m_fElapsed = 0.0f;
    private float m_fWarmElapsed = 0.0f;
    private int m_iWarmFrames = 0;
    private bool m_bStartCensusDone = false;
    private bool m_bClosed = false;
    private readonly PerfCaptureInfo m_refInfo = new PerfCaptureInfo();
    private string m_strPendingScene = null;
    private float m_fSceneSettle = 0.0f;
    private int m_iSceneFrames = 0;
    private int m_iSceneCensus = 0;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void Boot()
    {
        string[] arrArg = Environment.GetCommandLineArgs();
        int iIndex = Array.IndexOf(arrArg, ARG_DIR);
        if (iIndex < 0 || iIndex + 1 >= arrArg.Length)
            return;

        // 프로파일러 기록은 개발 빌드에서만 된다 — 에디터는 capture.json 이 없는 것으로 알아챈다
        if (Debug.isDebugBuild == false)
            return;

        GameObject refObj = new GameObject(nameof(StudioPerfCapture));
        DontDestroyOnLoad(refObj);
        refObj.AddComponent<StudioPerfCapture>().Configure(arrArg, arrArg[iIndex + 1]);
    }

    private void Configure(string[] _arrArg, string _strDir)
    {
        m_strDir = _strDir;
        Directory.CreateDirectory(m_strDir);
        m_fWarmup = ReadFloat(_arrArg, ARG_WARMUP, 2.0f);
        m_fQuitAfter = ReadFloat(_arrArg, ARG_SECONDS, 0.0f);
        bool bCallstacks = Array.IndexOf(_arrArg, ARG_CALLSTACKS) >= 0;

        // 경로 문자열은 여기서 다 만든다 — 기록 중에 만들면 그 할당이 측정에 섞인다
        m_arrChunkPath = new string[MAX_CHUNKS];
        for (int i = 0; i < MAX_CHUNKS; ++i)
            m_arrChunkPath[i] = Path.Combine(m_strDir, $"{CHUNK_PREFIX}{i:D3}{CHUNK_EXT}");

        m_refInfo.ChunkFrames = CHUNK_FRAMES;
        m_refInfo.WarmupSeconds = m_fWarmup;
        m_refInfo.Callstacks = bCallstacks;
        m_refInfo.Unity = Application.unityVersion;
        m_refInfo.Cpu = SystemInfo.processorType;
        m_refInfo.Gpu = SystemInfo.graphicsDeviceName;
        m_refInfo.SystemMemoryMB = SystemInfo.systemMemorySize;

        Profiler.maxUsedMemory = (int)Mathf.Min(PROFILER_BUFFER_BYTES, int.MaxValue);
        Profiler.enableAllocationCallstacks = bCallstacks;
        Profiler.logFile = m_arrChunkPath[0];
        Profiler.enableBinaryLog = true;
        Profiler.enabled = true;
        Application.quitting += OnQuitting;

        // 게임 창에서 Enter → 구간 이름 ("포션" · "보스전") — 보고서가 구간별로 나뉜다
        StudioPerfMarks.Install();
        SceneManager.sceneLoaded += OnSceneLoaded;
    }

    // 첫 씬도 여기로 온다 — 구간은 늘 찍고, 조사는 시작 조사 뒤에 불러온 씬만 (그 전 씬은 시작 조사가 기준이다)
    private void OnSceneLoaded(Scene _tScene, LoadSceneMode _eMode)
    {
        StudioPerfMarks.MarkScene(_tScene.name);
        if (m_bStartCensusDone == false || m_bClosed == true || m_iSceneCensus >= MAX_SCENE_CENSUS)
            return;

        m_strPendingScene = _tScene.name;
        m_fSceneSettle = 0.0f;
        m_iSceneFrames = 0;
    }

    private void Update()
    {
        if (m_bClosed == true)
            return;

        m_fElapsed += Time.unscaledDeltaTime;
        if (m_bStartCensusDone == false)
        {
            m_fWarmElapsed += Mathf.Min(Time.unscaledDeltaTime, WARMUP_STEP_MAX);
            ++m_iWarmFrames;
        }

        if (m_strPendingScene != null)
        {
            m_fSceneSettle += Mathf.Min(Time.unscaledDeltaTime, WARMUP_STEP_MAX);
            ++m_iSceneFrames;
            if (m_fSceneSettle >= SCENE_SETTLE_SECONDS && m_iSceneFrames >= SCENE_SETTLE_MIN_FRAMES)
            {
                WriteCensus(StudioPerfCensus.TakeScene(m_strPendingScene, m_fElapsed, null), $"{CENSUS_SCENE_PREFIX}{m_iSceneCensus:D2}.json");
                ++m_iSceneCensus;
                m_strPendingScene = null;
            }
        }

        if (m_bStartCensusDone == false && m_fWarmElapsed >= m_fWarmup && m_iWarmFrames >= WARMUP_MIN_FRAMES)
        {
            m_bStartCensusDone = true;
            WriteCensus(StudioPerfCensus.Take("start", m_fElapsed, null), CENSUS_START);
        }
        else if (m_bStartCensusDone == true && m_fQuitAfter > 0.0f)
        {
            m_fSinceCensus += Time.unscaledDeltaTime;
            if (m_fSinceCensus >= m_fQuitAfter)
            {
                Application.Quit(0);
                return;
            }
        }

        ++m_iFrameInChunk;
        if (m_iFrameInChunk < CHUNK_FRAMES || m_iChunk + 1 >= MAX_CHUNKS)
            return;

        // 기록을 끊고 다음 파일로 — 이어 쓰면 파일 하나가 300 프레임을 넘는다
        ++m_iChunk;
        m_iFrameInChunk = 0;
        Profiler.enableBinaryLog = false;
        Profiler.logFile = m_arrChunkPath[m_iChunk];
        Profiler.enableBinaryLog = true;
    }

    // StudioPerfProbe 가 Application.Quit 을 부르면 오브젝트가 사라지기 전에 여기로 온다
    private void OnQuitting()
    {
        if (m_bClosed == true)
            return;

        m_bClosed = true;
        WriteCensus(StudioPerfCensus.Take("end", m_fElapsed, null), CENSUS_END);
        Profiler.enabled = false;
        Profiler.enableBinaryLog = false;
        Profiler.logFile = string.Empty;

        m_refInfo.Chunks = m_iChunk + 1;
        m_refInfo.Seconds = m_fElapsed;
        m_refInfo.ScreenWidth = Screen.width;
        m_refInfo.ScreenHeight = Screen.height;
        m_refInfo.VSync = QualitySettings.vSyncCount;
        m_refInfo.TargetFrameRate = Application.targetFrameRate;
        File.WriteAllText(Path.Combine(m_strDir, INFO_FILE), JsonUtility.ToJson(m_refInfo, true));
    }

    private void OnDestroy()
    {
        Application.quitting -= OnQuitting;
        SceneManager.sceneLoaded -= OnSceneLoaded;
    }

    private void WriteCensus(PerfCensus _refCensus, string _strFile)
    {
        File.WriteAllText(Path.Combine(m_strDir, _strFile), JsonUtility.ToJson(_refCensus));
    }

    private static float ReadFloat(string[] _arrArg, string _strKey, float _fDefault)
    {
        int iIndex = Array.IndexOf(_arrArg, _strKey);
        if (iIndex < 0 || iIndex + 1 >= _arrArg.Length)
            return _fDefault;

        if (float.TryParse(_arrArg[iIndex + 1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float fValue) == false)
            return _fDefault;

        return fValue;
    }
}
