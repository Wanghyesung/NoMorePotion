using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.SceneManagement;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
#endif

/*///////////////////////////////////////////
            PerfReplayInfo
기능 : 녹화 한 벌의 곁 정보 (<녹화>.json) — 길이 · 월드 시드 · 씬을 불러온 때 · 장치 · 시작 시각
 *///////////////////////////////////////////

[Serializable]
public sealed class PerfReplayInfo
{
    public float Seconds;
    public int Seed;
    public int Events;
    public double StartTime;
    public int ScreenWidth;
    public int ScreenHeight;
    public List<PerfReplayScene> Scenes = new List<PerfReplayScene>();
    public List<PerfReplayDevice> Devices = new List<PerfReplayDevice>();
}

[Serializable]
public sealed class PerfReplayScene
{
    public string Name;
    public double Time;
}

[Serializable]
public sealed class PerfReplayDevice
{
    public int Id;
    public string Layout;
}

/*///////////////////////////////////////////
            StudioPerfReplay
기능 : 성능 진단 입력 녹화 · 재생 — 사람이 한 번 플레이한 입력(키보드 · 마우스 · 글자)을 그대로 다시 넣어 사람 없이 같은 플레이를 잰다
       -doctorRecord <파일> : 켜자마자 모든 입력 이벤트를 InputEventTrace 로 기록 → 끝날 때 <파일> + <파일>.json
       -doctorReplay <파일> : 기록한 이벤트를 원래 간격대로 다시 넣는다. 씬 로딩 시간이 달라도 어긋나지 않게
                              씬마다 시계를 다시 맞춘다 (녹화에서 씬을 불러온 때까지 와도 아직 안 불러왔으면 기다린다)
                              다 넣고 END_GRACE 초 뒤 스스로 끝낸다 → StudioPerfCapture 가 기록을 마무리한다
       -worldSeed N         : 월드 배치 시드 고정 (WorldSeed.Roll 이 읽는다) · UnityEngine.Random 도 같은 값으로
       재생하는 동안 키보드 · 마우스를 만지면 그 입력도 섞인다. 창이 포커스를 잃어도 돌도록 runInBackground 를 켠다
 *///////////////////////////////////////////

[DefaultExecutionOrder(-30980)]
public sealed class StudioPerfReplay : MonoBehaviour
{
    public const string ARG_RECORD = "-doctorRecord";
    public const string ARG_REPLAY = "-doctorReplay";
    public const string ARG_SEED = "-worldSeed";
    public const string INFO_SUFFIX = ".json";
    public const string TRACE_EXT = ".inputtrace";
    private const long TRACE_START_BYTES = 4L * 1024 * 1024;
    private const long TRACE_MAX_BYTES = 1024L * 1024 * 1024;
    private const float END_GRACE = 3.0f;

    public static bool IsReplaying { get; private set; }
    public static bool IsRecording { get; private set; }

    private string m_strPath = "";
    private PerfReplayInfo m_refInfo = new PerfReplayInfo();
    private int m_iScenesSeen = 0;
    private double m_dSegRecStart = 0.0;
    private double m_dSegRealStart = 0.0;
    private float m_fEndAt = -1.0f;
#if ENABLE_INPUT_SYSTEM
    private InputEventTrace m_refTrace = null;
    private readonly List<InputEventPtr> m_listEvent = new List<InputEventPtr>();
    private readonly Dictionary<int, InputDevice> m_hashDevice = new Dictionary<int, InputDevice>();
    private int m_iNext = 0;
#endif

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void Boot()
    {
        string[] arrArg = Environment.GetCommandLineArgs();
        string strRecord = ReadArg(arrArg, ARG_RECORD);
        string strReplay = ReadArg(arrArg, ARG_REPLAY);
        if (strRecord.Length == 0 && strReplay.Length == 0)
            return;

        int.TryParse(ReadArg(arrArg, ARG_SEED), out int iSeed);
        if (iSeed != 0)
            UnityEngine.Random.InitState(iSeed);

        Application.runInBackground = true;
        GameObject refObj = new GameObject(nameof(StudioPerfReplay));
        DontDestroyOnLoad(refObj);
        StudioPerfReplay refReplay = refObj.AddComponent<StudioPerfReplay>();
        refReplay.m_refInfo.Seed = iSeed;
        if (strReplay.Length > 0)
            refReplay.BeginReplay(strReplay);
        else
            refReplay.BeginRecord(strRecord);
    }

    public static string ReadArg(string[] _arrArg, string _strKey)
    {
        int iIndex = Array.IndexOf(_arrArg, _strKey);
        return iIndex >= 0 && iIndex + 1 < _arrArg.Length ? _arrArg[iIndex + 1] : "";
    }

    // ───────────── 녹화 ─────────────

    private void BeginRecord(string _strPath)
    {
#if ENABLE_INPUT_SYSTEM
        m_strPath = _strPath;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_strPath)));
        m_refTrace = new InputEventTrace(TRACE_START_BYTES, true, TRACE_MAX_BYTES);
        m_refTrace.Enable();
        m_refInfo.StartTime = InputState.currentTime;
        IsRecording = true;
        SceneManager.sceneLoaded += OnSceneLoadedRecord;
        Application.quitting += OnQuittingRecord;
#else
        Debug.LogWarning("[성능 진단] 입력 녹화는 Input System 이 켜진 프로젝트에서만 된다");
#endif
    }

    private void OnSceneLoadedRecord(Scene _tScene, LoadSceneMode _eMode)
    {
#if ENABLE_INPUT_SYSTEM
        m_refInfo.Scenes.Add(new PerfReplayScene { Name = _tScene.name, Time = InputState.currentTime - m_refInfo.StartTime });
#endif
    }

    private void OnQuittingRecord()
    {
#if ENABLE_INPUT_SYSTEM
        if (m_refTrace == null)
            return;

        m_refTrace.Disable();
        m_refTrace.WriteTo(m_strPath);
        m_refInfo.Seconds = Time.realtimeSinceStartup;
        m_refInfo.Events = (int)m_refTrace.eventCount;
        m_refInfo.ScreenWidth = Screen.width;
        m_refInfo.ScreenHeight = Screen.height;
        ReadOnlyArrayDevices(m_refTrace);
        File.WriteAllText(m_strPath + INFO_SUFFIX, JsonUtility.ToJson(m_refInfo, true));
        m_refTrace.Dispose();
        m_refTrace = null;
#endif
    }

#if ENABLE_INPUT_SYSTEM
    private void ReadOnlyArrayDevices(InputEventTrace _refTrace)
    {
        m_refInfo.Devices.Clear();
        foreach (InputEventTrace.DeviceInfo tDevice in _refTrace.deviceInfos)
            m_refInfo.Devices.Add(new PerfReplayDevice { Id = tDevice.deviceId, Layout = tDevice.layout });
    }
#endif

    // ───────────── 재생 ─────────────

    private void BeginReplay(string _strPath)
    {
#if ENABLE_INPUT_SYSTEM
        if (File.Exists(_strPath) == false || File.Exists(_strPath + INFO_SUFFIX) == false)
        {
            Debug.LogError($"[성능 진단] 재생할 녹화가 없다: {_strPath}");
            return;
        }

        m_strPath = _strPath;
        int iSeed = m_refInfo.Seed;
        m_refInfo = JsonUtility.FromJson<PerfReplayInfo>(File.ReadAllText(_strPath + INFO_SUFFIX));
        if (iSeed != 0)
            m_refInfo.Seed = iSeed;

        m_refTrace = InputEventTrace.LoadFrom(_strPath);
        foreach (InputEventPtr tEvent in m_refTrace)
            m_listEvent.Add(tEvent);

        // 녹화 때 장치 번호 → 지금 같은 종류의 장치 (키보드 → 키보드)
        for (int i = 0; i < m_refInfo.Devices.Count; ++i)
        {
            PerfReplayDevice refDevice = m_refInfo.Devices[i];
            for (int d = 0; d < InputSystem.devices.Count; ++d)
            {
                if (InputSystem.devices[d].layout == refDevice.Layout)
                {
                    m_hashDevice[refDevice.Id] = InputSystem.devices[d];
                    break;
                }
            }
        }

        m_dSegRecStart = 0.0;
        m_dSegRealStart = Time.realtimeSinceStartupAsDouble;
        IsReplaying = true;
        SceneManager.sceneLoaded += OnSceneLoadedReplay;
        Debug.Log($"[성능 진단] 입력 재생 시작 — 이벤트 {m_listEvent.Count}개 · {m_refInfo.Seconds:F0}초 · 씬 {m_refInfo.Scenes.Count}개 · 장치 {m_hashDevice.Count}/{m_refInfo.Devices.Count}");
#endif
    }

    // 녹화에서 k 번째로 불러온 씬이 지금 불러와졌다 — 그 순간을 녹화의 같은 순간에 맞춘다
    private void OnSceneLoadedReplay(Scene _tScene, LoadSceneMode _eMode)
    {
        if (m_iScenesSeen < m_refInfo.Scenes.Count)
        {
            m_dSegRecStart = m_refInfo.Scenes[m_iScenesSeen].Time;
            m_dSegRealStart = Time.realtimeSinceStartupAsDouble;
        }

        ++m_iScenesSeen;
    }

    private void Update()
    {
#if ENABLE_INPUT_SYSTEM
        if (IsReplaying == false)
            return;

        if (m_iNext >= m_listEvent.Count)
        {
            if (m_fEndAt < 0.0f)
                m_fEndAt = Time.realtimeSinceStartup + END_GRACE;
            else if (Time.realtimeSinceStartup >= m_fEndAt)
            {
                IsReplaying = false;
                Debug.Log("[성능 진단] 입력 재생 끝 — 게임을 닫는다");
                Application.Quit(0);
            }

            return;
        }

        double dRecNow = m_dSegRecStart + (Time.realtimeSinceStartupAsDouble - m_dSegRealStart);

        // 녹화에서 다음 씬을 불러온 때까지 왔는데 아직 안 불러왔으면 거기서 기다린다
        if (m_iScenesSeen < m_refInfo.Scenes.Count)
            dRecNow = Math.Min(dRecNow, m_refInfo.Scenes[m_iScenesSeen].Time);

        while (m_iNext < m_listEvent.Count)
        {
            InputEventPtr tEvent = m_listEvent[m_iNext];
            if (tEvent.time - m_refInfo.StartTime > dRecNow)
                break;

            ++m_iNext;
            if (m_hashDevice.TryGetValue(tEvent.deviceId, out InputDevice refDevice) == false)
                continue;

            tEvent.deviceId = refDevice.deviceId;
            tEvent.time = InputState.currentTime;
            InputSystem.QueueEvent(tEvent);
        }
#endif
    }

    private void OnDestroy()
    {
        SceneManager.sceneLoaded -= OnSceneLoadedRecord;
        SceneManager.sceneLoaded -= OnSceneLoadedReplay;
        Application.quitting -= OnQuittingRecord;
#if ENABLE_INPUT_SYSTEM
        if (IsRecording == false && m_refTrace != null)
        {
            m_refTrace.Dispose();
            m_refTrace = null;
        }
#endif
    }

    // 진단 창이 고르는 녹화 정보 (에디터에서 읽는다)
    public static PerfReplayInfo ReadInfo(string _strPath)
    {
        string strInfo = _strPath + INFO_SUFFIX;
        if (File.Exists(strInfo) == false)
            return null;

        try
        {
            return JsonUtility.FromJson<PerfReplayInfo>(File.ReadAllText(strInfo));
        }
        catch (Exception)
        {
            return null;
        }
    }
}
