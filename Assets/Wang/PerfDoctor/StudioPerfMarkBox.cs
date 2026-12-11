using System.Collections.Generic;
using System.Text;
using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
#endif

/*///////////////////////////////////////////
            StudioPerfMarkBox
기능 : 성능 진단 구간 입력칸 (게임 창 왼쪽 아래) — StudioPerfMarks 가 Enter 를 보면 연다
       열려 있는 동안 게임 입력(InputAction)을 잠깐 끈다 — 한글 '블랙홀'을 치면 Q · F · R 이 눌려 포션을 꺼내는 일을 막는다
       글자는 Input System 의 글자 입력 · IME 조합으로 받는다 (Enter 때 아직 조합 중인 글자까지 넣는다)
       열려 있거나 알림을 보일 때만 켜져 OnGUI 가 돈다 — 평소엔 꺼져 있어 측정에 안 섞인다
 *///////////////////////////////////////////

public sealed class StudioPerfMarkBox : MonoBehaviour
{
    private const float TOAST_SECONDS = 1.5f;
    private const float MARGIN = 16.0f;
    private const float MAX_WIDTH = 560.0f;

    private readonly StringBuilder m_refText = new StringBuilder(StudioPerfMarks.MAX_LABEL);
    private string m_strComposition = "";
    private bool m_bOpen = false;
    private int m_iOpenFrame = -1;
    private float m_fShowUntil = 0.0f;
    private string m_strMessage = "";
    private GUIStyle m_refStyle = null;
    private GUIStyle m_refSmall = null;
#if ENABLE_INPUT_SYSTEM
    private Keyboard m_refKeyboard = null;
    private List<InputAction> m_listPaused = null;
#else
    private string m_strField = "";
#endif

    public bool IsOpen => m_bOpen;

    private void Awake()
    {
        enabled = false;
    }

    public void ShowHint(float _fSeconds)
    {
        m_strMessage = "성능 진단 기록 중 — Enter 로 구간 이름 (예: 포션 · 블랙홀 · 보스전)";
        m_fShowUntil = Time.unscaledTime + _fSeconds;
        enabled = true;
    }

    public void ShowToast(string _strLabel)
    {
        m_strMessage = $"구간 ▸ {_strLabel}";
        m_fShowUntil = Time.unscaledTime + TOAST_SECONDS;
        enabled = true;
    }

    public void Open()
    {
        if (m_bOpen == true)
            return;

        m_bOpen = true;
        m_iOpenFrame = Time.frameCount;
        m_refText.Length = 0;
        m_strComposition = "";
        enabled = true;
#if ENABLE_INPUT_SYSTEM
        m_refKeyboard = Keyboard.current;
        if (m_refKeyboard != null)
        {
            m_refKeyboard.onTextInput += OnTextInput;
            m_refKeyboard.onIMECompositionChange += OnComposition;
            m_refKeyboard.SetIMEEnabled(true);
        }

        m_listPaused = InputSystem.ListEnabledActions();
        for (int i = 0; i < m_listPaused.Count; ++i)
            m_listPaused[i].Disable();
#else
        m_strField = "";
#endif
    }

    private void Close()
    {
        if (m_bOpen == false)
            return;

        m_bOpen = false;
#if ENABLE_INPUT_SYSTEM
        if (m_refKeyboard != null)
        {
            m_refKeyboard.onTextInput -= OnTextInput;
            m_refKeyboard.onIMECompositionChange -= OnComposition;
            m_refKeyboard.SetIMEEnabled(false);
            m_refKeyboard = null;
        }

        if (m_listPaused != null)
        {
            for (int i = 0; i < m_listPaused.Count; ++i)
            {
                try
                {
                    m_listPaused[i].Enable();
                }
                catch (System.Exception)
                {
                    // 그 사이 사라진 액션 — 다시 켤 게 없다
                }
            }

            m_listPaused = null;
        }
#endif
    }

    private void Submit(string _strText)
    {
        Close();
        if (StudioPerfMarks.Clean(_strText).Length > 0)
            StudioPerfMarks.Mark(_strText);
    }

    private void OnDisable()
    {
        Close();
    }

#if ENABLE_INPUT_SYSTEM
    private void OnTextInput(char _cChar)
    {
        if (char.IsControl(_cChar) == true || m_refText.Length >= StudioPerfMarks.MAX_LABEL)
            return;

        m_refText.Append(_cChar);
    }

    private void OnComposition(IMECompositionString _tComposition)
    {
        m_strComposition = _tComposition.ToString();
    }
#endif

    private void Update()
    {
        if (m_bOpen == false)
        {
            if (Time.unscaledTime > m_fShowUntil)
                enabled = false;

            return;
        }

#if ENABLE_INPUT_SYSTEM
        // 연 그 프레임의 Enter 는 여는 데 쓴 것이다
        if (m_refKeyboard == null || Time.frameCount == m_iOpenFrame)
            return;

        if (m_refKeyboard.escapeKey.wasPressedThisFrame == true)
        {
            Close();
            return;
        }

        if (m_refKeyboard.enterKey.wasPressedThisFrame == true || m_refKeyboard.numpadEnterKey.wasPressedThisFrame == true)
        {
            Submit(m_refText.ToString() + m_strComposition);
            return;
        }

        if (m_refKeyboard.backspaceKey.wasPressedThisFrame == true && m_strComposition.Length == 0 && m_refText.Length > 0)
            m_refText.Length -= 1;
#endif
    }

    private void OnGUI()
    {
        if (m_refStyle == null)
        {
            int iSize = Mathf.Clamp(Screen.height / 40, 14, 28);
            m_refStyle = new GUIStyle(GUI.skin.label) { fontSize = iSize, wordWrap = false, richText = false };
            m_refStyle.normal.textColor = Color.white;
            m_refSmall = new GUIStyle(m_refStyle) { fontSize = Mathf.Max(11, iSize * 3 / 4) };
            m_refSmall.normal.textColor = new Color(1.0f, 1.0f, 1.0f, 0.7f);
        }

        GUI.depth = -1000;
        float fLine = m_refStyle.fontSize * 1.6f;
        float fWidth = Mathf.Min(MAX_WIDTH, Screen.width - MARGIN * 2.0f);
        float fHeight = m_bOpen == true ? fLine * 2.2f : fLine * 1.2f;
        Rect tBox = new Rect(MARGIN, Screen.height - MARGIN - fHeight, fWidth, fHeight);
        Color tOld = GUI.color;
        GUI.color = new Color(0.0f, 0.0f, 0.0f, 0.72f);
        GUI.DrawTexture(tBox, Texture2D.whiteTexture);
        GUI.color = tOld;

        Rect tLine = new Rect(tBox.x + 10.0f, tBox.y + 4.0f, tBox.width - 20.0f, fLine);
        if (m_bOpen == false)
        {
            GUI.Label(tLine, m_strMessage, m_refStyle);
            return;
        }

#if ENABLE_INPUT_SYSTEM
        bool bCaret = Mathf.Repeat(Time.unscaledTime, 1.0f) < 0.5f;
        GUI.Label(tLine, $"구간 ▸ {m_refText}{m_strComposition}{(bCaret == true ? "|" : " ")}", m_refStyle);
        if (m_refKeyboard != null)
            m_refKeyboard.SetIMECursorPosition(new Vector2(tLine.x, tLine.yMax));
#else
        Event refEvent = Event.current;
        if (refEvent.type == EventType.KeyDown && Time.frameCount != m_iOpenFrame && (refEvent.keyCode == KeyCode.Return || refEvent.keyCode == KeyCode.KeypadEnter))
        {
            refEvent.Use();
            Submit(m_strField);
            return;
        }

        if (refEvent.type == EventType.KeyDown && refEvent.keyCode == KeyCode.Escape)
        {
            refEvent.Use();
            Close();
            return;
        }

        GUI.SetNextControlName(nameof(StudioPerfMarkBox));
        m_strField = GUI.TextField(tLine, m_strField, StudioPerfMarks.MAX_LABEL, m_refStyle);
        GUI.FocusControl(nameof(StudioPerfMarkBox));
#endif
        string strNow = StudioPerfMarks.Current.Length > 0 ? $" · 지금: {StudioPerfMarks.Current}" : "";
        GUI.Label(new Rect(tLine.x, tLine.yMax, tLine.width, fLine), $"Enter 확인 · Esc 취소 (입력하는 동안 게임 조작은 잠깐 멈춘다){strNow}", m_refSmall);
    }
}
