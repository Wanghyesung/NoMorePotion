using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using Cysharp.Threading.Tasks;
using Enzeun.Runtime;
using Enzeun.SO;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.SceneManagement;

/*///////////////////////////////////////////
            PerfBotStep · PerfBotScenario · PerfBotLog · PerfBotCatalog
기능 : 성능 진단 봇의 시나리오(JSON) · 실행 기록 · 세계 목록
       시나리오는 사람이 쓰거나, 사람이 한 말("포션 여러 개 던져 보고 보스전 하고 일부러 죽어 봐")을 Claude 가 바꿔 쓴다
       명령 설명은 Tools/PerfDoctor/prompts/bot-commands.md
 *///////////////////////////////////////////

[Serializable]
public sealed class PerfBotStep
{
    public string Do = "";
    public string Label = "";
    public string Target = "";
    public string Potion = "";
    public string Key = "";
    public int Count;
    public float Seconds;
    public float Distance;
    public float Interval;
    public bool Teleport;
}

[Serializable]
public sealed class PerfBotScenario
{
    public string Title = "";
    public string Instruction = "";
    // 0 보다 크면 그 분만큼 플레이한다 — 단계를 다 하고 시간이 남으면 enterGame 뒤부터 되풀이한다
    public float Minutes;
    public List<PerfBotStep> Steps = new List<PerfBotStep>();
}

[Serializable]
public sealed class PerfBotResult
{
    public int Index;
    public int Round = 1;
    public string Do = "";
    public string Label = "";
    public bool Ok;
    public string Message = "";
    public float Start;
    public float End;
}

[Serializable]
public sealed class PerfBotLog
{
    public string Title = "";
    public string Instruction = "";
    public bool Finished;
    public float Seconds;
    public float Minutes;
    public int Rounds;
    public int Thrown;
    public int Landed;
    public int Drunk;
    public int BossHits;
    public int BossKills;
    public int Deaths;
    public int Respawns;
    public int Failed;
    public List<PerfBotResult> Steps = new List<PerfBotResult>();
}

[Serializable]
public sealed class PerfBotNamed
{
    public int Id;
    public string Name = "";
    public string Type = "";
}

[Serializable]
public sealed class PerfBotTarget
{
    public string Name = "";
    public string Area = "";
    public Vector3 Position;
    public int Hp;
    public int MaxHp;
    public float Distance;
}

[Serializable]
public sealed class PerfBotCatalog
{
    public string Scene = "";
    public Vector3 PlayerPosition;
    public List<PerfBotNamed> Potions = new List<PerfBotNamed>();
    public List<PerfBotTarget> Bosses = new List<PerfBotTarget>();
    public List<PerfBotTarget> Monsters = new List<PerfBotTarget>();
    public int MonsterCount;
}

/*///////////////////////////////////////////
            StudioPerfBot
기능 : 성능 진단 봇 — 개발 빌드를 -doctorScenario <파일> 로 켜면 시나리오를 한 단계씩 실제로 플레이한다
       조작은 가상 키보드 · 마우스(Input System 장치)로 넣는다 → 게임은 사람이 누른 것과 똑같이 InputManager 액션으로 받는다
       (WASD 이동 · 마우스 회전 · 우클릭 조준 · 좌클릭 던지기 · F 꺼내기 · Q 손 바꾸기 · R 흔들기)
       이동은 NavMesh 경로를 따라 걷는다 (막히면 점프 · 다시 계산 · 마지막엔 순간이동하고 기록에 남긴다)
       게임 시작(오프라인) · 포션 지급 · 사망 · 부활은 게임의 공개 API 를 부른다 (InventoryDebugGrant · RespawnManager 와 같은 길)
       단계마다 Label 이 있으면 그 이름으로 구간을 찍는다 → 보고서가 단계별 숫자로 나뉜다
       결과: -doctorBotLog <파일> (단계별 성공 · 실패 · 이유 · 던진 수 · 보스 타격) · -doctorCatalog <파일> (포션 · 보스 · 몬스터 목록)
       다 끝나면 스스로 게임을 닫는다 → StudioPerfCapture 가 기록을 마무리한다
 *///////////////////////////////////////////

[DefaultExecutionOrder(-30970)]
public sealed class StudioPerfBot : MonoBehaviour
{
    public const string ARG_SCENARIO = "-doctorScenario";
    public const string ARG_LOG = "-doctorBotLog";
    public const string ARG_CATALOG = "-doctorCatalog";
    private const float DEFAULT_STEP_TIMEOUT = 180.0f;
    private const float AIM_SECONDS = 1.2f;
    private const float TURN_GAIN = 0.6f;
    private const float MAX_MOUSE_DELTA = 400.0f;
    private const float ARRIVE_CORNER = 1.2f;
    private const float STUCK_SECONDS = 2.5f;
    private const float FIGHT_RANGE = 14.0f;
    private const float FIGHT_WALK_MAX = 120.0f;
    private const float FIGHT_WALK_SECONDS = 30.0f;
    private const int MONSTER_LIST = 20;
    private const float MIN_STEP_LEFT = 3.0f;

    public static bool IsRunning { get; private set; }

    private PerfBotScenario m_refScenario = null;
    private readonly PerfBotLog m_refLog = new PerfBotLog();
    private string m_strLogPath = "";
    private string m_strCatalogPath = "";
    private Keyboard m_refKeyboard = null;
    private Mouse m_refMouse = null;
    private readonly HashSet<Key> m_hashHeld = new HashSet<Key>();
    private Vector2 m_vMouseDelta = Vector2.zero;
    private bool m_bLeft = false;
    private bool m_bRight = false;
    private Player m_refPlayer = null;
    private FSM m_refFsm = null;
    private Hand m_refHand = null;
    private bool m_bThrown = false;
    private bool m_bDrunk = false;
    private float m_fPitchSign = 1.0f;
    private float m_fRotateSensitivity = 0.15f;
    private bool m_bStepDone = false;
    private bool m_bStepOk = false;
    private string m_strStepMessage = "";
    private string m_strLastError = "";
    private static FieldInfo m_refFocusedField = null;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void Boot()
    {
        string[] arrArg = Environment.GetCommandLineArgs();
        string strScenario = ReadArg(arrArg, ARG_SCENARIO);
        if (strScenario.Length == 0)
            return;

        if (File.Exists(strScenario) == false)
        {
            Debug.LogError($"[성능 진단 봇] 시나리오가 없다: {strScenario}");
            return;
        }

        GameObject refObj = new GameObject(nameof(StudioPerfBot));
        DontDestroyOnLoad(refObj);
        StudioPerfBot refBot = refObj.AddComponent<StudioPerfBot>();
        refBot.m_strLogPath = ReadArg(arrArg, ARG_LOG);
        refBot.m_strCatalogPath = ReadArg(arrArg, ARG_CATALOG);
        refBot.m_refScenario = JsonUtility.FromJson<PerfBotScenario>(File.ReadAllText(strScenario));
        Application.runInBackground = true;
        IsRunning = true;
    }

    public static string ReadArg(string[] _arrArg, string _strKey)
    {
        int iIndex = Array.IndexOf(_arrArg, _strKey);
        return iIndex >= 0 && iIndex + 1 < _arrArg.Length ? _arrArg[iIndex + 1] : "";
    }

    private void Start()
    {
        // 게임 창이 뒤로 가도 봇 입력이 막히지 않게 (이 실행에서만)
        InputSystem.settings.backgroundBehavior = InputSettings.BackgroundBehavior.IgnoreFocus;
        m_refKeyboard = InputSystem.AddDevice<Keyboard>("PerfBotKeyboard");
        m_refMouse = InputSystem.AddDevice<Mouse>("PerfBotMouse");
        BlockRealInput();
        m_refFocusedField = typeof(InputManager).GetField("focused", BindingFlags.Instance | BindingFlags.NonPublic);
        FieldInfo refSens = typeof(FSM).GetField("rotateSensitivity", BindingFlags.Instance | BindingFlags.NonPublic);
        m_refLog.Title = m_refScenario.Title;
        m_refLog.Instruction = m_refScenario.Instruction;
        Application.logMessageReceived += OnLog;
        StartCoroutine(RunAll(refSens));
    }

    // 봇이 도는 동안 사람은 다른 창에서 일한다 — 진짜 키보드 · 마우스 · 패드가 게임에 새어 들지 않게 끈다 (이 실행에서만)
    private void BlockRealInput()
    {
        for (int i = 0; i < InputSystem.devices.Count; ++i)
        {
            InputDevice refDevice = InputSystem.devices[i];
            if (refDevice == m_refKeyboard || refDevice == m_refMouse)
                continue;

            if (refDevice is Keyboard || refDevice is Pointer || refDevice is Gamepad)
                InputSystem.DisableDevice(refDevice);
        }
    }

    private void OnDestroy()
    {
        Application.logMessageReceived -= OnLog;
        if (m_refKeyboard != null)
            InputSystem.RemoveDevice(m_refKeyboard);

        if (m_refMouse != null)
            InputSystem.RemoveDevice(m_refMouse);
    }

    private void OnLog(string _strText, string _strStack, LogType _eType)
    {
        if (_eType == LogType.Exception)
            m_strLastError = _strText;
    }

    // ───────────── 입력 넣기 ─────────────

    private void LateUpdate()
    {
        KeepFocus();
        if (m_refKeyboard == null || m_refMouse == null)
            return;

        Key[] arrKey = new Key[m_hashHeld.Count];
        m_hashHeld.CopyTo(arrKey);
        InputSystem.QueueStateEvent(m_refKeyboard, new KeyboardState(arrKey));
        MouseState tMouse = new MouseState { delta = m_vMouseDelta, position = new Vector2(Screen.width * 0.5f, Screen.height * 0.5f) }
            .WithButton(MouseButton.Left, m_bLeft)
            .WithButton(MouseButton.Right, m_bRight);
        InputSystem.QueueStateEvent(m_refMouse, tMouse);
        m_vMouseDelta = Vector2.zero;
    }

    // 게임 창이 포커스를 잃으면 InputManager 가 입력을 막는다 — 봇이 도는 동안은 붙잡아 둔다
    private static void KeepFocus()
    {
        if (m_refFocusedField == null || InputManager.Instance == null)
            return;

        if ((bool)m_refFocusedField.GetValue(InputManager.Instance) == false)
            m_refFocusedField.SetValue(InputManager.Instance, true);
    }

    private IEnumerator Tap(Key _eKey)
    {
        m_hashHeld.Add(_eKey);
        yield return new WaitForSecondsRealtime(0.08f);
        m_hashHeld.Remove(_eKey);
        yield return null;
        yield return null;
    }

    private void ReleaseAll()
    {
        m_hashHeld.Clear();
        m_bLeft = false;
        m_bRight = false;
        m_vMouseDelta = Vector2.zero;
    }

    // ───────────── 실행 ─────────────

    private IEnumerator RunAll(FieldInfo _refSens)
    {
        float fStart = Time.realtimeSinceStartup;
        List<PerfBotStep> listStep = m_refScenario.Steps ?? new List<PerfBotStep>();
        if (listStep.Count == 0 || listStep[0].Do != "enterGame")
            listStep.Insert(0, new PerfBotStep { Do = "enterGame" });

        // Minutes 가 있으면 게임에 들어간 뒤부터 그 시간을 채운다 — 마지막 단계는 남은 시간에 맞춰 줄인다
        float fPlayLimit = m_refScenario.Minutes > 0.0f ? m_refScenario.Minutes * 60.0f : 0.0f;
        float fPlayStart = -1.0f;
        m_refLog.Minutes = m_refScenario.Minutes;
        m_refLog.Rounds = 1;
        int iIndex = 0;
        int iStep = 0;
        while (true)
        {
            if (iStep >= listStep.Count)
            {
                bool bTimeLeft = fPlayLimit > 0.0f && fPlayStart >= 0.0f && Time.realtimeSinceStartup - fPlayStart < fPlayLimit - MIN_STEP_LEFT;
                if (bTimeLeft == false || listStep.Count < 2)
                    break;

                iStep = 1;
                ++m_refLog.Rounds;
                Debug.Log($"[성능 진단 봇] {m_refLog.Rounds}바퀴째");
            }

            PerfBotStep refStep = listStep[iStep];
            if (fPlayLimit > 0.0f && fPlayStart >= 0.0f)
            {
                float fLeft = fPlayLimit - (Time.realtimeSinceStartup - fPlayStart);
                if (fLeft < MIN_STEP_LEFT)
                    break;

                refStep = FitTime(refStep, fLeft);
            }

            ++iStep;
            int i = iIndex++;
            if (string.IsNullOrEmpty(refStep.Label) == false)
                StudioPerfMarks.Mark(refStep.Label);

            PerfBotResult refResult = new PerfBotResult { Index = i, Round = m_refLog.Rounds, Do = refStep.Do, Label = refStep.Label, Start = Time.realtimeSinceStartup - fStart };
            Debug.Log($"[성능 진단 봇] {i}. {refStep.Do} {refStep.Target} {refStep.Potion} {refStep.Label}");
            m_bStepDone = false;
            m_bStepOk = false;
            m_strStepMessage = "";
            m_strLastError = "";
            RefreshPlayer();
            if (m_refFsm != null && _refSens != null)
                m_fRotateSensitivity = Mathf.Max(0.001f, (float)_refSens.GetValue(m_refFsm));

            Coroutine refRun = StartCoroutine(RunStep(refStep));
            float fLimit = Time.realtimeSinceStartup + Mathf.Max(DEFAULT_STEP_TIMEOUT, refStep.Seconds + 90.0f);
            while (m_bStepDone == false && Time.realtimeSinceStartup < fLimit && m_strLastError.Length == 0)
                yield return null;

            if (m_bStepDone == false)
            {
                StopCoroutine(refRun);
                m_strStepMessage = m_strLastError.Length > 0 ? $"예외: {m_strLastError}" : "시간 초과";
                m_bStepOk = false;
            }

            ReleaseAll();
            refResult.Ok = m_bStepOk;
            refResult.Message = m_strStepMessage;
            refResult.End = Time.realtimeSinceStartup - fStart;
            m_refLog.Steps.Add(refResult);
            if (refResult.Ok == false)
                ++m_refLog.Failed;

            Debug.Log($"[성능 진단 봇] {i}. {refStep.Do} → {(refResult.Ok ? "성공" : "실패")} {refResult.Message}");
            WriteLog(Time.realtimeSinceStartup - fStart, false);
            if (refStep.Do == "enterGame")
            {
                WriteCatalog();
                if (refResult.Ok == false)
                    break;

                fPlayStart = Time.realtimeSinceStartup;
            }
        }

        WriteCatalog();
        WriteLog(Time.realtimeSinceStartup - fStart, true);
        IsRunning = false;
        yield return new WaitForSecondsRealtime(2.0f);
        Debug.Log("[성능 진단 봇] 시나리오 끝 — 게임을 닫는다");
        Application.Quit(0);
    }

    // 남은 시간보다 긴 단계는 남은 시간에 맞춘 사본으로 (원래 시나리오는 그대로 — 다음 바퀴에 다시 쓴다)
    private static PerfBotStep FitTime(PerfBotStep _refStep, float _fLeft)
    {
        float fDefault;
        switch (_refStep.Do)
        {
            case "fightBoss":
                fDefault = 60.0f;
                break;
            case "wait":
            case "move":
                fDefault = 1.0f;
                break;
            case "goTo":
                fDefault = 90.0f;
                break;
            default:
                return _refStep;
        }

        float fWant = _refStep.Seconds > 0.0f ? _refStep.Seconds : fDefault;
        if (fWant <= _fLeft)
            return _refStep;

        PerfBotStep refFit = JsonUtility.FromJson<PerfBotStep>(JsonUtility.ToJson(_refStep));
        refFit.Seconds = _fLeft;
        return refFit;
    }

    private void Done(bool _bOk, string _strMessage)
    {
        m_bStepOk = _bOk;
        m_strStepMessage = _strMessage;
        m_bStepDone = true;
    }

    private IEnumerator RunStep(PerfBotStep _refStep)
    {
        switch (_refStep.Do)
        {
            case "enterGame":
                return EnterGame();
            case "wait":
                return WaitStep(_refStep.Seconds > 0.0f ? _refStep.Seconds : 1.0f);
            case "mark":
                return Instant(true, $"구간 '{_refStep.Label}'");
            case "grant":
                return Grant(_refStep.Potion, Mathf.Max(1, _refStep.Count));
            case "take":
                return TakeStep();
            case "throw":
                return ThrowStep(_refStep);
            case "drink":
                return DrinkStep(Mathf.Max(1, _refStep.Count));
            case "shake":
                return KeyStep(Key.R, 0.1f, _refStep.Seconds > 0.0f ? _refStep.Seconds : 3.0f);
            case "key":
                return KeyStep(ParseKey(_refStep.Key), _refStep.Seconds > 0.0f ? _refStep.Seconds : 0.1f, 0.3f);
            case "move":
                return MoveStep(_refStep.Key, _refStep.Seconds > 0.0f ? _refStep.Seconds : 1.0f);
            case "goTo":
                return GoToStep(_refStep);
            case "aim":
                return AimStep(_refStep.Target);
            case "fightBoss":
                return FightStep(_refStep);
            case "die":
                return DieStep();
            case "respawn":
                return RespawnStep(_refStep.Seconds > 0.0f ? _refStep.Seconds : 60.0f);
            case "snapshot":
                return Instant(true, Snapshot());
            default:
                return Instant(false, $"모르는 명령: {_refStep.Do}");
        }
    }

    private IEnumerator Instant(bool _bOk, string _strMessage)
    {
        Done(_bOk, _strMessage);
        yield break;
    }

    // ───────────── 게임 들어가기 ─────────────

    private IEnumerator EnterGame()
    {
        float fLimit = Time.realtimeSinceStartup + 150.0f;
        if (SceneManager.GetActiveScene().name != SceneNames.IN_GAME)
        {
            while (NetworkFlowManager.Instance == null || NetworkFlowManager.Instance.CurrentState != FlowState.Title)
            {
                if (Time.realtimeSinceStartup > fLimit)
                {
                    Done(false, "타이틀 화면을 기다리다 시간 초과");
                    yield break;
                }

                yield return null;
            }

            yield return new WaitForSecondsRealtime(1.0f);
            NetworkFlowManager.Instance.RequestEnterOffline();
            yield return new WaitForSecondsRealtime(0.5f);
            NetworkFlowManager.Instance.RequestStartOffline();
        }

        while (SceneManager.GetActiveScene().name != SceneNames.IN_GAME || RefreshPlayer() == false || InputManager.Instance == null || InputManager.Instance.HasGameplayInput == false)
        {
            if (Time.realtimeSinceStartup > fLimit)
            {
                Done(false, $"게임 씬 · 내 플레이어를 기다리다 시간 초과 (씬 {SceneManager.GetActiveScene().name})");
                yield break;
            }

            yield return null;
        }

        yield return new WaitForSecondsRealtime(2.0f);
        Done(true, $"오프라인으로 {SceneNames.IN_GAME} 입장 · 위치 {Fmt(m_refPlayer.transform.position)}");
    }

    private bool RefreshPlayer()
    {
        if (m_refPlayer != null && m_refPlayer.gameObject.activeInHierarchy == true)
            return true;

        Player[] arrPlayer = FindObjectsByType<Player>(FindObjectsSortMode.None);
        for (int i = 0; i < arrPlayer.Length; ++i)
        {
            if (arrPlayer[i].IsLocalPlayer == false)
                continue;

            if (m_refHand != null)
            {
                m_refHand.OnPotionThrown -= OnThrown;
                m_refHand.OnPotionDrunk -= OnDrunk;
                m_refHand.OnThrownPotionLanded -= OnLanded;
            }

            m_refPlayer = arrPlayer[i];
            m_refFsm = m_refPlayer.GetComponentInChildren<FSM>();
            m_refHand = m_refPlayer.Hand;
            if (m_refHand != null)
            {
                m_refHand.OnPotionThrown += OnThrown;
                m_refHand.OnPotionDrunk += OnDrunk;
                m_refHand.OnThrownPotionLanded += OnLanded;
            }

            return true;
        }

        return false;
    }

    private void OnThrown()
    {
        m_bThrown = true;
        ++m_refLog.Thrown;
    }

    private void OnDrunk()
    {
        m_bDrunk = true;
        ++m_refLog.Drunk;
    }

    private void OnLanded(PotionInstance _refPotion)
    {
        ++m_refLog.Landed;
    }

    // ───────────── 포션 ─────────────

    private IEnumerator Grant(string _strPotion, int _iCount)
    {
        string strMessage = "";
        int iOk = 0;
        yield return GrantCore(_strPotion, _iCount, (ok, msg) => { iOk = ok; strMessage = msg; });
        Done(iOk > 0, strMessage);
    }

    // 단계 결과(Done)를 건드리지 않는 지급 — 보스전 도중 보충에도 쓴다
    private IEnumerator GrantCore(string _strPotion, int _iCount, Action<int, string> _funcResult)
    {
        InventoryNetworkSyncManager refManager = InventoryNetworkSyncManager.Instance;
        if (refManager == null || refManager.LocalActor <= 0)
        {
            _funcResult(0, "인벤토리 매니저가 없거나 방에 없다");
            yield break;
        }

        PotionData refPotion = FindPotion(_strPotion);
        if (refPotion == null)
        {
            _funcResult(0, $"포션을 못 찾았다: '{_strPotion}' (catalog.json 의 Potions 를 본다)");
            yield break;
        }

        int iOk = 0;
        string strReason = "";
        for (int i = 0; i < _iCount; ++i)
        {
            bool bOk = false;
            yield return refManager.GrantPotionAsync(ContainerRef.Personal(refManager.LocalActor), refPotion.potionID, 0).ToCoroutine(r =>
            {
                bOk = r.Success;
                if (bOk == false)
                    strReason = r.Reason.ToString();
            });

            if (bOk == true)
                ++iOk;
        }

        _funcResult(iOk, $"{refPotion.potionName}({refPotion.potionID}) {iOk}/{_iCount}개 지급{(strReason.Length > 0 ? $" · 실패 이유 {strReason}" : "")}");
    }

    private static PotionData FindPotion(string _strPotion)
    {
        PotionData[] arrPotion = Resources.LoadAll<PotionData>(PotionDataManager.potionFolderPath);
        if (arrPotion.Length == 0)
            return null;

        if (string.IsNullOrEmpty(_strPotion) == true)
            return arrPotion[0];

        if (int.TryParse(_strPotion, out int iId) == true)
        {
            for (int i = 0; i < arrPotion.Length; ++i)
            {
                if (arrPotion[i].potionID == iId)
                    return arrPotion[i];
            }
        }

        for (int i = 0; i < arrPotion.Length; ++i)
        {
            if (arrPotion[i].potionName != null && arrPotion[i].potionName.IndexOf(_strPotion, StringComparison.OrdinalIgnoreCase) >= 0)
                return arrPotion[i];
        }

        return null;
    }

    private IEnumerator EnsurePotion()
    {
        if (m_refHand == null)
            yield break;

        if (m_refHand.FocusedPotion != null)
            yield break;

        if (m_refHand.OtherPotion == null)
        {
            yield return Tap(Key.F);
            float fLimit = Time.realtimeSinceStartup + 3.0f;
            while (m_refHand.FocusedPotion == null && m_refHand.OtherPotion == null && Time.realtimeSinceStartup < fLimit)
                yield return null;
        }

        if (m_refHand.FocusedPotion == null && m_refHand.OtherPotion != null)
        {
            yield return Tap(Key.Q);
            yield return new WaitForSecondsRealtime(0.2f);
        }
    }

    private IEnumerator TakeStep()
    {
        yield return EnsurePotion();
        bool bHas = m_refHand != null && (m_refHand.FocusedPotion != null || m_refHand.OtherPotion != null);
        Done(bHas, bHas ? "포션을 손에 들었다" : "꺼낼 포션이 없다 (grant 로 먼저 지급)");
    }

    private IEnumerator ThrowStep(PerfBotStep _refStep)
    {
        int iCount = Mathf.Max(1, _refStep.Count);
        int iThrown = 0;
        string strTarget = string.IsNullOrEmpty(_refStep.Target) == true ? "forward" : _refStep.Target;
        for (int i = 0; i < iCount; ++i)
        {
            if (ResolveTarget(strTarget, out Vector3 vAim, out string strWhat, out _) == false)
            {
                Done(iThrown > 0, $"{iThrown}/{iCount}개 던짐 · 목표를 못 찾았다: {strTarget}");
                yield break;
            }

            bool bOk = false;
            yield return ThrowOnce(vAim, ok => bOk = ok);
            if (bOk == false)
            {
                Done(iThrown > 0, $"{iThrown}/{iCount}개 던짐 · 더 못 던졌다 (손에 포션이 없거나 던지기 상태로 못 들어감)");
                yield break;
            }

            ++iThrown;
            yield return new WaitForSecondsRealtime(_refStep.Interval > 0.0f ? _refStep.Interval : 0.6f);
        }

        Done(true, $"{iThrown}개 던짐 → {strTarget}");
    }

    private IEnumerator ThrowOnce(Vector3 _vAim, Action<bool> _funcResult)
    {
        yield return EnsurePotion();
        if (m_refHand == null || m_refHand.FocusedPotion == null)
        {
            _funcResult(false);
            yield break;
        }

        m_bThrown = false;
        m_bRight = true;
        yield return AimAt(_vAim, AIM_SECONDS);
        m_bLeft = true;
        yield return null;
        yield return null;
        m_bLeft = false;
        float fLimit = Time.realtimeSinceStartup + 3.0f;
        while (m_bThrown == false && Time.realtimeSinceStartup < fLimit)
        {
            AimFrame(_vAim);
            yield return null;
        }

        m_bRight = false;
        yield return null;
        _funcResult(m_bThrown);
    }

    private IEnumerator DrinkStep(int _iCount)
    {
        int iDrunk = 0;
        for (int i = 0; i < _iCount; ++i)
        {
            yield return EnsurePotion();
            if (m_refHand == null || m_refHand.FocusedPotion == null)
                break;

            m_bDrunk = false;
            m_bLeft = true;
            yield return new WaitForSecondsRealtime(1.3f);
            m_bLeft = false;
            float fLimit = Time.realtimeSinceStartup + 3.0f;
            while (m_bDrunk == false && Time.realtimeSinceStartup < fLimit)
                yield return null;

            if (m_bDrunk == false)
                break;

            ++iDrunk;
            yield return new WaitForSecondsRealtime(0.5f);
        }

        Done(iDrunk > 0, $"{iDrunk}/{_iCount}개 마심");
    }

    // ───────────── 조준 ─────────────

    // 카메라 가운데가 목표를 보도록 — 좌우는 마우스 X(FSM 이 rotateY 에 더한다), 위아래는 Player.SetLookPitch
    private IEnumerator AimAt(Vector3 _vTarget, float _fSeconds)
    {
        float fEnd = Time.realtimeSinceStartup + _fSeconds;
        float fLastErr = float.MaxValue;
        int iWorse = 0;
        while (Time.realtimeSinceStartup < fEnd)
        {
            float fErr = AimFrame(_vTarget);
            if (fErr < 1.5f && Time.realtimeSinceStartup > fEnd - _fSeconds + 0.25f)
                yield break;

            // 위아래가 점점 벌어지면 피치 방향이 반대인 것 — 한 번 뒤집는다
            if (fErr > fLastErr + 0.5f)
            {
                if (++iWorse >= 8)
                {
                    m_fPitchSign = -m_fPitchSign;
                    iWorse = 0;
                }
            }
            else
            {
                iWorse = 0;
            }

            fLastErr = fErr;
            yield return null;
        }
    }

    private float AimFrame(Vector3 _vTarget)
    {
        Camera refCamera = Camera.main;
        if (refCamera == null || m_refPlayer == null)
            return 0.0f;

        Vector3 vDir = _vTarget - refCamera.transform.position;
        if (vDir.sqrMagnitude < 0.01f)
            return 0.0f;

        Vector3 vForward = refCamera.transform.forward;
        float fYawErr = Mathf.DeltaAngle(Yaw(vForward), Yaw(vDir));
        m_vMouseDelta.x = Mathf.Clamp(fYawErr * TURN_GAIN / m_fRotateSensitivity, -MAX_MOUSE_DELTA, MAX_MOUSE_DELTA);

        float fElevErr = Elevation(vForward) - Elevation(vDir);
        if (m_refPlayer.LookPivot != null)
        {
            float fPitch = Mathf.DeltaAngle(0.0f, m_refPlayer.LookPivot.localEulerAngles.x);
            m_refPlayer.SetLookPitch(fPitch + fElevErr * 0.5f * m_fPitchSign);
        }

        return Mathf.Abs(fYawErr) + Mathf.Abs(fElevErr);
    }

    private IEnumerator AimStep(string _strTarget)
    {
        if (ResolveTarget(_strTarget, out Vector3 vAim, out string strWhat, out _) == false)
        {
            Done(false, $"목표를 못 찾았다: {_strTarget}");
            yield break;
        }

        yield return AimAt(vAim, 1.5f);
        Done(true, $"{strWhat} 쪽을 본다");
    }

    private static float Yaw(Vector3 _vDir)
    {
        return Mathf.Atan2(_vDir.x, _vDir.z) * Mathf.Rad2Deg;
    }

    private static float Elevation(Vector3 _vDir)
    {
        return Mathf.Atan2(_vDir.y, new Vector2(_vDir.x, _vDir.z).magnitude) * Mathf.Rad2Deg;
    }

    // ───────────── 이동 ─────────────

    private IEnumerator GoToStep(PerfBotStep _refStep)
    {
        if (ResolveTarget(_refStep.Target, out Vector3 vTarget, out string strWhat, out _) == false)
        {
            Done(false, $"목표를 못 찾았다: {_refStep.Target}");
            yield break;
        }

        float fStop = _refStep.Distance > 0.0f ? _refStep.Distance : 3.0f;
        if (_refStep.Teleport == true)
        {
            TeleportNear(vTarget, fStop);
            yield return new WaitForSecondsRealtime(0.5f);
            Done(true, $"{strWhat} 근처로 순간이동");
            yield break;
        }

        string strResult = "";
        yield return WalkTo(vTarget, fStop, _refStep.Seconds > 0.0f ? _refStep.Seconds : 90.0f, r => strResult = r);
        Done(true, $"{strWhat}: {strResult}");
    }

    // NavMesh 경로를 따라 W 로 걷는다. 시간 안에 못 가면 순간이동하고 그 사실을 돌려준다
    private IEnumerator WalkTo(Vector3 _vTarget, float _fStop, float _fTimeout, Action<string> _funcResult)
    {
        float fStart = Time.realtimeSinceStartup;
        List<Vector3> listCorner = BuildPath(_vTarget);
        int iCorner = 0;
        Vector3 vLastPos = m_refPlayer.transform.position;
        float fLastMove = Time.realtimeSinceStartup;
        int iStuck = 0;
        while (true)
        {
            if (RefreshPlayer() == false)
            {
                _funcResult("플레이어가 사라졌다");
                yield break;
            }

            Vector3 vPos = m_refPlayer.transform.position;
            if (Flat(_vTarget - vPos).magnitude <= _fStop)
            {
                m_hashHeld.Remove(Key.W);
                _funcResult($"걸어서 도착 ({Time.realtimeSinceStartup - fStart:F0}초)");
                yield break;
            }

            if (Time.realtimeSinceStartup - fStart > _fTimeout)
            {
                m_hashHeld.Remove(Key.W);
                TeleportNear(_vTarget, _fStop);
                _funcResult($"{_fTimeout:F0}초 안에 못 가서 순간이동 (막힌 횟수 {iStuck})");
                yield break;
            }

            while (iCorner < listCorner.Count - 1 && Flat(listCorner[iCorner] - vPos).magnitude < ARRIVE_CORNER)
                ++iCorner;

            Vector3 vGoal = iCorner < listCorner.Count ? listCorner[iCorner] : _vTarget;
            Vector3 vDir = Flat(vGoal - vPos);
            float fYawNow = m_refFsm != null ? m_refFsm.ViewRotation.eulerAngles.y : m_refPlayer.transform.eulerAngles.y;
            float fErr = Mathf.DeltaAngle(fYawNow, Yaw(vDir));
            m_vMouseDelta.x = Mathf.Clamp(fErr * TURN_GAIN / m_fRotateSensitivity, -MAX_MOUSE_DELTA, MAX_MOUSE_DELTA);
            if (Mathf.Abs(fErr) < 50.0f)
                m_hashHeld.Add(Key.W);
            else
                m_hashHeld.Remove(Key.W);

            // 막힘: 2.5초 동안 0.4m 도 못 갔으면 점프, 두 번째부터는 경로를 다시 계산
            if ((vPos - vLastPos).magnitude > 0.4f)
            {
                vLastPos = vPos;
                fLastMove = Time.realtimeSinceStartup;
            }
            else if (Time.realtimeSinceStartup - fLastMove > STUCK_SECONDS)
            {
                ++iStuck;
                fLastMove = Time.realtimeSinceStartup;
                yield return Tap(Key.Space);
                if (iStuck >= 2)
                {
                    listCorner = BuildPath(_vTarget);
                    iCorner = 0;
                }
            }

            yield return null;
        }
    }

    private List<Vector3> BuildPath(Vector3 _vTarget)
    {
        List<Vector3> listOut = new List<Vector3>();
        Vector3 vFrom = m_refPlayer.transform.position;
        NavMeshPath refPath = new NavMeshPath();
        if (NavMesh.SamplePosition(vFrom, out NavMeshHit tFrom, 5.0f, NavMesh.AllAreas) == true
            && NavMesh.SamplePosition(_vTarget, out NavMeshHit tTo, 8.0f, NavMesh.AllAreas) == true
            && NavMesh.CalculatePath(tFrom.position, tTo.position, NavMesh.AllAreas, refPath) == true
            && refPath.corners.Length > 0)
        {
            listOut.AddRange(refPath.corners);
        }
        else
        {
            listOut.Add(_vTarget);
        }

        return listOut;
    }

    private void TeleportNear(Vector3 _vTarget, float _fStop)
    {
        if (m_refPlayer == null)
            return;

        Vector3 vFrom = m_refPlayer.transform.position;
        Vector3 vDir = Flat(vFrom - _vTarget);
        Vector3 vPos = _vTarget + (vDir.sqrMagnitude > 0.01f ? vDir.normalized : Vector3.back) * Mathf.Max(1.0f, _fStop * 0.8f);
        if (NavMesh.SamplePosition(vPos, out NavMeshHit tHit, 10.0f, NavMesh.AllAreas) == true)
            vPos = tHit.position;

        vPos += Vector3.up * 0.2f;
        m_refPlayer.transform.position = vPos;
        if (m_refFsm != null && m_refFsm.Rigidbody != null)
        {
            m_refFsm.Rigidbody.position = vPos;
            m_refFsm.Rigidbody.linearVelocity = Vector3.zero;
        }
    }

    private IEnumerator MoveStep(string _strKeys, float _fSeconds)
    {
        string strKeys = string.IsNullOrEmpty(_strKeys) == true ? "w" : _strKeys.ToLowerInvariant();
        for (int i = 0; i < strKeys.Length; ++i)
        {
            Key eKey = ParseKey(strKeys[i].ToString());
            if (eKey != Key.None)
                m_hashHeld.Add(eKey);
        }

        yield return new WaitForSecondsRealtime(_fSeconds);
        m_hashHeld.Clear();
        Done(true, $"{strKeys} {_fSeconds:F1}초");
    }

    private IEnumerator KeyStep(Key _eKey, float _fHold, float _fAfter)
    {
        if (_eKey == Key.None)
        {
            Done(false, "키 이름을 모른다 (Input System Key 이름: e · space · leftShift · digit1 …)");
            yield break;
        }

        m_hashHeld.Add(_eKey);
        yield return new WaitForSecondsRealtime(Mathf.Max(0.05f, _fHold));
        m_hashHeld.Remove(_eKey);
        yield return new WaitForSecondsRealtime(_fAfter);
        Done(true, $"{_eKey} {_fHold:F1}초");
    }

    private IEnumerator WaitStep(float _fSeconds)
    {
        yield return new WaitForSecondsRealtime(_fSeconds);
        Done(true, $"{_fSeconds:F0}초 기다림");
    }

    // ───────────── 보스전 · 사망 · 부활 ─────────────

    private IEnumerator FightStep(PerfBotStep _refStep)
    {
        string strTarget = string.IsNullOrEmpty(_refStep.Target) == true ? "boss" : _refStep.Target;
        if (ResolveTarget(strTarget, out Vector3 vBoss, out string strWhat, out MonsterCombat refBoss) == false || refBoss == null)
        {
            Done(false, $"싸울 보스를 못 찾았다: {strTarget}");
            yield break;
        }

        int iHits = 0;
        bool bDied = false;
        Action<MonsterCombat> funcHit = _ => ++iHits;
        Action<MonsterCombat> funcDied = _ => bDied = true;
        refBoss.Damaged += funcHit;
        refBoss.Died += funcDied;
        float fRange = _refStep.Distance > 0.0f ? _refStep.Distance : FIGHT_RANGE;
        int iThrown = 0;
        int iRefill = 0;
        string strWalk = "";
        // 싸우는 게 목적이다 — 멀면(FIGHT_WALK_MAX 넘게) 바로 순간이동, 가까우면 걸어가되 FIGHT_WALK_SECONDS 넘으면 순간이동
        float fDist = Flat(BossCenter(refBoss) - m_refPlayer.transform.position).magnitude;
        if (_refStep.Teleport == true || fDist > FIGHT_WALK_MAX)
        {
            TeleportNear(BossCenter(refBoss), fRange * 0.8f);
            yield return new WaitForSecondsRealtime(0.5f);
            strWalk = $"{fDist:F0}m 떨어져 있어 보스 근처로 순간이동";
        }
        else
        {
            yield return WalkTo(BossCenter(refBoss), fRange, FIGHT_WALK_SECONDS, r => strWalk = r);
        }

        // 싸움 시간은 보스 앞에 도착한 뒤부터 잰다
        float fEnd = Time.realtimeSinceStartup + (_refStep.Seconds > 0.0f ? _refStep.Seconds : 60.0f);

        while (Time.realtimeSinceStartup < fEnd && bDied == false && refBoss != null && refBoss.gameObject.activeInHierarchy == true)
        {
            if (m_refPlayer == null || m_refPlayer.Character.HP <= 0)
                break;

            Vector3 vCenter = BossCenter(refBoss);
            if (Flat(vCenter - m_refPlayer.transform.position).magnitude > fRange * 1.6f)
                yield return WalkTo(vCenter, fRange, 30.0f, _ => { });

            bool bOk = false;
            yield return ThrowOnce(vCenter, ok => bOk = ok);
            if (bOk == true)
            {
                ++iThrown;
                yield return new WaitForSecondsRealtime(_refStep.Interval > 0.0f ? _refStep.Interval : 0.4f);
                continue;
            }

            // 손 · 가방이 비었다 — Potion 이 있으면 채워서 계속, 없으면 끝
            if (string.IsNullOrEmpty(_refStep.Potion) == true || iRefill >= 10)
                break;

            ++iRefill;
            int iGranted = 0;
            yield return GrantCore(_refStep.Potion, 5, (ok, _) => iGranted = ok);
            if (iGranted == 0)
                break;
        }

        if (refBoss != null)
        {
            refBoss.Damaged -= funcHit;
            refBoss.Died -= funcDied;
        }

        m_refLog.BossHits += iHits;
        if (bDied == true)
            ++m_refLog.BossKills;

        bool bPlayerDead = m_refPlayer != null && m_refPlayer.Character.HP <= 0;
        Done(iThrown > 0, $"{strWhat} — {strWalk} · {iThrown}개 던짐 · 맞힘 {iHits}번 · {(bDied ? "보스 처치" : bPlayerDead ? "내가 쓰러짐" : "시간 끝 · 보스 생존")}{(iRefill > 0 ? $" · 포션 {iRefill}번 보충" : "")}");
    }

    private static Vector3 BossCenter(MonsterCombat _refBoss)
    {
        Collider refCollider = _refBoss.GetComponentInChildren<Collider>();
        return refCollider != null ? refCollider.bounds.center : _refBoss.transform.position + Vector3.up * 1.5f;
    }

    private IEnumerator DieStep()
    {
        if (m_refPlayer == null)
        {
            Done(false, "내 플레이어가 없다");
            yield break;
        }

        m_refPlayer.TakeDamage(new CommonStruct.AttackInfo { Damage = 999999, AttackPower = 1.0f, Position = m_refPlayer.transform.position });
        yield return new WaitForSecondsRealtime(1.0f);
        bool bDead = m_refPlayer.Character.HP <= 0;
        if (bDead == true)
            ++m_refLog.Deaths;

        Done(bDead, bDead ? "사망" : "피해를 넣었지만 죽지 않았다");
    }

    private IEnumerator RespawnStep(float _fTimeout)
    {
        float fLimit = Time.realtimeSinceStartup + _fTimeout;
        while (Time.realtimeSinceStartup < fLimit)
        {
            if (m_refPlayer != null && m_refPlayer.Character.HP > 0)
            {
                ++m_refLog.Respawns;
                yield return new WaitForSecondsRealtime(1.0f);
                Done(true, $"부활 · 위치 {Fmt(m_refPlayer.transform.position)}");
                yield break;
            }

            RespawnManager refRespawn = FindFirstObjectByType<RespawnManager>();
            if (refRespawn != null)
                refRespawn.Respawn();

            yield return new WaitForSecondsRealtime(0.5f);
        }

        Done(false, $"{_fTimeout:F0}초 안에 부활 못 함 (판이 끝났거나 부활 대기가 길다)");
    }

    // ───────────── 목표 찾기 ─────────────

    // forward · boss[:지역/이름] · monster[:이름] · crystal · village · pos:x,y,z · name:<오브젝트 이름>
    private bool ResolveTarget(string _strTarget, out Vector3 _vPos, out string _strWhat, out MonsterCombat _refMonster)
    {
        _vPos = Vector3.zero;
        _strWhat = _strTarget;
        _refMonster = null;
        if (m_refPlayer == null)
            return false;

        string strTarget = string.IsNullOrEmpty(_strTarget) == true ? "forward" : _strTarget.Trim();
        string strKind = strTarget;
        string strArg = "";
        int iColon = strTarget.IndexOf(':');
        if (iColon > 0)
        {
            strKind = strTarget.Substring(0, iColon);
            strArg = strTarget.Substring(iColon + 1).Trim();
        }

        Vector3 vMe = m_refPlayer.transform.position;
        switch (strKind.ToLowerInvariant())
        {
            case "forward":
            {
                Quaternion tYaw = m_refFsm != null ? m_refFsm.ViewRotation : m_refPlayer.transform.rotation;
                _vPos = vMe + tYaw * Vector3.forward * 10.0f;
                _strWhat = "앞 10m";
                return true;
            }
            case "boss":
            case "monster":
            {
                bool bBoss = strKind.ToLowerInvariant() == "boss";
                _refMonster = NearestMonster(bBoss, strArg, vMe);
                if (_refMonster == null)
                    return false;

                _vPos = BossCenter(_refMonster);
                NormalMonster refData = _refMonster.GetData();
                _strWhat = $"{(bBoss ? "보스" : "몬스터")} {_refMonster.name}{(refData != null ? $"({refData.SpawnArea})" : "")} {Flat(_vPos - vMe).magnitude:F0}m";
                return true;
            }
            case "crystal":
            {
                CrystalCore refCrystal = FindFirstObjectByType<CrystalCore>();
                if (refCrystal == null)
                    return false;

                _vPos = refCrystal.transform.position + Vector3.up;
                _strWhat = "수정구슬";
                return true;
            }
            case "village":
            {
                RespawnManager refRespawn = FindFirstObjectByType<RespawnManager>();
                FieldInfo refField = typeof(RespawnManager).GetField("spawnPoint", BindingFlags.Instance | BindingFlags.NonPublic);
                Transform refPoint = refRespawn != null && refField != null ? refField.GetValue(refRespawn) as Transform : null;
                if (refPoint == null)
                    return false;

                _vPos = refPoint.position;
                _strWhat = "마을(부활 지점)";
                return true;
            }
            case "pos":
            {
                string[] arrPart = strArg.Split(',');
                if (arrPart.Length != 3)
                    return false;

                _vPos = new Vector3(ParseFloat(arrPart[0]), ParseFloat(arrPart[1]), ParseFloat(arrPart[2]));
                _strWhat = $"좌표 {Fmt(_vPos)}";
                return true;
            }
            case "name":
            {
                GameObject refObj = GameObject.Find(strArg);
                if (refObj == null)
                    return false;

                _vPos = refObj.transform.position + Vector3.up;
                _strWhat = refObj.name;
                return true;
            }
            default:
                return false;
        }
    }

    private static readonly string[][] m_arrAreaAlias =
    {
        new[] { "Plain", "평원", "초원" },
        new[] { "Forest", "숲" },
        new[] { "Desert", "사막" },
        new[] { "Glacier", "빙하", "얼음", "설원" },
        new[] { "Volcano", "화산", "용암" },
    };

    private static MonsterCombat NearestMonster(bool _bBoss, string _strFilter, Vector3 _vFrom)
    {
        string strArea = "";
        for (int a = 0; a < m_arrAreaAlias.Length && _strFilter.Length > 0; ++a)
        {
            for (int k = 0; k < m_arrAreaAlias[a].Length; ++k)
            {
                if (_strFilter.IndexOf(m_arrAreaAlias[a][k], StringComparison.OrdinalIgnoreCase) >= 0)
                    strArea = m_arrAreaAlias[a][0];
            }
        }

        MonsterCombat refBest = null;
        float fBest = float.MaxValue;
        MonsterCombat[] arrMonster = FindObjectsByType<MonsterCombat>(FindObjectsSortMode.None);
        for (int i = 0; i < arrMonster.Length; ++i)
        {
            MonsterCombat refMonster = arrMonster[i];
            if ((refMonster is BossCombat) != _bBoss || refMonster.gameObject.activeInHierarchy == false)
                continue;

            NormalMonster refData = refMonster.GetData();
            if (refData != null && refData.HP <= 0)
                continue;

            if (strArea.Length > 0 && (refData == null || refData.SpawnArea.ToString() != strArea))
                continue;

            if (strArea.Length == 0 && _strFilter.Length > 0 && refMonster.name.IndexOf(_strFilter, StringComparison.OrdinalIgnoreCase) < 0
                && (refData == null || refData.Name == null || refData.Name.IndexOf(_strFilter, StringComparison.OrdinalIgnoreCase) < 0))
                continue;

            float fDist = (refMonster.transform.position - _vFrom).sqrMagnitude;
            if (fDist < fBest)
            {
                fBest = fDist;
                refBest = refMonster;
            }
        }

        return refBest;
    }

    // ───────────── 기록 ─────────────

    private string Snapshot()
    {
        if (m_refPlayer == null)
            return "내 플레이어 없음";

        string strHand = m_refHand == null ? "손 없음" : $"손 {(m_refHand.FocusedPotion != null ? "있음" : "빔")}/{(m_refHand.OtherPotion != null ? "있음" : "빔")}";
        return $"위치 {Fmt(m_refPlayer.transform.position)} · HP {m_refPlayer.Character.HP}/{m_refPlayer.Character.MaxHP} · {strHand} · 던짐 {m_refLog.Thrown} · 마심 {m_refLog.Drunk}";
    }

    private void WriteLog(float _fSeconds, bool _bFinished)
    {
        if (m_strLogPath.Length == 0)
            return;

        m_refLog.Seconds = _fSeconds;
        m_refLog.Finished = _bFinished;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(m_strLogPath)));
            File.WriteAllText(m_strLogPath, JsonUtility.ToJson(m_refLog, true));
        }
        catch (Exception refEx)
        {
            Debug.LogWarning($"[성능 진단 봇] 기록을 못 썼다: {refEx.Message}");
        }
    }

    private void WriteCatalog()
    {
        if (m_strCatalogPath.Length == 0 || m_refPlayer == null)
            return;

        PerfBotCatalog refCatalog = new PerfBotCatalog { Scene = SceneManager.GetActiveScene().name, PlayerPosition = m_refPlayer.transform.position };
        PotionData[] arrPotion = Resources.LoadAll<PotionData>(PotionDataManager.potionFolderPath);
        for (int i = 0; i < arrPotion.Length; ++i)
            refCatalog.Potions.Add(new PerfBotNamed { Id = arrPotion[i].potionID, Name = arrPotion[i].potionName, Type = arrPotion[i].potionType.ToString() });

        Vector3 vMe = m_refPlayer.transform.position;
        List<PerfBotTarget> listMonster = new List<PerfBotTarget>();
        MonsterCombat[] arrMonster = FindObjectsByType<MonsterCombat>(FindObjectsSortMode.None);
        for (int i = 0; i < arrMonster.Length; ++i)
        {
            if (arrMonster[i].gameObject.activeInHierarchy == false)
                continue;

            NormalMonster refData = arrMonster[i].GetData();
            PerfBotTarget refTarget = new PerfBotTarget
            {
                Name = refData != null && string.IsNullOrEmpty(refData.Name) == false ? $"{arrMonster[i].name} ({refData.Name})" : arrMonster[i].name,
                Area = refData != null ? refData.SpawnArea.ToString() : "",
                Position = arrMonster[i].transform.position,
                Hp = refData != null ? refData.HP : 0,
                MaxHp = refData != null ? refData.MaxHP : 0,
                Distance = Vector3.Distance(vMe, arrMonster[i].transform.position),
            };

            if (arrMonster[i] is BossCombat)
                refCatalog.Bosses.Add(refTarget);
            else
                listMonster.Add(refTarget);
        }

        listMonster.Sort((_refA, _refB) => _refA.Distance.CompareTo(_refB.Distance));
        refCatalog.MonsterCount = listMonster.Count;
        refCatalog.Monsters.AddRange(listMonster.GetRange(0, Mathf.Min(MONSTER_LIST, listMonster.Count)));
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(m_strCatalogPath)));
            File.WriteAllText(m_strCatalogPath, JsonUtility.ToJson(refCatalog, true));
        }
        catch (Exception refEx)
        {
            Debug.LogWarning($"[성능 진단 봇] 목록을 못 썼다: {refEx.Message}");
        }
    }

    // ───────────── 작은 도우미 ─────────────

    private static Key ParseKey(string _strKey)
    {
        if (string.IsNullOrEmpty(_strKey) == true)
            return Key.None;

        string strKey = _strKey.Trim();
        if (strKey.Length == 1 && char.IsDigit(strKey[0]) == true)
            strKey = "Digit" + strKey;

        return Enum.TryParse(strKey, true, out Key eKey) == true ? eKey : Key.None;
    }

    private static float ParseFloat(string _strValue)
    {
        float.TryParse(_strValue.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float fValue);
        return fValue;
    }

    private static Vector3 Flat(Vector3 _vValue)
    {
        return new Vector3(_vValue.x, 0.0f, _vValue.z);
    }

    private static string Fmt(Vector3 _vValue)
    {
        return $"({_vValue.x:F0}, {_vValue.y:F0}, {_vValue.z:F0})";
    }
}
