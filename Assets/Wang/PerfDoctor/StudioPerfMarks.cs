using System.Collections.Generic;
using Unity.Profiling;
using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

/*///////////////////////////////////////////
            StudioPerfMarks
기능 : 성능 진단 구간 표시 — 기록 중에 "포션" · "블랙홀" · "보스전" 처럼 지금 하는 일을 적으면
       그 프레임에 프로파일러 마커 StudioPerf.Mark:<이름> 을 하나 찍는다 → StudioPerfAnalyzer 가 구간별 프레임 · GC 를 따로 낸다
       입력: 게임 창에서 Enter → 이름 → Enter (Esc 취소) · 에디터 진단이면 진단 창의 '구간' 칸에서도
       빌드는 StudioPerfCapture, 에디터는 StudioPerfLive 가 기록을 시작할 때 Install 한다 — 진단이 아닐 땐 없다
       이름이 StudioPerf 로 시작해 이 스크립트의 시간 · 할당은 측정 도구 몫으로 빠진다
       씬을 불러오면 '씬 <이름>' 구간을 스스로 찍는다 (MarkScene) — 사람이 적은 이름은 그 안을 더 나눈다
 *///////////////////////////////////////////

[DefaultExecutionOrder(-30990)]
public sealed class StudioPerfMarks : MonoBehaviour
{
    public const string MARKER_PREFIX = "StudioPerf.Mark:";
    public const string SCENE_MARK_PREFIX = "씬 ";
    public const int MAX_LABEL = 40;
    private const float HINT_SECONDS = 5.0f;

    private static StudioPerfMarks m_refInstance = null;
    private static string m_strPending = null;
    private static string m_strCurrent = "";
    private static string m_strDeferred = null;

    private readonly Dictionary<string, ProfilerMarker> m_hashMarker = new Dictionary<string, ProfilerMarker>();
    private StudioPerfMarkBox m_refBox = null;

    public static bool Installed => m_refInstance != null;
    public static string Current => m_strCurrent;

    public static void Install()
    {
        if (m_refInstance != null)
            return;

        m_strPending = null;
        m_strDeferred = null;
        m_strCurrent = "";
        GameObject refObj = new GameObject(nameof(StudioPerfMarks));
        DontDestroyOnLoad(refObj);
        m_refInstance = refObj.AddComponent<StudioPerfMarks>();
        m_refInstance.m_refBox = refObj.AddComponent<StudioPerfMarkBox>();
        m_refInstance.m_refBox.ShowHint(HINT_SECONDS);
    }

    public static void Uninstall()
    {
        if (m_refInstance == null)
            return;

        Destroy(m_refInstance.gameObject);
        m_refInstance = null;
    }

    // 다음 프레임(Update)에 마커를 찍는다 — 진단 창에서 불러도 게임 프레임 안에 남게
    public static void Mark(string _strLabel)
    {
        string strLabel = Clean(_strLabel);
        if (strLabel.Length == 0)
            return;

        m_strPending = strLabel;
    }

    // 씬 구간은 사람이 같은 프레임에 적은 이름보다 먼저 — 사람 것은 다음 프레임으로 밀린다
    public static void MarkScene(string _strScene)
    {
        if (m_strPending != null && m_strPending.StartsWith(SCENE_MARK_PREFIX, System.StringComparison.Ordinal) == false)
            m_strDeferred = m_strPending;

        m_strPending = SCENE_MARK_PREFIX + Clean(_strScene);
    }

    public static string Clean(string _strLabel)
    {
        if (string.IsNullOrEmpty(_strLabel) == true)
            return "";

        string strLabel = _strLabel.Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ').Trim();
        if (strLabel.Length > MAX_LABEL)
            strLabel = strLabel.Substring(0, MAX_LABEL);

        return strLabel;
    }

    private void Update()
    {
        if (m_strPending != null)
        {
            string strLabel = m_strPending;
            m_strPending = null;
            if (m_hashMarker.TryGetValue(strLabel, out ProfilerMarker tMarker) == false)
            {
                tMarker = new ProfilerMarker(MARKER_PREFIX + strLabel);
                m_hashMarker.Add(strLabel, tMarker);
            }

            tMarker.Begin();
            tMarker.End();
            m_strCurrent = strLabel;
            m_refBox.ShowToast(strLabel);
        }
        else if (m_strDeferred != null)
        {
            m_strPending = m_strDeferred;
            m_strDeferred = null;
        }

        if (m_refBox.IsOpen == false && EnterPressed() == true && TextFieldFocused() == false)
            m_refBox.Open();
    }

    private void OnDestroy()
    {
        if (m_refInstance == this)
            m_refInstance = null;
    }

    private static bool EnterPressed()
    {
#if ENABLE_INPUT_SYSTEM
        Keyboard refKeyboard = Keyboard.current;
        return refKeyboard != null && (refKeyboard.enterKey.wasPressedThisFrame == true || refKeyboard.numpadEnterKey.wasPressedThisFrame == true);
#else
        return Input.GetKeyDown(KeyCode.Return) == true || Input.GetKeyDown(KeyCode.KeypadEnter) == true;
#endif
    }

    // 게임 UI 입력칸(로그인 · 채팅)에 쓰는 중이면 그쪽 Enter 다
    private static bool TextFieldFocused()
    {
        UnityEngine.EventSystems.EventSystem refEvents = UnityEngine.EventSystems.EventSystem.current;
        if (refEvents == null || refEvents.currentSelectedGameObject == null)
            return false;

        GameObject refSelected = refEvents.currentSelectedGameObject;
        return refSelected.GetComponent<TMPro.TMP_InputField>() != null || refSelected.GetComponent<UnityEngine.UI.InputField>() != null;
    }
}
