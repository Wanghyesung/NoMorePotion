using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

/*///////////////////////////////////////////
            StudioPerfDoctorWindow
기능 : 성능 진단 창 (메뉴는 PerfDoctorEnv) — 조작판만 둔다. 결과(숫자 · 그래프 · 봇 단계 · Claude 보고)는 HTML 보고서에서 본다
       테스트: 하위 세션(작업 사본 Unity)이 빌드 → 플레이(Claude 봇 · 직접) → 분석 → Claude 보고 → HTML
               이 에디터(메인 세션)는 멈추지 않는다 — 테스트하는 동안 계속 작업한다 (StudioPerfAgentBridge → Tools/PerfDoctor/perf-agent.ps1)
       고치기: HTML 의 Claude 보고 번호로 해결 → PR (작업 사본에서 고치고 재고 올린다) · 심화 분석
       접힌 칸: 에디터에서 바로 재기(Play 모드 · 이 에디터를 쓴다) · 반입 설정 자동 개선 · 자동으로 돌리기(PR 댓글 · 매일 밤)
 *///////////////////////////////////////////

public sealed class StudioPerfDoctorWindow : EditorWindow
{
    private const string PREF_MINUTES = "StudioPerfDoctor.Minutes";
    private const string PREF_WHO = "StudioPerfDoctor.Who";
    private const string PREF_HTML = "StudioPerfDoctor.OpenHtml";
    private const string PREF_INSTRUCTION = "StudioPerfDoctor.Instruction";
    private const string SESSION_SEEN = "StudioPerfDoctor.SeenStatus";
    private const string MARK_CONTROL = "StudioPerfDoctor.Mark";
    private const string CLAUDE_OPEN = "<script id=\"claude-report\" type=\"text/markdown\">";
    private const int DEFAULT_MINUTES = 3;
    private const int FIX_ROWS = 40;
    private const float GAP = 12.0f;
    private static readonly string[] m_arrWho = { "Claude 가 플레이", "내가 직접 플레이" };

    [SerializeField] private Vector2 m_vScroll = Vector2.zero;
    [SerializeField] private string m_strInstruction = "";
    [SerializeField] private string m_strFixItems = "";
    [SerializeField] private bool m_bEditorOpen = false;
    [SerializeField] private bool m_bImportOpen = false;
    [SerializeField] private bool m_bAutoOpen = false;

    private int m_iMinutes = DEFAULT_MINUTES;
    private int m_iWho = 0;
    private bool m_bOpenHtml = true;
    private string m_strMark = "";
    private string m_strAgentError = "";
    private string m_strClaude = "";
    private string m_strGh = "";
    private double m_dNextToolCheck = 0.0;
    private double m_dNextRepaint = 0.0;

    // 최신 결과 (HTML 버튼 · 해결 대상)
    private string m_strReportPath = "";
    private string m_strReportSummary = "";
    private bool m_bReportOk = false;
    private bool m_bReportHasClaude = false;
    private long m_lReportTicks = 0;

    // 반입 설정 자동 개선 — 펼칠 때만 결과 JSON 을 읽는다
    private PerfDoctorReport m_refFixReport = null;
    private string m_strFixReportPath = "";
    private List<PerfFixItem> m_listFix = new List<PerfFixItem>();
    private bool m_bFixScanned = false;
    private bool m_bFixScanning = false;

    private GUIStyle m_refTitle = null;
    private GUIStyle m_refSection = null;
    private GUIStyle m_refBody = null;
    private GUIStyle m_refHint = null;
    private GUIStyle m_refCard = null;
    private GUIStyle m_refBig = null;
    private GUIStyle m_refButton = null;
    private GUIStyle m_refText = null;
    private GUIStyle m_refField = null;
    private GUIStyle m_refFold = null;

    public static void Open()
    {
        StudioPerfDoctorWindow refWindow = GetWindow<StudioPerfDoctorWindow>("성능 진단");
        refWindow.minSize = new Vector2(440.0f, 520.0f);
        refWindow.Show();
    }

    // 진단이 실패해 HTML 이 없을 때 — 창을 열어 요약(실패 이유)을 보인다
    public static void ShowReport(string _strPath)
    {
        StudioPerfDoctorWindow refWindow = GetWindow<StudioPerfDoctorWindow>("성능 진단");
        refWindow.m_lReportTicks = 0;
        refWindow.RefreshReport();
        refWindow.Focus();
    }

    private void OnEnable()
    {
        m_iMinutes = Mathf.Clamp(EditorPrefs.GetInt(PREF_MINUTES, DEFAULT_MINUTES), StudioPerfDoctor.MIN_MINUTES, StudioPerfDoctor.MAX_MINUTES);
        m_iWho = Mathf.Clamp(EditorPrefs.GetInt(PREF_WHO, 0), 0, 1);
        m_bOpenHtml = EditorPrefs.GetBool(PREF_HTML, true);
        if (string.IsNullOrEmpty(m_strInstruction) == true)
            m_strInstruction = EditorPrefs.GetString(PREF_INSTRUCTION, "");

        RefreshReport();

        // 창이 열릴 때의 상태는 이미 본 것으로 친다 — 이후 바뀐 것만 따라간다
        PerfAgentStatus refStatus = StudioPerfAgentBridge.ReadStatus();
        if (refStatus != null && SessionState.GetString(SESSION_SEEN, "").Length == 0)
            SessionState.SetString(SESSION_SEEN, StatusKey(refStatus));
    }

    private void Update()
    {
        if (StudioPerfLive.State != StudioPerfLive.eState.Idle || PerfDoctorEnv.IsBusy() == true)
        {
            Repaint();
            return;
        }

        // 하위 세션의 진행 · 새 결과를 1초마다 본다
        if (EditorApplication.timeSinceStartup < m_dNextRepaint)
            return;

        m_dNextRepaint = EditorApplication.timeSinceStartup + 1.0;
        FollowAgent();
        RefreshReport();
        Repaint();
    }

    private static string StatusKey(PerfAgentStatus _refStatus)
    {
        return _refStatus.State + "|" + _refStatus.Updated + "|" + _refStatus.Output;
    }

    // 하위 세션이 끝나면(보고까지 넣은 HTML 이 생기면) 한 번 연다
    private void FollowAgent()
    {
        PerfAgentStatus refStatus = StudioPerfAgentBridge.ReadStatus();
        if (refStatus == null)
            return;

        string strKey = StatusKey(refStatus);
        string strSeen = SessionState.GetString(SESSION_SEEN, "");
        if (strKey == strSeen)
            return;

        SessionState.SetString(SESSION_SEEN, strKey);
        if (strSeen.Length == 0 || refStatus.State != "done" || m_bOpenHtml == false)
            return;

        string strOut = refStatus.Output ?? "";
        if (strOut.EndsWith(".html", System.StringComparison.OrdinalIgnoreCase) == true && File.Exists(strOut) == true)
            EditorUtility.OpenWithDefaultApp(strOut);
    }

    // 가장 새 결과의 요약 · Claude 보고가 들었는지 (파일이 바뀌었을 때만 다시 읽는다)
    private void RefreshReport()
    {
        string strLatest = StudioPerfDoctor.LatestReport();
        if (string.IsNullOrEmpty(strLatest) == true || File.Exists(strLatest) == false)
        {
            m_strReportPath = "";
            m_bReportOk = false;
            m_bReportHasClaude = false;
            return;
        }

        string strHtml = Path.ChangeExtension(strLatest, ".html");
        long lTicks = File.GetLastWriteTimeUtc(strLatest).Ticks ^ (File.Exists(strHtml) == true ? File.GetLastWriteTimeUtc(strHtml).Ticks : 0);
        if (strLatest == m_strReportPath && lTicks == m_lReportTicks)
            return;

        m_strReportPath = strLatest;
        m_lReportTicks = lTicks;
        m_strReportSummary = "";
        m_bReportOk = false;
        PerfDoctorReportHead refHead = ReadHead(strLatest);
        if (refHead != null)
        {
            m_strReportSummary = refHead.Summary ?? "";
            m_bReportOk = string.IsNullOrEmpty(refHead.HtmlPath) == false;
        }

        m_bReportHasClaude = HtmlHasClaude(strHtml);
    }

    // 보고서 JSON 은 수 MB — 요약 · HTML 경로만 받는다. 파일이 바뀔 때 한 번만 읽는다
    private static PerfDoctorReportHead ReadHead(string _strPath)
    {
        try
        {
            return JsonUtility.FromJson<PerfDoctorReportHead>(File.ReadAllText(_strPath));
        }
        catch (System.Exception)
        {
            return null;
        }
    }

    private static bool HtmlHasClaude(string _strHtml)
    {
        if (File.Exists(_strHtml) == false)
            return false;

        try
        {
            string strText = File.ReadAllText(_strHtml);
            int iOpen = strText.IndexOf(CLAUDE_OPEN, System.StringComparison.Ordinal);
            if (iOpen < 0)
                return false;

            int iStart = iOpen + CLAUDE_OPEN.Length;
            int iEnd = strText.IndexOf("</script>", iStart, System.StringComparison.Ordinal);
            return iEnd > iStart && strText.Substring(iStart, iEnd - iStart).Trim().Length > 0;
        }
        catch (System.Exception)
        {
            return false;
        }
    }

    private void OnGUI()
    {
        EnsureStyles();
        CheckTools();
        m_vScroll = EditorGUILayout.BeginScrollView(m_vScroll);
        GUILayout.Space(GAP);
        GUILayout.Label("성능 진단", m_refTitle);
        GUILayout.Label("테스트는 하위 세션(작업 사본 Unity)이 빌드 · 플레이 · 분석까지 한다. 이 에디터는 그동안 계속 쓸 수 있다. 결과는 HTML 로 본다.", m_refHint);
        GUILayout.Space(GAP);

        DrawSetupWarnings();
        DrawTest();
        DrawStatus();
        DrawFix();
        DrawEditorRun();
        DrawImportFix();
        DrawAuto();
        GUILayout.Space(GAP * 2.0f);
        EditorGUILayout.EndScrollView();
    }

    private void CheckTools()
    {
        if (EditorApplication.timeSinceStartup < m_dNextToolCheck)
            return;

        m_dNextToolCheck = EditorApplication.timeSinceStartup + 5.0;
        m_strClaude = StudioPerfAgentBridge.FindClaude();
        m_strGh = StudioPerfAgentBridge.FindGh();
    }

    // 대화 상자 · 파일 창은 그리는 도중에 열면 레이아웃이 깨진다 (EndLayoutGroup 오류) — 다 그린 뒤에 연다
    private void Defer(System.Action _funcWork)
    {
        EditorApplication.delayCall += () =>
        {
            _funcWork();
            Repaint();
        };
    }

    private static bool AgentBusy()
    {
        return StudioPerfAgentBridge.AgentRunning();
    }

    // ───────────── 1. 테스트 ─────────────

    private void DrawTest()
    {
        EditorGUILayout.BeginVertical(m_refCard);
        GUILayout.Label("테스트", m_refSection);
        GUILayout.Space(8.0f);

        int iWho = GUILayout.Toolbar(m_iWho, m_arrWho, m_refButton);
        if (iWho != m_iWho)
        {
            m_iWho = iWho;
            EditorPrefs.SetInt(PREF_WHO, m_iWho);
        }

        GUILayout.Space(10.0f);
        EditorGUILayout.BeginHorizontal();
        GUILayout.Label("플레이 시간", m_refBody, GUILayout.Width(84.0f));
        int iMinutes = EditorGUILayout.IntSlider(m_iMinutes, StudioPerfDoctor.MIN_MINUTES, StudioPerfDoctor.MAX_MINUTES);
        GUILayout.Label("분", m_refBody, GUILayout.Width(20.0f));
        EditorGUILayout.EndHorizontal();
        if (iMinutes != m_iMinutes)
        {
            m_iMinutes = iMinutes;
            EditorPrefs.SetInt(PREF_MINUTES, m_iMinutes);
        }

        if (m_iWho == 0)
        {
            GUILayout.Space(10.0f);
            GUILayout.Label("하고 싶은 플레이 — 비우면 Claude 가 알아서 골고루 해 본다", m_refBody);
            string strInstruction = EditorGUILayout.TextArea(m_strInstruction, m_refText, GUILayout.MinHeight(64.0f));
            if (strInstruction != m_strInstruction)
            {
                m_strInstruction = strInstruction;
                EditorPrefs.SetString(PREF_INSTRUCTION, m_strInstruction);
            }

            GUILayout.Label("예: 포션 여러 개 던져 보고, 숲 보스랑 1분 싸우고, 일부러 죽었다 부활해 봐", m_refHint);
        }

        GUILayout.Space(12.0f);
        bool bCan = AgentBusy() == false && (m_iWho == 1 || m_strClaude.Length > 0);
        using (new EditorGUI.DisabledScope(bCan == false))
        {
            string strLabel = m_iWho == 1
                ? $"테스트 시작 — 내가 {m_iMinutes}분 플레이"
                : string.IsNullOrWhiteSpace(m_strInstruction) == true ? $"테스트 시작 — Claude 가 알아서 {m_iMinutes}분" : $"테스트 시작 — 지시대로 {m_iMinutes}분";
            if (GUILayout.Button(strLabel, m_refBig) == true)
                m_strAgentError = StartTest();
        }

        GUILayout.Space(8.0f);
        string strHelp = m_iWho == 0
            ? "작업 사본 맞추기 → 개발 빌드 → 게임 창이 떠서 봇이 플레이(건드리지 않아도 된다) → 분석 → Claude 가 보고를 써서 HTML 로 연다."
            : "작업 사본 맞추기 → 개발 빌드 → 게임 창이 뜨면 직접 플레이한다(시간이 되면 저절로 닫힌다) → 분석 → HTML 로 연다.";
        GUILayout.Label(strHelp + " 처음 한 번은 작업 사본을 만드느라 오래 걸린다.", m_refHint);
        if (m_strAgentError.Length > 0)
            EditorGUILayout.HelpBox(m_strAgentError, MessageType.Warning);

        EditorGUILayout.EndVertical();
    }

    private string StartTest()
    {
        if (m_iWho == 1)
            return StudioPerfAgentBridge.StartAgent("human", $"-Minutes {m_iMinutes}");

        // 지시는 파일로 넘긴다 (비어 있으면 자동) — 명령줄 따옴표 · 줄바꿈 문제를 피한다
        string strFile = Path.Combine(StudioPerfAgentBridge.AgentDir, $"instruction-{PerfDoctorEnv.Stamp()}.txt");
        PerfDoctorEnv.Write(strFile, (m_strInstruction ?? "").Trim());
        return StudioPerfAgentBridge.StartAgent("play", $"-Minutes {m_iMinutes} -InstructionFile \"{strFile}\"");
    }

    // ───────────── 2. 진행 · 결과 ─────────────

    private void DrawStatus()
    {
        EditorGUILayout.BeginVertical(m_refCard);
        PerfAgentStatus refStatus = StudioPerfAgentBridge.ReadStatus();
        if (AgentBusy() == true && refStatus != null)
        {
            GUILayout.Label($"진행 중 — {ModeWord(refStatus.Mode)}{Elapsed(refStatus)}", m_refSection);
            GUILayout.Space(6.0f);
            GUILayout.Label(refStatus.Message, m_refBody);
            if (string.IsNullOrEmpty(refStatus.Detail) == false)
                GUILayout.Label($"지금: {refStatus.Detail}", m_refHint);

            GUILayout.Space(8.0f);
            if (GUILayout.Button("멈춤", m_refButton, GUILayout.Width(100.0f)) == true)
            {
                Defer(() =>
                {
                    if (EditorUtility.DisplayDialog("성능 진단 — 멈춤", "돌고 있는 테스트(에이전트 · 작업 사본 Unity · 게임)를 끈다.", "멈춤", "계속") == true)
                        m_strAgentError = StudioPerfAgentBridge.StopAgent();
                });
            }
        }
        else
        {
            GUILayout.Label("결과", m_refSection);
            GUILayout.Space(6.0f);
            if (refStatus != null && refStatus.State == "failed")
                EditorGUILayout.HelpBox($"마지막 [{ModeWord(refStatus.Mode)}] 실패 ({refStatus.Updated}) — {refStatus.Message}", MessageType.Error);
            else if (refStatus != null && refStatus.State == "done")
                GUILayout.Label($"마지막 [{ModeWord(refStatus.Mode)}] 끝 ({refStatus.Updated}) — {refStatus.Message}", m_refHint);

            if (m_strReportPath.Length == 0)
            {
                GUILayout.Label("아직 결과가 없다 — 위에서 테스트를 시작한다.", m_refBody);
            }
            else
            {
                string strName = Path.GetFileNameWithoutExtension(m_strReportPath);
                GUILayout.Label(strName + (m_bReportHasClaude == true ? " · Claude 보고 있음" : ""), m_refBody);
                if (m_strReportSummary.Length > 0)
                    GUILayout.Label(m_strReportSummary, m_refHint);
            }
        }

        if (refStatus != null && string.IsNullOrEmpty(refStatus.PrUrl) == false)
        {
            GUILayout.Space(4.0f);
            if (GUILayout.Button($"PR 열기 — {refStatus.PrUrl}", EditorStyles.linkLabel) == true)
                Application.OpenURL(refStatus.PrUrl);
        }

        GUILayout.Space(10.0f);
        EditorGUILayout.BeginHorizontal();
        string strHtml = m_strReportPath.Length > 0 ? Path.ChangeExtension(m_strReportPath, ".html") : "";
        using (new EditorGUI.DisabledScope(strHtml.Length == 0 || File.Exists(strHtml) == false))
        {
            if (GUILayout.Button("결과 보기 (HTML)", m_refButton) == true)
                EditorUtility.OpenWithDefaultApp(strHtml);
        }

        if (GUILayout.Button("다른 결과…", m_refButton, GUILayout.Width(110.0f)) == true)
        {
            Defer(() =>
            {
                string strPath = EditorUtility.OpenFilePanel("성능 진단 결과", PerfDoctorEnv.ReportDir, "html");
                if (string.IsNullOrEmpty(strPath) == false)
                    EditorUtility.OpenWithDefaultApp(strPath);
            });
        }

        if (GUILayout.Button("결과 폴더", m_refButton, GUILayout.Width(100.0f)) == true)
            EditorUtility.RevealInFinder(m_strReportPath.Length > 0 ? m_strReportPath : PerfDoctorEnv.ReportDir);

        EditorGUILayout.EndHorizontal();
        GUILayout.Space(6.0f);
        bool bHtml = EditorGUILayout.ToggleLeft("테스트가 끝나면 HTML 을 바로 연다", m_bOpenHtml, m_refBody);
        if (bHtml != m_bOpenHtml)
        {
            m_bOpenHtml = bHtml;
            EditorPrefs.SetBool(PREF_HTML, m_bOpenHtml);
        }

        EditorGUILayout.EndVertical();
    }

    private static string Elapsed(PerfAgentStatus _refStatus)
    {
        if (System.DateTime.TryParse(_refStatus.Since, out System.DateTime dtSince) == false)
            return "";

        System.TimeSpan tsElapsed = System.DateTime.Now.TimeOfDay - dtSince.TimeOfDay;
        if (tsElapsed.TotalSeconds < 0.0)
            return "";

        return $" · {(int)tsElapsed.TotalMinutes}분 {tsElapsed.Seconds}초째";
    }

    private static string ModeWord(string _strMode)
    {
        switch (_strMode)
        {
            case "play":
                return "Claude 플레이";
            case "human":
                return "직접 플레이";
            case "analyze":
                return "심화 분석";
            case "fix":
                return "해결 PR";
            case "watch":
                return "PR 댓글";
            case "nightly":
                return "매일 밤";
            case "schedule":
                return "등록";
            default:
                return _strMode;
        }
    }

    // ───────────── 3. 고치기 ─────────────

    private void DrawFix()
    {
        EditorGUILayout.BeginVertical(m_refCard);
        GUILayout.Label("고치기", m_refSection);
        GUILayout.Space(6.0f);
        bool bIdle = AgentBusy() == false && m_strClaude.Length > 0 && m_bReportOk == true;
        if (m_bReportHasClaude == true)
        {
            GUILayout.Label("HTML 의 Claude 보고에서 고칠 번호를 적는다. 비우면 '자동 해결 가능' 전부.", m_refHint);
            GUILayout.Space(6.0f);
            EditorGUILayout.BeginHorizontal();
            GUILayout.Label("고칠 번호", m_refBody, GUILayout.Width(70.0f));
            m_strFixItems = EditorGUILayout.TextField(m_strFixItems, m_refField, GUILayout.Height(28.0f));
            using (new EditorGUI.DisabledScope(bIdle == false || m_strGh.Length == 0))
            {
                if (GUILayout.Button("해결 → PR", m_refButton, GUILayout.Width(120.0f)) == true)
                {
                    string strArgs = $"-Report \"{Path.GetFullPath(m_strReportPath)}\" -Items \"{m_strFixItems.Replace("\"", "")}\"";
                    Defer(() =>
                    {
                        if (ConfirmFix() == true)
                            m_strAgentError = StudioPerfAgentBridge.StartAgent("fix", strArgs);
                    });
                }
            }

            EditorGUILayout.EndHorizontal();
        }
        else
        {
            GUILayout.Label("이 결과에는 Claude 보고가 없다 (직접 플레이 · 에디터 결과). 심화 분석을 하면 HTML 에 보고가 들어가고, 그 번호로 고칠 수 있다.", m_refHint);
            GUILayout.Space(6.0f);
            using (new EditorGUI.DisabledScope(bIdle == false))
            {
                if (GUILayout.Button("심화 분석", m_refButton, GUILayout.Width(140.0f)) == true)
                    m_strAgentError = StudioPerfAgentBridge.StartAgent("analyze", $"-Report \"{Path.GetFullPath(m_strReportPath)}\"");
            }
        }

        EditorGUILayout.EndVertical();
    }

    private static bool ConfirmFix()
    {
        return EditorUtility.DisplayDialog("성능 진단 — 해결 → PR",
            "작업 사본에서 새 브랜치(perf/…)를 origin/feat/wang/tool 에서 따고, Claude 가 고친 뒤\n고치기 전 · 후를 마지막 시나리오로 한 번씩 재서 PR 을 feat/wang/tool 로 올린다.\n\n이 에디터와 지금 작업 트리는 건드리지 않는다. 머지는 직접 한다.\n(tool 브랜치에 진단 도구가 push 돼 있어야 한다)",
            "시작", "취소");
    }

    // ───────────── 4. 에디터에서 바로 (접힘) ─────────────

    private void DrawEditorRun()
    {
        EditorGUILayout.BeginVertical(m_refCard);
        m_bEditorOpen = EditorGUILayout.Foldout(m_bEditorOpen, "에디터에서 바로 재기 — Play 모드 · 이 에디터를 쓴다", true, m_refFold);
        if (m_bEditorOpen == true)
        {
            GUILayout.Space(6.0f);
            GUILayout.Label($"Play 모드로 들어가 {m_iMinutes}분 동안 기록한다 — 그동안 직접 플레이한다. 에디터라 숫자가 빌드보다 나쁘게 나온다. 기록 중 게임 창에서 Enter → '보스전' 처럼 지금 하는 일 → Enter 로 구간을 나눈다.", m_refHint);
            GUILayout.Space(6.0f);
            using (new EditorGUI.DisabledScope(PerfDoctorEnv.IsBusy() == true || StudioPerfLive.State != StudioPerfLive.eState.Idle))
            {
                if (GUILayout.Button($"에디터에서 {m_iMinutes}분 재기", m_refButton) == true)
                    StudioPerfLive.Start(m_iMinutes * 60);
            }
        }

        if (StudioPerfLive.State == StudioPerfLive.eState.Recording)
        {
            GUILayout.Space(6.0f);
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.HelpBox($"기록 중 — 남은 {StudioPerfLive.Remaining:F0}초. 게임을 플레이한다.", MessageType.Warning);
            if (GUILayout.Button("멈춤", m_refButton, GUILayout.Width(80.0f)) == true)
                StudioPerfLive.Cancel();

            EditorGUILayout.EndHorizontal();
            DrawMarkField();
        }
        else if (StudioPerfLive.State == StudioPerfLive.eState.Waiting)
        {
            EditorGUILayout.HelpBox("Play 모드로 들어가는 중…", MessageType.Info);
        }
        else if (PerfDoctorEnv.IsBusy() == true)
        {
            EditorGUILayout.HelpBox("분석 중…", MessageType.Info);
        }

        EditorGUILayout.EndVertical();
    }

    // 에디터 기록 중: 여기 적고 Enter(또는 [표시]) — 다음 게임 프레임에 구간 마커가 찍힌다
    private void DrawMarkField()
    {
        Event refEvent = Event.current;
        bool bEnter = refEvent.type == EventType.KeyDown && (refEvent.keyCode == KeyCode.Return || refEvent.keyCode == KeyCode.KeypadEnter) && GUI.GetNameOfFocusedControl() == MARK_CONTROL;
        EditorGUILayout.BeginHorizontal();
        GUILayout.Label("구간", m_refBody, GUILayout.Width(40.0f));
        GUI.SetNextControlName(MARK_CONTROL);
        m_strMark = EditorGUILayout.TextField(m_strMark, m_refField, GUILayout.Height(28.0f));
        bool bClick = GUILayout.Button("표시", m_refButton, GUILayout.Width(70.0f));
        EditorGUILayout.EndHorizontal();
        if (bEnter == true || bClick == true)
        {
            StudioPerfMarks.Mark(m_strMark);
            m_strMark = "";
            if (bEnter == true)
                refEvent.Use();

            GUI.FocusControl(MARK_CONTROL);
        }

        string strNow = StudioPerfMarks.Current.Length > 0 ? StudioPerfMarks.Current : "(아직 없음)";
        GUILayout.Label($"지금 구간: {strNow}", m_refHint);
    }

    // ───────────── 5. 반입 설정 자동 개선 (접힘) ─────────────

    private void DrawImportFix()
    {
        EditorGUILayout.BeginVertical(m_refCard);
        m_bImportOpen = EditorGUILayout.Foldout(m_bImportOpen, "반입 설정 자동 개선 — 텍스처 · 소리 설정만 바꾼다 (되돌리기 가능)", true, m_refFold);
        if (m_bImportOpen == true)
            DrawImportFixBody();

        EditorGUILayout.EndVertical();
    }

    private void DrawImportFixBody()
    {
        GUILayout.Space(6.0f);
        if (m_bReportOk == false)
        {
            GUILayout.Label("결과가 있어야 고칠 에셋을 고른다 — 테스트를 먼저 돌린다.", m_refHint);
            return;
        }

        if (m_strFixReportPath != m_strReportPath)
        {
            m_strFixReportPath = m_strReportPath;
            m_refFixReport = null;
            m_bFixScanned = false;
            m_listFix.Clear();
        }

        if (m_bFixScanned == false && m_bFixScanning == false)
        {
            m_bFixScanning = true;
            EditorApplication.delayCall += ScanFixes;
        }

        if (m_bFixScanning == true)
        {
            GUILayout.Label("고칠 반입 설정을 찾는 중…", m_refHint);
            return;
        }

        if (m_listFix.Count == 0)
        {
            GUILayout.Label("이 결과에서 자동으로 고칠 반입 설정이 없다 (이미 고쳤거나 해당 없음).", m_refBody);
        }
        else
        {
            float fSelMB = 0.0f;
            int iSel = 0;
            for (int i = 0; i < m_listFix.Count; ++i)
            {
                if (m_listFix[i].Selected == true)
                {
                    fSelMB += m_listFix[i].SaveMB;
                    ++iSel;
                }
            }

            for (int i = 0; i < m_listFix.Count && i < FIX_ROWS; ++i)
            {
                PerfFixItem refItem = m_listFix[i];
                EditorGUILayout.BeginHorizontal();
                refItem.Selected = EditorGUILayout.Toggle(refItem.Selected, GUILayout.Width(18.0f));
                if (GUILayout.Button(new GUIContent(refItem.Name, refItem.Path), EditorStyles.linkLabel, GUILayout.Width(190.0f)) == true)
                    PingAsset(refItem.Path);

                GUILayout.Label(refItem.What, m_refBody, GUILayout.Width(230.0f));
                GUILayout.Label($"−{refItem.SaveMB:F1}MB", m_refBody, GUILayout.Width(70.0f));
                GUILayout.Label(refItem.Risk, m_refHint);
                EditorGUILayout.EndHorizontal();
            }

            if (m_listFix.Count > FIX_ROWS)
                GUILayout.Label($"… 외 {m_listFix.Count - FIX_ROWS}개 (큰 순서로 {FIX_ROWS}개만 보인다)", m_refHint);

            GUILayout.Space(6.0f);
            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("모두 선택", m_refButton, GUILayout.Width(90.0f)) == true)
                SetAllFix(true);

            if (GUILayout.Button("선택 해제", m_refButton, GUILayout.Width(90.0f)) == true)
                SetAllFix(false);

            using (new EditorGUI.DisabledScope(iSel == 0))
            {
                if (GUILayout.Button($"선택한 {iSel}개 적용 (약 {fSelMB:F0}MB 줄어듦)", m_refButton) == true)
                    Defer(() => ApplyFixes(iSel, fSelMB));
            }

            EditorGUILayout.EndHorizontal();
        }

        string strBackup = StudioPerfAutoFix.LatestBackup();
        GUILayout.Space(6.0f);
        using (new EditorGUI.DisabledScope(string.IsNullOrEmpty(strBackup) == true))
        {
            if (GUILayout.Button(string.IsNullOrEmpty(strBackup) == true ? "마지막 적용 되돌리기 (적용한 기록 없음)" : $"마지막 적용 되돌리기 ({Path.GetFileName(strBackup)})", m_refButton) == true)
            {
                Defer(() =>
                {
                    if (EditorUtility.DisplayDialog("성능 진단 — 되돌리기", "마지막 자동 개선 전의 반입 설정으로 되돌리고 다시 임포트한다.", "되돌리기", "취소") == false)
                        return;

                    StudioPerfAutoFix.Revert(strBackup);
                    m_bFixScanned = false;
                });
            }
        }
    }

    private void ScanFixes()
    {
        try
        {
            if (m_refFixReport == null && File.Exists(m_strFixReportPath) == true)
                m_refFixReport = JsonUtility.FromJson<PerfDoctorReport>(File.ReadAllText(m_strFixReportPath));

            m_listFix = m_refFixReport != null ? StudioPerfAutoFix.Collect(m_refFixReport) : new List<PerfFixItem>();
        }
        finally
        {
            m_bFixScanning = false;
            m_bFixScanned = true;
            Repaint();
        }
    }

    private void SetAllFix(bool _bOn)
    {
        for (int i = 0; i < m_listFix.Count; ++i)
            m_listFix[i].Selected = _bOn;
    }

    private void ApplyFixes(int _iCount, float _fMB)
    {
        if (EditorUtility.DisplayDialog("성능 진단 — 자동 개선", $"반입 설정 {_iCount}건을 바꾸고 그 에셋을 다시 임포트한다 (약 {_fMB:F0}MB 줄어듦).\n큰 텍스처는 임포트에 시간이 걸린다. 적용 전 설정은 남겨 두어 되돌릴 수 있다.", "적용", "취소") == false)
            return;

        StudioPerfAutoFix.Apply(m_listFix);
        m_bFixScanned = false;
        Repaint();
    }

    private static void PingAsset(string _strPath)
    {
        Object refObj = AssetDatabase.LoadMainAssetAtPath(_strPath);
        if (refObj == null)
            return;

        Selection.activeObject = refObj;
        EditorGUIUtility.PingObject(refObj);
    }

    // ───────────── 6. 자동으로 돌리기 (접힘) ─────────────

    private void DrawAuto()
    {
        EditorGUILayout.BeginVertical(m_refCard);
        m_bAutoOpen = EditorGUILayout.Foldout(m_bAutoOpen, "자동으로 돌리기 — PR 댓글 반영 · 매일 밤 테스트", true, m_refFold);
        if (m_bAutoOpen == true)
            DrawAutoBody();

        EditorGUILayout.EndVertical();
    }

    private void DrawAutoBody()
    {
        bool bIdle = AgentBusy() == false && m_strClaude.Length > 0;
        GUILayout.Space(6.0f);
        using (new EditorGUI.DisabledScope(bIdle == false || m_strGh.Length == 0))
        {
            if (GUILayout.Button("PR 댓글 지금 확인", m_refButton) == true)
                m_strAgentError = StudioPerfAgentBridge.StartAgent("watch", "");
        }

        bool bWatch = EditorPrefs.GetBool(StudioPerfAgentBridge.PREF_WATCH, false);
        bool bNewWatch = EditorGUILayout.ToggleLeft("Unity 가 켜져 있으면 5분마다 PR 댓글 확인 (내가 단 댓글만 반영)", bWatch, m_refBody);
        if (bNewWatch != bWatch)
            EditorPrefs.SetBool(StudioPerfAgentBridge.PREF_WATCH, bNewWatch);

        GUILayout.Space(6.0f);
        using (new EditorGUI.DisabledScope(bIdle == false))
        {
            if (GUILayout.Button("매일 밤 자동 테스트 등록 (03:10)", m_refButton) == true)
            {
                Defer(() =>
                {
                    if (EditorUtility.DisplayDialog("성능 진단 — 매일 밤", "Windows 작업 스케줄러에 'NoMorePotion PerfDoctor Nightly' 를 등록한다 (매일 03:10).\n그때 Claude 가 알아서 5분 플레이 테스트를 하고 HTML 결과를 남긴다. 코드는 바꾸지 않는다.\nPC 가 켜져 있어야 한다.", "등록", "취소") == true)
                        m_strAgentError = StudioPerfAgentBridge.StartAgent("schedule", "");
                });
            }
        }

        GUILayout.Space(6.0f);
        EditorGUILayout.BeginHorizontal();
        if (GUILayout.Button("에이전트 기록 폴더", m_refButton) == true)
            EditorUtility.RevealInFinder(StudioPerfAgentBridge.AgentDir);

        string strWorker = WorkerDir();
        using (new EditorGUI.DisabledScope(Directory.Exists(strWorker) == false))
        {
            if (GUILayout.Button("작업 사본 폴더", m_refButton) == true)
                EditorUtility.RevealInFinder(strWorker);
        }

        EditorGUILayout.EndHorizontal();
        GUILayout.Label($"작업 사본: {strWorker} — 하위 세션이 쓰는 프로젝트 복사본(Library 포함). 지워도 다음 테스트에서 다시 만든다.", m_refHint);
    }

    // perf-agent.ps1 의 $WorkerRoot 와 같은 자리
    private static string WorkerDir()
    {
        string strProject = PerfDoctorEnv.ProjectDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return Path.Combine(Path.GetDirectoryName(strProject) ?? "", Path.GetFileName(strProject) + "_PerfWorker");
    }

    // ───────────── 설치 확인 ─────────────

    private void DrawSetupWarnings()
    {
        if (m_strClaude.Length == 0)
            DrawSetup("Claude Code 가 이 PC 에 없다. PowerShell 에 붙여 넣고 실행한 뒤, 새 PowerShell 창에서 claude 를 실행해 /login 한다.", "irm https://claude.ai/install.ps1 | iex");

        if (m_strGh.Length == 0)
            DrawSetup("GitHub CLI 가 없다 (해결 PR · 댓글 반영에 필요). 설치 뒤 새 창에서 gh auth login 으로 로그인한다.", "winget install --id GitHub.cli");
    }

    private void DrawSetup(string _strText, string _strCommand)
    {
        EditorGUILayout.BeginHorizontal();
        EditorGUILayout.HelpBox($"{_strText}\n{_strCommand}", MessageType.Warning);
        if (GUILayout.Button("명령 복사", m_refButton, GUILayout.Width(90.0f)) == true)
            EditorGUIUtility.systemCopyBuffer = _strCommand;

        EditorGUILayout.EndHorizontal();
        GUILayout.Space(6.0f);
    }

    // ───────────── 모양 ─────────────

    private void EnsureStyles()
    {
        if (m_refTitle != null)
            return;

        Color tHint = EditorGUIUtility.isProSkin == true ? new Color(0.68f, 0.68f, 0.68f) : new Color(0.35f, 0.35f, 0.35f);
        m_refTitle = new GUIStyle(EditorStyles.boldLabel) { fontSize = 20, margin = new RectOffset(12, 12, 4, 2) };
        m_refSection = new GUIStyle(EditorStyles.boldLabel) { fontSize = 15 };
        m_refBody = new GUIStyle(EditorStyles.label) { fontSize = 13, wordWrap = true };
        m_refHint = new GUIStyle(EditorStyles.label) { fontSize = 12, wordWrap = true, margin = new RectOffset(12, 12, 2, 2) };
        m_refHint.normal.textColor = tHint;
        m_refCard = new GUIStyle(EditorStyles.helpBox) { padding = new RectOffset(16, 16, 12, 14), margin = new RectOffset(10, 10, 6, 10) };
        m_refBig = new GUIStyle(GUI.skin.button) { fontSize = 15, fontStyle = FontStyle.Bold, fixedHeight = 42.0f };
        m_refButton = new GUIStyle(GUI.skin.button) { fontSize = 13, fixedHeight = 30.0f };
        m_refText = new GUIStyle(EditorStyles.textArea) { fontSize = 13, wordWrap = true, padding = new RectOffset(8, 8, 6, 6) };
        m_refField = new GUIStyle(EditorStyles.textField) { fontSize = 13, padding = new RectOffset(6, 6, 4, 4) };
        m_refFold = new GUIStyle(EditorStyles.foldoutHeader) { fontSize = 14, fontStyle = FontStyle.Bold, fixedHeight = 26.0f };
    }
}

/*///////////////////////////////////////////
            PerfDoctorReportHead
기능 : 보고서 JSON 에서 진단 창이 쓰는 머리만 (요약 · HTML 경로) — 큰 배열은 받지 않는다
 *///////////////////////////////////////////

[System.Serializable]
public sealed class PerfDoctorReportHead
{
    public string Summary = "";
    public string HtmlPath = "";
    public bool Pass;
}
