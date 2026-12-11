using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

/*///////////////////////////////////////////
            StudioPerfDoctorWindow
기능 : 성능 진단 창 (메뉴는 PerfDoctorEnv) — 버튼 하나로 진단을 돌리고 결과를 바로 그린다
       위: 방식(빌드로 정확하게 · 에디터에서 바로) · 측정 초 · [진단 시작] · 기록 중이면 '구간' 칸 (StudioPerfMarks)
       구간 표시가 있으면 구간별 표와 프레임 그래프의 세로선으로 보인다
       빌드 진단의 플레이: 직접 · 시나리오(StudioPerfBot 이 JSON 대로 플레이)
       'Claude 에게 맡기기': 말로 시킨 플레이(Claude 가 시나리오를 쓰고 봇이 플레이) · 심화 분석 → 해결 PR → PR 댓글 반영 (StudioPerfAgentBridge → Tools/PerfDoctor/perf-agent.ps1 → Claude Code)
       '자동 개선': 결과에 나온 에셋의 반입 설정(크기 · 압축 · Read/Write · 밉맵 · 소리 Load Type)을 골라 적용 · 되돌리기 (StudioPerfAutoFix)
       아래: 숫자 타일 · 프레임 시간(범주별 쌓은 막대) · GC 할당 · 메모리 그래프 · 진단(무엇이 문제 · 왜 · 어떻게) · 스크립트 줄/에셋 바로 열기
       같은 내용의 HTML 보고서(perf-doctor-*.html)를 브라우저로도 연다
 *///////////////////////////////////////////

public sealed class StudioPerfDoctorWindow : EditorWindow
{
    private const string PREF_MODE = "StudioPerfDoctor.Mode";
    private const string PREF_SECONDS = "StudioPerfDoctor.Seconds";
    private const string PREF_CALLSTACKS = "StudioPerfDoctor.Callstacks";
    private const string PREF_HTML = "StudioPerfDoctor.OpenHtml";
    private const string PREF_PLAY = "StudioPerfDoctor.Play";
    private static readonly string[] m_arrPlay = { "직접 플레이", "시나리오 (봇이 플레이)" };
    private const float CHART_HEIGHT = 150.0f;
    private const float MINI_HEIGHT = 80.0f;
    private const float TILE_HEIGHT = 54.0f;
    private const float TILE_MIN_WIDTH = 120.0f;
    private const int TOP_ROWS = 6;
    private const string MARK_CONTROL = "StudioPerfDoctor.Mark";

    private static readonly int ZTestId = Shader.PropertyToID("_ZTest");
    private static readonly int CullId = Shader.PropertyToID("_Cull");
    private static readonly int ZWriteId = Shader.PropertyToID("_ZWrite");
    private static Material m_refGlMaterial = null;

    private static readonly string[] m_arrMode = { PerfDoctorEnv.BUILD_MODE_LABEL, "에디터에서 바로 (직접 플레이)" };

    // dataviz 기본 팔레트 (밝은 · 어두운 스킨) — 범주 순서 = StudioPerfAnalyzer.CATEGORIES
    private static readonly string[] m_arrSeriesLight = { "#257de0", "#f47230", "#00b894", "#f2a600", "#ee7fac", "#008a17", "#6a4ce2", "#ec4647", "#c2c2c2" };
    private static readonly string[] m_arrSeriesDark = { "#338ced", "#e76624", "#00a888", "#d28e05", "#e24d8b", "#0aac23", "#9887ef", "#eb6263", "#5a5a5a" };

    [SerializeField] private string m_strReportPath = "";
    private PerfDoctorReport m_refReport = null;
    private string m_strFail = "";
    private Vector2 m_vScroll = Vector2.zero;
    private int m_iMode = 0;
    private int m_iSeconds = StudioPerfDoctor.DEFAULT_SECONDS;
    private bool m_bCallstacks = true;
    private bool m_bOpenHtml = true;
    private readonly HashSet<int> m_hashOpen = new HashSet<int>();
    private Color[] m_arrSeries = null;
    private GUIStyle m_refWrap = null;
    private GUIStyle m_refTileValue = null;
    private GUIStyle m_refCode = null;
    private float m_fFrameMax = 1.0f;
    private string m_strMark = "";
    private List<PerfFixItem> m_listFix = new List<PerfFixItem>();
    private bool m_bFixScanned = false;
    private bool m_bFixScanning = false;
    private bool m_bFixOpen = true;
    private const int FIX_ROWS = 40;
    private int m_iPlay = 0;
    private string m_strFixItems = "";
    private Vector2 m_vAnalysis = Vector2.zero;
    private string m_strAnalysisPath = "";
    private string m_strAnalysisText = "";
    private double m_dNextToolCheck = 0.0;
    private string m_strClaude = "";
    private string m_strGh = "";
    private string m_strAgentError = "";

    public static void Open()
    {
        StudioPerfDoctorWindow refWindow = GetWindow<StudioPerfDoctorWindow>("성능 진단");
        refWindow.minSize = new Vector2(560.0f, 420.0f);
        refWindow.Show();
    }

    public static void ShowReport(string _strPath)
    {
        StudioPerfDoctorWindow refWindow = GetWindow<StudioPerfDoctorWindow>("성능 진단");
        refWindow.Load(_strPath);
        refWindow.Focus();
        if (EditorPrefs.GetBool(PREF_HTML, true) == true)
            refWindow.OpenHtml();
    }

    private void OnEnable()
    {
        wantsMouseMove = true;
        m_iMode = EditorPrefs.GetInt(PREF_MODE, 0);
        m_iSeconds = EditorPrefs.GetInt(PREF_SECONDS, StudioPerfDoctor.DEFAULT_SECONDS);
        m_bCallstacks = EditorPrefs.GetBool(PREF_CALLSTACKS, true);
        m_bOpenHtml = EditorPrefs.GetBool(PREF_HTML, true);
        m_iPlay = EditorPrefs.GetInt(PREF_PLAY, 0);
        if (string.IsNullOrEmpty(m_strReportPath) == true || File.Exists(m_strReportPath) == false)
            m_strReportPath = StudioPerfDoctor.LatestReport();

        Load(m_strReportPath);
        // 창이 열릴 때의 상태는 이미 본 것으로 친다 — 이후 바뀐 것만 따라간다
        PerfAgentStatus refStatus = StudioPerfAgentBridge.ReadStatus();
        if (refStatus != null && SessionState.GetString(SESSION_SEEN_PLAY, "").Length == 0)
            SessionState.SetString(SESSION_SEEN_PLAY, refStatus.State + "|" + refStatus.Updated + "|" + refStatus.Output);
    }

    private double m_dNextAgentRepaint = 0.0;

    private void Update()
    {
        if (StudioPerfLive.State != StudioPerfLive.eState.Idle || IsJobBusy() == true)
        {
            Repaint();
            return;
        }

        // 에이전트 상태 파일 · 분석 결과가 바뀌는 것을 1초마다 본다
        if (EditorApplication.timeSinceStartup >= m_dNextAgentRepaint)
        {
            m_dNextAgentRepaint = EditorApplication.timeSinceStartup + 1.0;
            FollowPlay();
            Repaint();
        }
    }

    private const string SESSION_SEEN_PLAY = "StudioPerfDoctor.SeenPlay";

    // 'Claude 가 플레이' 가 돌면 봇 진단 결과가 나오는 즉시 창에 띄우고, Claude 보고까지 끝나면 HTML 을 한 번 연다
    private void FollowPlay()
    {
        PerfAgentStatus refStatus = StudioPerfAgentBridge.ReadStatus();
        if (refStatus == null || refStatus.Mode != "play")
            return;

        string strLatest = StudioPerfDoctor.LatestReport();
        if (string.IsNullOrEmpty(strLatest) == false && strLatest != m_strReportPath
            && (File.Exists(m_strReportPath) == false || File.GetLastWriteTimeUtc(strLatest) > File.GetLastWriteTimeUtc(m_strReportPath)))
            Load(strLatest);

        string strKey = refStatus.State + "|" + refStatus.Updated + "|" + refStatus.Output;
        string strSeen = SessionState.GetString(SESSION_SEEN_PLAY, "");
        if (strSeen.Length == 0)
        {
            SessionState.SetString(SESSION_SEEN_PLAY, strKey);
            return;
        }

        if (strKey == strSeen)
            return;

        SessionState.SetString(SESSION_SEEN_PLAY, strKey);
        if (refStatus.State == "done" && m_bOpenHtml == true)
            OpenHtml();
    }

    private void Load(string _strPath)
    {
        m_strReportPath = _strPath ?? "";
        m_refReport = null;
        m_strFail = "";
        m_hashOpen.Clear();
        if (string.IsNullOrEmpty(m_strReportPath) == true || File.Exists(m_strReportPath) == false)
            return;

        // 실패한 진단도 같은 모양의 보고서를 남긴다 — 그래프 없이 이유만 보인다
        PerfDoctorReport refReport = JsonUtility.FromJson<PerfDoctorReport>(File.ReadAllText(m_strReportPath));
        if (refReport == null || refReport.Series == null || refReport.Series.FrameMs == null || refReport.Series.FrameMs.Length == 0)
        {
            if (refReport != null && string.IsNullOrEmpty(refReport.Summary) == false)
                m_strFail = $"{Path.GetFileName(m_strReportPath)} — {refReport.Summary}";

            Repaint();
            return;
        }

        m_refReport = refReport;
        m_bFixScanned = false;
        m_listFix.Clear();
        m_hashOpen.Add(0);
        m_fFrameMax = Mathf.Max(refReport.TargetMs * 2.0f, refReport.Stats.FrameP99Ms * 1.15f);
        Repaint();
    }

    private void OnGUI()
    {
        EnsureStyles();
        m_vScroll = EditorGUILayout.BeginScrollView(m_vScroll);
        DrawControls();
        DrawAgent();
        if (m_refReport != null)
        {
            DrawHeader();
            DrawTiles();
            DrawBot();
            DrawSegments();
            DrawAutoFix();
            DrawFrameChart();
            DrawGcChart();
            DrawMemoryCharts();
            DrawFindings();
            DrawTopLists();
        }
        else if (m_strFail.Length > 0)
        {
            EditorGUILayout.HelpBox($"진단 실패: {m_strFail}", MessageType.Error);
        }
        else
        {
            EditorGUILayout.HelpBox("아직 진단 결과가 없다 — [진단 시작] 을 누른다.", MessageType.Info);
        }

        EditorGUILayout.EndScrollView();
    }

    // ───────────── 조작 ─────────────

    private void DrawControls()
    {
        EditorGUILayout.Space(6.0f);
        int iMode = GUILayout.Toolbar(m_iMode, m_arrMode, GUILayout.Height(24.0f));
        if (iMode != m_iMode)
        {
            m_iMode = iMode;
            EditorPrefs.SetInt(PREF_MODE, m_iMode);
        }

        EditorGUILayout.BeginHorizontal();
        int iSeconds = EditorGUILayout.IntSlider("측정 초", m_iSeconds, 8, StudioPerfDoctor.MAX_SECONDS);
        if (iSeconds != m_iSeconds)
        {
            m_iSeconds = iSeconds;
            EditorPrefs.SetInt(PREF_SECONDS, m_iSeconds);
        }

        EditorGUILayout.EndHorizontal();
        EditorGUILayout.BeginHorizontal();
        if (m_iMode == 0)
        {
            bool bCallstacks = EditorGUILayout.ToggleLeft(new GUIContent("할당한 줄까지 찾기 (콜스택)", "GC 할당마다 콜스택을 기록해 정확한 줄을 찾는다. 할당이 많은 곳은 조금 느리게 잡힌다"), m_bCallstacks, GUILayout.Width(200.0f));
            if (bCallstacks != m_bCallstacks)
            {
                m_bCallstacks = bCallstacks;
                EditorPrefs.SetBool(PREF_CALLSTACKS, m_bCallstacks);
            }
        }

        bool bHtml = EditorGUILayout.ToggleLeft("끝나면 HTML 보고서 열기", m_bOpenHtml, GUILayout.Width(180.0f));
        if (bHtml != m_bOpenHtml)
        {
            m_bOpenHtml = bHtml;
            EditorPrefs.SetBool(PREF_HTML, m_bOpenHtml);
        }

        EditorGUILayout.EndHorizontal();
        if (m_iMode == 0)
        {
            int iPlay = GUILayout.Toolbar(m_iPlay, m_arrPlay, EditorStyles.miniButton);
            if (iPlay != m_iPlay)
            {
                m_iPlay = iPlay;
                EditorPrefs.SetInt(PREF_PLAY, m_iPlay);
            }

            if (m_iPlay == 1)
            {
                string strScenario = StudioPerfDoctor.LatestScenario();
                string strScenarioText = strScenario.Length > 0
                    ? $"시나리오: {Path.GetFileName(strScenario)} — 봇이 게임을 켜고 오프라인으로 들어가 단계대로 플레이한 뒤 스스로 닫는다 (그동안 키보드 · 마우스는 쓰지 않는다)"
                    : "시나리오 없음 — 아래 'Claude 가 플레이' 에 말로 적으면 Claude 가 만든다";
                EditorGUILayout.LabelField(strScenarioText, EditorStyles.wordWrappedMiniLabel);
            }
        }

        bool bBusy = IsJobBusy() == true || StudioPerfLive.State != StudioPerfLive.eState.Idle;
        using (new EditorGUI.DisabledScope(bBusy == true))
        {
            if (GUILayout.Button("진단 시작", GUILayout.Height(34.0f)) == true)
                StartDiagnosis();
        }

        string strPlay = PerfDoctorEnv.HasBot == true ? $"게임이 봇으로 {m_iSeconds}초 플레이" : $"뜬 게임 창에서 {m_iSeconds}초 동안 직접 플레이(끝나면 저절로 닫힌다)";
        string strHelp = m_iMode == 0
            ? $"개발 빌드 → {strPlay} → 프로파일러 기록 · 메모리 조사 → 분석 (빌드 포함 약 2~5분, 그동안 에디터가 멈춘다)"
            : $"Play 모드로 들어가 {m_iSeconds}초 동안 기록한다 — 그동안 직접 플레이한다. 에디터라 숫자가 빌드보다 나쁘게 나온다";
        strHelp += "\n구간 나누기: 기록 중 게임 창에서 Enter → '포션' · '블랙홀' · '보스전' 처럼 지금 하는 일 → Enter. 보고서가 구간별로 나뉜다";
        EditorGUILayout.LabelField(strHelp, EditorStyles.wordWrappedMiniLabel);

        if (StudioPerfLive.State == StudioPerfLive.eState.Recording)
        {
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.HelpBox($"기록 중 — 남은 {StudioPerfLive.Remaining:F0}초. 게임을 플레이한다.", MessageType.Warning);
            if (GUILayout.Button("멈춤", GUILayout.Width(60.0f), GUILayout.Height(38.0f)) == true)
                StudioPerfLive.Cancel();

            EditorGUILayout.EndHorizontal();
            DrawMarkField();
        }
        else if (StudioPerfLive.State == StudioPerfLive.eState.Waiting)
        {
            EditorGUILayout.HelpBox("Play 모드로 들어가는 중…", MessageType.Info);
        }
        else if (IsJobBusy() == true)
        {
            EditorGUILayout.HelpBox("진단 중 — 빌드 · 측정 · 분석", MessageType.Info);
        }

        EditorGUILayout.Space(4.0f);
    }

    // 에디터 기록 중: 여기 적고 Enter(또는 [표시]) — 다음 게임 프레임에 구간 마커가 찍힌다
    private void DrawMarkField()
    {
        Event refEvent = Event.current;
        bool bEnter = refEvent.type == EventType.KeyDown && (refEvent.keyCode == KeyCode.Return || refEvent.keyCode == KeyCode.KeypadEnter) && GUI.GetNameOfFocusedControl() == MARK_CONTROL;
        EditorGUILayout.BeginHorizontal();
        GUI.SetNextControlName(MARK_CONTROL);
        m_strMark = EditorGUILayout.TextField("구간", m_strMark);
        bool bClick = GUILayout.Button("표시", GUILayout.Width(60.0f));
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
        EditorGUILayout.LabelField($"지금 구간: {strNow} — 게임 창에서 Enter 로도 적을 수 있다", EditorStyles.miniLabel);
    }

    private void StartDiagnosis()
    {
        if (m_iMode == 1)
        {
            StudioPerfLive.Start(m_iSeconds);
            return;
        }

        int iSeconds = m_iSeconds;
        bool bCallstacks = m_bCallstacks;
        StudioPerfDoctor.ePlay ePlay = (StudioPerfDoctor.ePlay)Mathf.Clamp(m_iPlay, 0, 1);
        if (PerfDoctorEnv.Queue(() => StudioPerfDoctor.RunBuild(iSeconds, bCallstacks, ePlay, "")) == false)
            EditorUtility.DisplayDialog("성능 진단", "다른 작업(빌드 · 감사 · 진단)이 돌고 있다 — 끝난 뒤 다시 누른다.", "확인");
    }

    private static bool IsJobBusy()
    {
        return PerfDoctorEnv.IsBusy();
    }

    // ───────────── 머리 · 타일 ─────────────

    private void DrawHeader()
    {
        PerfDoctorReport refR = m_refReport;
        DrawRule();
        string strMode = refR.Mode == "build" ? "빌드" : "에디터";
        EditorGUILayout.LabelField($"{refR.Project} · {refR.Created} · {strMode} · {refR.Source}", EditorStyles.boldLabel);
        EditorGUILayout.LabelField($"분석 {refR.Frames - refR.WarmupFrames} 프레임 / {refR.Seconds:F1}초 (앞 {refR.WarmupFrames} 프레임은 준비 구간) · 목표 {StudioPerfRules.Ms(refR.TargetMs)} ({1000.0f / refR.TargetMs:F0}fps)", EditorStyles.miniLabel);
        if (string.IsNullOrEmpty(refR.Notes) == false)
            EditorGUILayout.LabelField(refR.Notes, EditorStyles.wordWrappedMiniLabel);

        EditorGUILayout.BeginHorizontal();
        if (GUILayout.Button("HTML 보고서 열기", EditorStyles.miniButtonLeft) == true)
            OpenHtml();

        if (GUILayout.Button("결과 폴더", EditorStyles.miniButtonMid) == true)
            EditorUtility.RevealInFinder(m_strReportPath);

        if (GUILayout.Button("Profiler 창", EditorStyles.miniButtonMid) == true)
            EditorApplication.ExecuteMenuItem("Window/Analysis/Profiler");

        if (GUILayout.Button("다른 결과 열기…", EditorStyles.miniButtonRight) == true)
        {
            string strPath = EditorUtility.OpenFilePanel("성능 진단 결과", PerfDoctorEnv.ReportDir, "json");
            if (string.IsNullOrEmpty(strPath) == false)
                Load(strPath);
        }

        EditorGUILayout.EndHorizontal();
    }

    private void OpenHtml()
    {
        if (m_refReport == null)
            return;

        string strHtml = Path.ChangeExtension(m_strReportPath, ".html");
        if (File.Exists(strHtml) == true)
            EditorUtility.OpenWithDefaultApp(strHtml);
    }

    private void DrawTiles()
    {
        PerfDoctorSummary refS = m_refReport.Stats;
        float fTarget = m_refReport.TargetMs;
        float fHeapGrow = refS.HeapEndMB - refS.HeapStartMB;
        float fFps = refS.FrameP50Ms > 0.0f ? 1000.0f / refS.FrameP50Ms : 0.0f;

        List<(string strLabel, string strValue, int iLevel)> listTile = new List<(string, string, int)>
        {
            ("보통 프레임", $"{StudioPerfRules.Ms(refS.FrameP50Ms)} · {fFps:F0}fps", Level(refS.FrameP50Ms, fTarget * 1.02f, fTarget * 1.5f)),
            ("느린 5% (p95)", StudioPerfRules.Ms(refS.FrameP95Ms), Level(refS.FrameP95Ms, fTarget * 1.05f, fTarget * 1.5f)),
            ("끊김", $"{refS.Hitches}번 · 최대 {StudioPerfRules.Ms(refS.FrameMaxMs)}", Level(refS.Hitches, 0.5f, 6.0f)),
            ("GC 할당/프레임", StudioPerfRules.Bytes(refS.GcAvgBytes), GcLevel(refS)),
            ("GC 수거", $"{refS.GcCollects}번 · {StudioPerfRules.Ms(refS.GcCollectMs)}", Level(refS.GcCollects, 0.5f, 3.0f)),
            ("관리 힙", $"{refS.HeapEndMB:F1}MB ({fHeapGrow:+0.0;-0.0}MB)", Level(fHeapGrow, 2.0f, 10.0f)),
            ("전체 메모리", $"{refS.TotalEndMB:F0}MB", Level(refS.TotalEndMB - refS.TotalStartMB, 20.0f, 50.0f)),
            ("드로우콜", $"{refS.DrawCallsAvg:F0} · SetPass {refS.SetPassAvg:F0}", Level(Mathf.Max(refS.DrawCallsAvg, refS.BatchesAvg), 1000.0f, 2000.0f)),
        };

        float fWidth = position.width - 24.0f;
        int iPerRow = Mathf.Max(1, Mathf.FloorToInt(fWidth / TILE_MIN_WIDTH));
        iPerRow = Mathf.Min(iPerRow, 4);
        float fTileWidth = (fWidth - (iPerRow - 1) * 6.0f) / iPerRow;
        for (int i = 0; i < listTile.Count; i += iPerRow)
        {
            Rect tRow = GUILayoutUtility.GetRect(fWidth, TILE_HEIGHT + 6.0f);
            for (int j = 0; j < iPerRow && i + j < listTile.Count; ++j)
            {
                Rect tTile = new Rect(tRow.x + j * (fTileWidth + 6.0f), tRow.y, fTileWidth, TILE_HEIGHT);
                DrawTile(tTile, listTile[i + j].strLabel, listTile[i + j].strValue, listTile[i + j].iLevel);
            }
        }
    }

    // 0 좋음 · 1 주의 · 2 문제
    private static int Level(float _fValue, float _fWarn, float _fBad)
    {
        if (_fValue >= _fBad)
            return 2;

        return _fValue > _fWarn ? 1 : 0;
    }

    // 매 프레임 도는 할당(프레임의 20% 이상)만 평균으로 판정 — 드문 한 번짜리는 크기(1MB)로만 (진단 규칙과 같은 기준)
    private static int GcLevel(PerfDoctorSummary _refS)
    {
        if (_refS.GcFramesPct >= 20.0f)
            return Level(_refS.GcAvgBytes, 0.5f, 4096.0f);

        return _refS.GcMaxBytes >= 1024.0f * 1024.0f ? 1 : 0;
    }

    private void DrawTile(Rect _tRect, string _strLabel, string _strValue, int _iLevel)
    {
        EditorGUI.DrawRect(_tRect, SurfaceColor());
        EditorGUI.DrawRect(new Rect(_tRect.x, _tRect.y, 3.0f, _tRect.height), LevelColor(_iLevel));
        GUI.Label(new Rect(_tRect.x + 10.0f, _tRect.y + 4.0f, _tRect.width - 14.0f, 16.0f), $"{LevelIcon(_iLevel)} {_strLabel}", EditorStyles.miniLabel);
        GUI.Label(new Rect(_tRect.x + 10.0f, _tRect.y + 22.0f, _tRect.width - 14.0f, 26.0f), _strValue, m_refTileValue);
    }

    // ───────────── 그래프 ─────────────

    // ───────────── Claude 에게 맡기기 ─────────────

    private void DrawAgent()
    {
        EditorGUILayout.Space(8.0f);
        EditorGUILayout.LabelField("Claude 에게 맡기기 — 심화 분석 → 해결 PR(feat/wang/tool) → PR 댓글 반영 · 재진단", EditorStyles.boldLabel);
        if (EditorApplication.timeSinceStartup >= m_dNextToolCheck)
        {
            m_dNextToolCheck = EditorApplication.timeSinceStartup + 5.0;
            m_strClaude = StudioPerfAgentBridge.FindClaude();
            m_strGh = StudioPerfAgentBridge.FindGh();
        }

        if (m_strClaude.Length == 0)
            DrawSetup("Claude Code 가 이 PC 에 없다. PowerShell 에 붙여 넣고 실행한 뒤, 새 PowerShell 창에서 claude 를 한 번 실행해 로그인한다.", "irm https://claude.ai/install.ps1 | iex");

        if (m_strGh.Length == 0)
            DrawSetup("GitHub CLI 가 없다 (해결 PR · 댓글 반영에 필요). 설치 뒤 새 창에서 gh auth login 으로 로그인한다.", "winget install --id GitHub.cli");

        PerfAgentStatus refStatus = StudioPerfAgentBridge.ReadStatus();
        bool bRunning = StudioPerfAgentBridge.AgentRunning();
        if (bRunning == true && refStatus != null)
        {
            string strElapsed = "";
            if (System.DateTime.TryParse(refStatus.Since, out System.DateTime dtSince) == true)
            {
                System.TimeSpan tsElapsed = System.DateTime.Now.TimeOfDay - dtSince.TimeOfDay;
                if (tsElapsed.TotalSeconds >= 0.0)
                    strElapsed = $" · {(int)tsElapsed.TotalMinutes}분 {tsElapsed.Seconds}초째";
            }

            string strDetail = string.IsNullOrEmpty(refStatus.Detail) == true ? "" : $"\n지금: {refStatus.Detail} ({refStatus.Updated})";
            EditorGUILayout.HelpBox($"[{refStatus.Mode}] 진행 중{strElapsed} — {refStatus.Message}{strDetail}", MessageType.Info);
        }
        else if (refStatus != null && string.IsNullOrEmpty(refStatus.State) == false)
        {
            MessageType eType = refStatus.State == "failed" ? MessageType.Error : MessageType.None;
            EditorGUILayout.HelpBox($"마지막 [{refStatus.Mode}] {(refStatus.State == "failed" ? "실패" : "끝")} — {refStatus.Message} ({refStatus.Updated})", eType);
        }

        if (refStatus != null && string.IsNullOrEmpty(refStatus.PrUrl) == false && GUILayout.Button($"PR 열기: {refStatus.PrUrl}", EditorStyles.linkLabel) == true)
            Application.OpenURL(refStatus.PrUrl);

        if (m_strAgentError.Length > 0)
            EditorGUILayout.HelpBox(m_strAgentError, MessageType.Warning);

        bool bCanRun = m_strClaude.Length > 0 && bRunning == false;

        // 말로 시키는 플레이 — Claude 가 시나리오(JSON)를 쓰고, 봇이 빌드에서 플레이하며 재고, Claude 가 보고한다
        EditorGUILayout.LabelField(new GUIContent("Claude 가 플레이", "예: 포션 여러 개 던져 보고, 숲 보스랑 1분 싸우고, 일부러 죽었다가 부활해 봐"), EditorStyles.miniBoldLabel);
        m_strInstruction = EditorGUILayout.TextArea(m_strInstruction, GUILayout.MinHeight(40.0f));
        EditorGUILayout.BeginHorizontal();
        using (new EditorGUI.DisabledScope(bCanRun == false || string.IsNullOrWhiteSpace(m_strInstruction) == true))
        {
            if (GUILayout.Button("Claude 가 플레이 → 보고", GUILayout.Height(26.0f), GUILayout.Width(170.0f)) == true)
                m_strAgentError = StartPlay(m_strInstruction);
        }

        using (new EditorGUI.DisabledScope(StudioPerfDoctor.LatestScenario().Length == 0 || IsJobBusy() == true))
        {
            if (GUILayout.Button("마지막 시나리오 다시 (Claude 없이)", GUILayout.Height(26.0f)) == true)
            {
                int iKeep = m_iSeconds;
                PerfDoctorEnv.Queue(() => StudioPerfDoctor.RunBuild(iKeep, m_bCallstacks, StudioPerfDoctor.ePlay.Scenario, ""));
            }
        }

        EditorGUILayout.EndHorizontal();
        EditorGUILayout.LabelField("빌드 → 봇이 오프라인으로 들어가 지시대로 플레이 → 단계마다 구간을 나눠 잰다 → Claude 가 무엇을 했고 어디가 느렸는지 보고 (몇 분, 그동안 Unity 가 멈춘다)", EditorStyles.wordWrappedMiniLabel);
        EditorGUILayout.Space(4.0f);
        EditorGUILayout.BeginHorizontal();
        using (new EditorGUI.DisabledScope(bCanRun == false || m_refReport == null))
        {
            if (GUILayout.Button("심화 분석", GUILayout.Height(26.0f), GUILayout.Width(120.0f)) == true)
                m_strAgentError = StudioPerfAgentBridge.StartAgent("analyze", $"-Report \"{Path.GetFullPath(m_strReportPath)}\"");
        }

        GUILayout.Label("이 결과 + 코드를 Claude 가 읽고 원인 · 고칠 곳 · 예상 효과를 번호 목록으로 쓴다 (코드는 안 바꾼다)", EditorStyles.wordWrappedMiniLabel);
        EditorGUILayout.EndHorizontal();

        string strAnalysis = m_refReport != null || StudioPerfAgentBridge.LatestAnalysis().Contains("play-") == true ? StudioPerfAgentBridge.LatestAnalysis() : "";
        if (strAnalysis.Length > 0)
        {
            if (strAnalysis != m_strAnalysisPath || File.GetLastWriteTimeUtc(strAnalysis).Ticks != m_lAnalysisTicks)
            {
                m_strAnalysisPath = strAnalysis;
                m_lAnalysisTicks = File.GetLastWriteTimeUtc(strAnalysis).Ticks;
                m_strAnalysisText = File.ReadAllText(strAnalysis);
            }

            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField($"Claude 보고: {Path.GetFileName(strAnalysis)}", EditorStyles.miniBoldLabel);
            if (GUILayout.Button("파일로 열기", EditorStyles.miniButton, GUILayout.Width(80.0f)) == true)
                EditorUtility.OpenWithDefaultApp(strAnalysis);

            EditorGUILayout.EndHorizontal();
            m_vAnalysis = EditorGUILayout.BeginScrollView(m_vAnalysis, GUILayout.Height(220.0f));
            EditorGUILayout.LabelField(m_strAnalysisText, m_refWrap);
            EditorGUILayout.EndScrollView();

            EditorGUILayout.BeginHorizontal();
            m_strFixItems = EditorGUILayout.TextField(new GUIContent("고칠 번호", "예: 1,3 — 비우면 분석에서 '자동 해결: 가능' 인 것 전부"), m_strFixItems);
            using (new EditorGUI.DisabledScope(bCanRun == false || m_strGh.Length == 0))
            {
                if (GUILayout.Button("해결 → PR 올리기", GUILayout.Height(24.0f), GUILayout.Width(140.0f)) == true && ConfirmFix() == true)
                    m_strAgentError = StudioPerfAgentBridge.StartAgent("fix", $"-Analysis \"{strAnalysis}\" -Items \"{m_strFixItems.Replace("\"", "")}\"");
            }

            EditorGUILayout.EndHorizontal();
        }

        EditorGUILayout.BeginHorizontal();
        using (new EditorGUI.DisabledScope(bCanRun == false || m_strGh.Length == 0))
        {
            if (GUILayout.Button("PR 댓글 지금 확인", EditorStyles.miniButtonLeft, GUILayout.Width(120.0f)) == true)
                m_strAgentError = StudioPerfAgentBridge.StartAgent("watch", "");
        }

        bool bWatch = EditorPrefs.GetBool(StudioPerfAgentBridge.PREF_WATCH, false);
        bool bNewWatch = GUILayout.Toggle(bWatch, "Unity 가 켜져 있으면 5분마다 PR 댓글 확인", EditorStyles.miniButtonMid);
        if (bNewWatch != bWatch)
            EditorPrefs.SetBool(StudioPerfAgentBridge.PREF_WATCH, bNewWatch);

        using (new EditorGUI.DisabledScope(bCanRun == false))
        {
            if (GUILayout.Button("매일 밤 자동 진단 등록", EditorStyles.miniButtonMid, GUILayout.Width(140.0f)) == true
                && EditorUtility.DisplayDialog("성능 진단 — 매일 밤 자동", "Windows 작업 스케줄러에 'NoMorePotion PerfDoctor Nightly' 를 등록한다 (매일 03:10).\n그때 녹화 재생으로 진단하고 Claude 가 심화 분석을 Logs/PerfDoctor/agent 에 남긴다. 코드는 바꾸지 않는다.\nPC 가 켜져 있어야 한다.", "등록", "취소") == true)
                m_strAgentError = StudioPerfAgentBridge.StartAgent("schedule", "");
        }

        if (GUILayout.Button("기록 폴더", EditorStyles.miniButtonRight, GUILayout.Width(70.0f)) == true)
            EditorUtility.RevealInFinder(StudioPerfAgentBridge.AgentDir);

        EditorGUILayout.EndHorizontal();
    }

    private long m_lAnalysisTicks = 0;
    private string m_strInstruction = "";

    // 지시는 파일로 넘긴다 — 명령줄 따옴표 · 줄바꿈 문제를 피한다
    private static string StartPlay(string _strInstruction)
    {
        string strFile = Path.Combine(StudioPerfAgentBridge.AgentDir, $"instruction-{PerfDoctorEnv.Stamp()}.txt");
        PerfDoctorEnv.Write(strFile, _strInstruction.Trim());
        return StudioPerfAgentBridge.StartAgent("play", $"-InstructionFile \"{strFile}\"");
    }

    // 봇이 한 일 — 단계마다 성공 · 실패와 이유
    private void DrawBot()
    {
        PerfBotLog refBot = m_refReport.Bot;
        if (refBot == null || refBot.Steps == null || refBot.Steps.Count == 0)
            return;

        SectionTitle($"봇 플레이 — '{refBot.Title}' · {refBot.Seconds:F0}초 · 실패 {refBot.Failed}단계 · 던짐 {refBot.Thrown} · 맞음 {refBot.Landed} · 보스 타격 {refBot.BossHits} · 처치 {refBot.BossKills} · 사망 {refBot.Deaths}{(refBot.Finished == false ? " · 끝까지 못 감" : "")}");
        for (int i = 0; i < refBot.Steps.Count; ++i)
        {
            PerfBotResult refStep = refBot.Steps[i];
            EditorGUILayout.BeginHorizontal();
            GUILayout.Label(refStep.Ok == true ? "✓" : "✗", GUILayout.Width(16.0f));
            GUILayout.Label($"{refStep.Do}{(string.IsNullOrEmpty(refStep.Label) == false ? $" [{refStep.Label}]" : "")}", GUILayout.Width(170.0f));
            GUILayout.Label($"{refStep.Start:F0}~{refStep.End:F0}초", GUILayout.Width(70.0f));
            GUILayout.Label(refStep.Message, m_refWrap);
            EditorGUILayout.EndHorizontal();
        }
    }

    private void DrawSetup(string _strText, string _strCommand)
    {
        EditorGUILayout.BeginHorizontal();
        EditorGUILayout.HelpBox($"{_strText}\n{_strCommand}", MessageType.Warning);
        if (GUILayout.Button("명령 복사", GUILayout.Width(70.0f), GUILayout.Height(38.0f)) == true)
            EditorGUIUtility.systemCopyBuffer = _strCommand;

        EditorGUILayout.EndHorizontal();
    }

    private static bool ConfirmFix()
    {
        string strScenario = StudioPerfDoctor.LatestScenario();
        string strMeasure = strScenario.Length > 0 ? $"고치기 전 · 후를 마지막 시나리오({Path.GetFileName(strScenario)})로 봇이 한 번씩 플레이해 재서 (각 몇 분, 그동안 Unity 가 멈춘다)" : "시나리오가 없어 전 · 후 숫자는 재지 않고";
        return EditorUtility.DisplayDialog("성능 진단 — 해결 → PR",
            $"Claude 가 새 브랜치(perf/…)를 origin/feat/wang/tool 에서 따서 코드를 고치고,\n{strMeasure} PR 을 feat/wang/tool 로 올린다.\n\n작업 트리에 커밋 안 한 변경이 있으면 시작하지 않는다. 끝나면 원래 브랜치로 돌아온다.\n머지는 직접 한다.",
            "시작", "취소");
    }

    // ───────────── 자동 개선 ─────────────

    private void DrawAutoFix()
    {
        EditorGUILayout.Space(8.0f);
        m_bFixOpen = EditorGUILayout.Foldout(m_bFixOpen, "자동 개선 — 반입 설정만 바꾼다 (원본 파일 그대로 · 되돌리기 가능)", true, EditorStyles.foldoutHeader);
        if (m_bFixOpen == false)
            return;

        if (m_bFixScanned == false && m_bFixScanning == false)
        {
            m_bFixScanning = true;
            EditorApplication.delayCall += ScanFixes;
        }

        if (m_bFixScanning == true)
        {
            EditorGUILayout.LabelField("고칠 반입 설정을 찾는 중…", EditorStyles.miniLabel);
            return;
        }

        string strBackup = StudioPerfAutoFix.LatestBackup();
        if (m_listFix.Count == 0)
        {
            EditorGUILayout.HelpBox("이 결과에서 자동으로 고칠 반입 설정이 없다 (이미 고쳤거나 해당 없음).", MessageType.Info);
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
                if (GUILayout.Button(new GUIContent(refItem.Name, refItem.Path), EditorStyles.linkLabel, GUILayout.Width(170.0f)) == true)
                    OpenLink(refItem.Path, 0);

                GUILayout.Label(refItem.What, GUILayout.Width(220.0f));
                GUILayout.Label($"−{refItem.SaveMB:F1}MB", GUILayout.Width(70.0f));
                GUILayout.Label(refItem.Risk, EditorStyles.wordWrappedMiniLabel);
                EditorGUILayout.EndHorizontal();
            }

            if (m_listFix.Count > FIX_ROWS)
                EditorGUILayout.LabelField($"… 외 {m_listFix.Count - FIX_ROWS}개 (큰 순서로 {FIX_ROWS}개만 보인다)", EditorStyles.miniLabel);

            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("모두 선택", EditorStyles.miniButtonLeft, GUILayout.Width(80.0f)) == true)
                SetAllFix(true);

            if (GUILayout.Button("선택 해제", EditorStyles.miniButtonRight, GUILayout.Width(80.0f)) == true)
                SetAllFix(false);

            using (new EditorGUI.DisabledScope(iSel == 0))
            {
                if (GUILayout.Button($"선택한 {iSel}개 적용 (약 {fSelMB:F0}MB 줄어듦)", GUILayout.Height(24.0f)) == true)
                    ApplyFixes(iSel, fSelMB);
            }

            EditorGUILayout.EndHorizontal();
        }

        using (new EditorGUI.DisabledScope(string.IsNullOrEmpty(strBackup) == true))
        {
            if (GUILayout.Button(string.IsNullOrEmpty(strBackup) == true ? "마지막 적용 되돌리기 (적용한 기록 없음)" : $"마지막 적용 되돌리기 ({Path.GetFileName(strBackup)})", EditorStyles.miniButton) == true
                && EditorUtility.DisplayDialog("성능 진단 — 되돌리기", "마지막 자동 개선 전의 반입 설정으로 되돌리고 다시 임포트한다.", "되돌리기", "취소") == true)
            {
                StudioPerfAutoFix.Revert(strBackup);
                m_bFixScanned = false;
            }
        }

        EditorGUILayout.LabelField("코드 문제(GC · 한꺼번에 생성 · 끊김)는 자동으로 고치지 않는다 — 아래 진단의 줄 링크를 연다. 적용 뒤엔 다시 진단해 숫자를 비교한다.", EditorStyles.wordWrappedMiniLabel);
    }

    private void ScanFixes()
    {
        try
        {
            m_listFix = StudioPerfAutoFix.Collect(m_refReport);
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

    // 구간별 표 — 기록 중에 적은 이름부터 다음 이름 앞까지
    private void DrawSegments()
    {
        List<PerfDoctorSegment> listSeg = m_refReport.Segments;
        if (listSeg == null || listSeg.Count == 0)
            return;

        float fTarget = m_refReport.TargetMs;
        SectionTitle($"구간별 — 기록 중에 적은 이름 ({listSeg.Count}개)");
        EditorGUILayout.BeginHorizontal();
        GUILayout.Label("구간", EditorStyles.miniBoldLabel, GUILayout.Width(120.0f));
        GUILayout.Label("시간", EditorStyles.miniBoldLabel, GUILayout.Width(50.0f));
        GUILayout.Label("보통 · p95 · 최대", EditorStyles.miniBoldLabel, GUILayout.Width(170.0f));
        GUILayout.Label("끊김", EditorStyles.miniBoldLabel, GUILayout.Width(40.0f));
        GUILayout.Label("GC/프레임", EditorStyles.miniBoldLabel, GUILayout.Width(70.0f));
        GUILayout.Label("가장 비싼 곳", EditorStyles.miniBoldLabel);
        EditorGUILayout.EndHorizontal();
        for (int i = 0; i < listSeg.Count; ++i)
        {
            PerfDoctorSegment refSeg = listSeg[i];
            Rect tRow = EditorGUILayout.BeginHorizontal();
            int iLevel = Level(refSeg.P95Ms, fTarget * 1.05f, fTarget * 1.5f);
            EditorGUI.DrawRect(new Rect(tRow.x, tRow.y + 2.0f, 3.0f, tRow.height - 4.0f), LevelColor(iLevel));
            GUILayout.Label(refSeg.Label, GUILayout.Width(120.0f));
            GUILayout.Label($"{refSeg.Seconds:F1}초", GUILayout.Width(50.0f));
            GUILayout.Label($"{StudioPerfRules.Ms(refSeg.P50Ms)} · {StudioPerfRules.Ms(refSeg.P95Ms)} · {StudioPerfRules.Ms(refSeg.MaxMs)}", GUILayout.Width(170.0f));
            GUILayout.Label(refSeg.Hitches.ToString(), GUILayout.Width(40.0f));
            GUILayout.Label(StudioPerfRules.Bytes(refSeg.GcAvgBytes), GUILayout.Width(70.0f));
            string strTop = refSeg.TopNames.Length > 0 ? $"{refSeg.TopNames[0]} {StudioPerfRules.Ms(refSeg.TopAvgMs[0])}" : "";
            GUILayout.Label(strTop, m_refWrap);
            EditorGUILayout.EndHorizontal();
        }
    }

    private void DrawFrameChart()
    {
        PerfDoctorSeries refSer = m_refReport.Series;
        int iFrames = refSer.FrameMs.Length;
        int iCats = m_refReport.Categories.Length;
        SectionTitle($"프레임 시간 — 범주별로 쌓은 막대 (선: 목표 {StudioPerfRules.Ms(m_refReport.TargetMs)} · 점선 위치: 끊김 {StudioPerfRules.Ms(m_refReport.HitchMs)})");
        Rect tChart = GUILayoutUtility.GetRect(position.width - 24.0f, CHART_HEIGHT);
        EditorGUI.DrawRect(tChart, SurfaceColor());
        float fMax = m_fFrameMax;
        int iCols = Mathf.Max(1, Mathf.FloorToInt(tChart.width));
        float fColW = tChart.width / Mathf.Min(iCols, iFrames);
        int iBuckets = Mathf.Min(iCols, iFrames);

        // 준비 구간 흐리게
        if (m_refReport.WarmupFrames > 0)
        {
            float fW = tChart.width * m_refReport.WarmupFrames / iFrames;
            EditorGUI.DrawRect(new Rect(tChart.x, tChart.y, fW, tChart.height), new Color(0.5f, 0.5f, 0.5f, 0.12f));
        }

        if (Event.current.type == EventType.Repaint)
        {
            BeginGl(tChart);
            GL.Begin(GL.QUADS);
            for (int b = 0; b < iBuckets; ++b)
            {
                int iFrame = PickFrame(refSer.FrameMs, b, iBuckets);
                float fX0 = b * fColW;
                float fX1 = fX0 + Mathf.Max(1.0f, fColW - (fColW >= 4.0f ? 1.0f : 0.0f));
                float fY = 0.0f;
                for (int c = 0; c < iCats; ++c)
                {
                    float fMs = refSer.Cat[iFrame * iCats + c];
                    if (fMs <= 0.0f)
                        continue;

                    // GL 은 GUI 클립을 따르지 않는다 — 차트 높이를 넘는 막대는 위에서 자른다 (안 자르면 위 칸까지 튀어나온다)
                    float fH = fMs / fMax * tChart.height;
                    float fBottom = tChart.height - fY;
                    if (fBottom <= 0.0f)
                        break;

                    Quad(fX0, Mathf.Max(0.0f, fBottom - fH), fX1, fBottom, m_arrSeries[Mathf.Min(c, m_arrSeries.Length - 1)]);
                    fY += fH;
                }
            }

            GL.End();
            HLine(tChart, m_refReport.TargetMs / fMax, LevelColor(0));
            HLine(tChart, m_refReport.HitchMs / fMax, LevelColor(2));
            GL.PopMatrix();
            GUI.EndClip();
        }

        DrawMarkLines(tChart, iFrames);
        AxisLabel(tChart, fMax, "ms");
        DrawLegend();
        FrameTooltip(tChart, iBuckets);
    }

    // 구간 표시한 프레임에 세로선 + 이름
    private void DrawMarkLines(Rect _tChart, int _iFrames)
    {
        PerfDoctorSeries refSer = m_refReport.Series;
        if (refSer.MarkFrames == null || refSer.MarkFrames.Length == 0 || _iFrames <= 0)
            return;

        Color tColor = EditorGUIUtility.isProSkin == true ? new Color(1.0f, 1.0f, 1.0f, 0.8f) : new Color(0.0f, 0.0f, 0.0f, 0.8f);
        for (int i = 0; i < refSer.MarkFrames.Length; ++i)
        {
            float fX = _tChart.x + _tChart.width * refSer.MarkFrames[i] / _iFrames;
            EditorGUI.DrawRect(new Rect(fX, _tChart.y, 1.0f, _tChart.height), tColor);
            string strLabel = i < refSer.MarkLabels.Length ? refSer.MarkLabels[i] : "";
            GUI.Label(new Rect(fX + 2.0f, _tChart.y + 2.0f, 120.0f, 16.0f), strLabel, EditorStyles.miniLabel);
        }
    }

    private void FrameTooltip(Rect _tChart, int _iBuckets)
    {
        Vector2 vMouse = Event.current.mousePosition;
        if (_tChart.Contains(vMouse) == false)
            return;

        PerfDoctorSeries refSer = m_refReport.Series;
        int iBucket = Mathf.Clamp(Mathf.FloorToInt((vMouse.x - _tChart.x) / _tChart.width * _iBuckets), 0, _iBuckets - 1);
        int iFrame = PickFrame(refSer.FrameMs, iBucket, _iBuckets);
        string strText = $"#{iFrame} · {StudioPerfRules.Ms(refSer.FrameMs[iFrame])} · GC {refSer.GcKB[iFrame]:F1}KB";
        for (int k = 0; k < StudioPerfAnalyzer.TOP_PER_FRAME; ++k)
        {
            int iName = refSer.TopName[iFrame * StudioPerfAnalyzer.TOP_PER_FRAME + k];
            if (iName >= 0 && iName < refSer.Names.Length)
                strText += $"\n{refSer.Names[iName]} {StudioPerfRules.Ms(refSer.TopMs[iFrame * StudioPerfAnalyzer.TOP_PER_FRAME + k])}";
        }

        GUIContent refContent = new GUIContent(strText);
        Vector2 vSize = EditorStyles.helpBox.CalcSize(refContent);
        float fX = Mathf.Min(vMouse.x + 12.0f, _tChart.xMax - vSize.x);
        GUI.Box(new Rect(fX, _tChart.y + 4.0f, vSize.x, vSize.y), refContent, EditorStyles.helpBox);
        EditorGUI.DrawRect(new Rect(vMouse.x, _tChart.y, 1.0f, _tChart.height), new Color(0.5f, 0.5f, 0.5f, 0.6f));
    }

    // 한 칸에 여러 프레임이 들어가면 가장 느린 프레임을 보여 준다 (튄 곳이 사라지지 않게)
    private static int PickFrame(float[] _arrMs, int _iBucket, int _iBuckets)
    {
        int iFrom = _iBucket * _arrMs.Length / _iBuckets;
        int iTo = Mathf.Max(iFrom + 1, (_iBucket + 1) * _arrMs.Length / _iBuckets);
        int iBest = iFrom;
        for (int i = iFrom; i < iTo && i < _arrMs.Length; ++i)
        {
            if (_arrMs[i] > _arrMs[iBest])
                iBest = i;
        }

        return iBest;
    }

    private void DrawLegend()
    {
        EditorGUILayout.BeginHorizontal();
        for (int c = 0; c < m_refReport.Categories.Length && c < m_refReport.CategoryAvg.Count; ++c)
        {
            Rect tSwatch = GUILayoutUtility.GetRect(10.0f, 14.0f, GUILayout.Width(10.0f));
            EditorGUI.DrawRect(new Rect(tSwatch.x, tSwatch.y + 3.0f, 10.0f, 10.0f), m_arrSeries[Mathf.Min(c, m_arrSeries.Length - 1)]);
            GUILayout.Label($"{m_refReport.Categories[c]} {m_refReport.CategoryAvg[c].AvgMs:F1}", EditorStyles.miniLabel, GUILayout.ExpandWidth(false));
        }

        GUILayout.FlexibleSpace();
        EditorGUILayout.EndHorizontal();
    }

    private void DrawGcChart()
    {
        PerfDoctorSeries refSer = m_refReport.Series;
        SectionTitle($"GC 할당 — 프레임마다 KB (빨간 눈금: GC 수거 {m_refReport.Stats.GcCollects}번)");
        Rect tChart = GUILayoutUtility.GetRect(position.width - 24.0f, MINI_HEIGHT);
        EditorGUI.DrawRect(tChart, SurfaceColor());
        int iFrames = refSer.GcKB.Length;
        int iBuckets = Mathf.Min(Mathf.Max(1, Mathf.FloorToInt(tChart.width)), iFrames);
        float fMax = 1.0f;
        for (int i = m_refReport.WarmupFrames; i < iFrames; ++i)
            fMax = Mathf.Max(fMax, refSer.GcKB[i]);

        // 단발 큰 할당이 나머지를 눌러 버리지 않게 위를 자른다
        float fCap = Mathf.Max(1.0f, Mathf.Min(fMax, m_refReport.Stats.GcAvgBytes / 1024.0f * 6.0f));
        if (Event.current.type == EventType.Repaint)
        {
            float fColW = tChart.width / iBuckets;
            BeginGl(tChart);
            GL.Begin(GL.QUADS);
            for (int b = 0; b < iBuckets; ++b)
            {
                int iFrame = PickFrame(refSer.GcKB, b, iBuckets);
                float fH = Mathf.Min(1.0f, refSer.GcKB[iFrame] / fCap) * tChart.height;
                Quad(b * fColW, tChart.height - fH, b * fColW + Mathf.Max(1.0f, fColW - 1.0f), tChart.height, m_arrSeries[StudioPerfAnalyzer.CAT_GC]);
            }

            for (int i = 0; i < refSer.Collects.Length; ++i)
            {
                float fX = tChart.width * refSer.Collects[i] / iFrames;
                Quad(fX, 0.0f, fX + 2.0f, 8.0f, LevelColor(2));
            }

            GL.End();
            GL.PopMatrix();
            GUI.EndClip();
        }

        AxisLabel(tChart, fCap, "KB");
    }

    private void DrawMemoryCharts()
    {
        PerfDoctorSeries refSer = m_refReport.Series;
        SectionTitle("메모리 — 관리 힙(MB) · 전체 사용(MB) · 게임 오브젝트 수 (각자 축)");
        Rect tRow = GUILayoutUtility.GetRect(position.width - 24.0f, MINI_HEIGHT);
        float fThird = (tRow.width - 16.0f) / 3.0f;
        DrawLine(new Rect(tRow.x, tRow.y, fThird, tRow.height), refSer.HeapMB, m_arrSeries[0], "관리 힙", "MB");
        DrawLine(new Rect(tRow.x + fThird + 8.0f, tRow.y, fThird, tRow.height), refSer.TotalMB, m_arrSeries[1], "전체 사용", "MB");
        DrawLine(new Rect(tRow.x + (fThird + 8.0f) * 2.0f, tRow.y, fThird, tRow.height), refSer.GameObjects, m_arrSeries[2], "오브젝트", "개");
    }

    private void DrawLine(Rect _tChart, float[] _arrValue, Color _tColor, string _strLabel, string _strUnit)
    {
        EditorGUI.DrawRect(_tChart, SurfaceColor());
        if (_arrValue == null || _arrValue.Length < 2)
            return;

        float fMin = float.MaxValue;
        float fMax = float.MinValue;
        for (int i = 0; i < _arrValue.Length; ++i)
        {
            fMin = Mathf.Min(fMin, _arrValue[i]);
            fMax = Mathf.Max(fMax, _arrValue[i]);
        }

        float fRange = Mathf.Max(0.5f, fMax - fMin);
        if (Event.current.type == EventType.Repaint)
        {
            int iBuckets = Mathf.Min(_arrValue.Length, Mathf.Max(2, Mathf.FloorToInt(_tChart.width)));
            Vector3[] arrPoint = new Vector3[iBuckets];
            for (int b = 0; b < iBuckets; ++b)
            {
                int iIndex = b * (_arrValue.Length - 1) / (iBuckets - 1);
                float fY = (_arrValue[iIndex] - fMin) / fRange;
                arrPoint[b] = new Vector3(_tChart.x + _tChart.width * b / (iBuckets - 1), _tChart.yMax - 6.0f - fY * (_tChart.height - 22.0f), 0.0f);
            }

            Handles.color = _tColor;
            Handles.DrawAAPolyLine(2.0f, arrPoint);
        }

        GUI.Label(new Rect(_tChart.x + 6.0f, _tChart.y + 2.0f, _tChart.width - 12.0f, 16.0f), $"{_strLabel} {_arrValue[0]:0.#} → {_arrValue[_arrValue.Length - 1]:0.#}{_strUnit} (최대 {fMax:0.#})", EditorStyles.miniLabel);
    }

    private static void BeginGl(Rect _tRect)
    {
        GUI.BeginClip(_tRect);
        GL.PushMatrix();
        GlMaterial().SetPass(0);
    }

    // 정점 색을 그대로 칠하는 에디터 내장 셰이더 — 막대 수백 개를 한 번에 그린다
    private static Material GlMaterial()
    {
        if (m_refGlMaterial != null)
            return m_refGlMaterial;

        m_refGlMaterial = new Material(Shader.Find("Hidden/Internal-Colored")) { hideFlags = HideFlags.HideAndDontSave };
        m_refGlMaterial.SetInt(ZTestId, (int)UnityEngine.Rendering.CompareFunction.Always);
        m_refGlMaterial.SetInt(CullId, (int)UnityEngine.Rendering.CullMode.Off);
        m_refGlMaterial.SetInt(ZWriteId, 0);
        return m_refGlMaterial;
    }

    private static void Quad(float _fX0, float _fY0, float _fX1, float _fY1, Color _tColor)
    {
        GL.Color(_tColor);
        GL.Vertex3(_fX0, _fY0, 0.0f);
        GL.Vertex3(_fX1, _fY0, 0.0f);
        GL.Vertex3(_fX1, _fY1, 0.0f);
        GL.Vertex3(_fX0, _fY1, 0.0f);
    }

    private static void HLine(Rect _tChart, float _fRatio, Color _tColor)
    {
        if (_fRatio <= 0.0f || _fRatio >= 1.0f)
            return;

        float fY = _tChart.height - _fRatio * _tChart.height;
        GL.Begin(GL.QUADS);
        Quad(0.0f, fY - 0.5f, _tChart.width, fY + 0.5f, _tColor);
        GL.End();
    }

    private static void AxisLabel(Rect _tChart, float _fMax, string _strUnit)
    {
        GUI.Label(new Rect(_tChart.xMax - 70.0f, _tChart.y, 68.0f, 14.0f), $"{_fMax:F0}{_strUnit}", EditorStyles.centeredGreyMiniLabel);
    }

    // ───────────── 진단 ─────────────

    private void DrawFindings()
    {
        SectionTitle($"진단 — 문제 {m_refReport.Stats.Critical} · 주의 {m_refReport.Stats.Warning} · 참고 {m_refReport.Stats.Info}");
        for (int i = 0; i < m_refReport.Findings.Count; ++i)
        {
            PerfDoctorFinding refFind = m_refReport.Findings[i];
            int iLevel = SeverityLevel(refFind.Severity);
            Rect tHead = GUILayoutUtility.GetRect(position.width - 24.0f, 22.0f);
            EditorGUI.DrawRect(tHead, SurfaceColor());
            EditorGUI.DrawRect(new Rect(tHead.x, tHead.y, 3.0f, tHead.height), LevelColor(iLevel));
            bool bOpen = m_hashOpen.Contains(i);
            bool bNext = EditorGUI.Foldout(new Rect(tHead.x + 8.0f, tHead.y + 2.0f, tHead.width - 10.0f, 18.0f), bOpen, $"{SeverityWord(refFind.Severity)} · {refFind.Area} — {refFind.Title}", true, EditorStyles.foldout);
            if (bNext != bOpen)
            {
                if (bNext == true)
                    m_hashOpen.Add(i);
                else
                    m_hashOpen.Remove(i);
            }

            if (bNext == false)
                continue;

            EditorGUI.indentLevel++;
            Field("근거", refFind.Evidence);
            Field("원인", refFind.Cause);
            if (string.IsNullOrEmpty(refFind.Fix) == false)
            {
                EditorGUILayout.LabelField("개선 방향", EditorStyles.miniBoldLabel);
                string[] arrStep = refFind.Fix.Split('\n');
                for (int s = 0; s < arrStep.Length; ++s)
                    EditorGUILayout.LabelField($"• {arrStep[s]}", m_refWrap);
            }

            for (int l = 0; l < refFind.Links.Count; ++l)
                DrawLink(refFind.Links[l]);

            EditorGUI.indentLevel--;
            EditorGUILayout.Space(4.0f);
        }
    }

    private void Field(string _strLabel, string _strText)
    {
        if (string.IsNullOrEmpty(_strText) == true)
            return;

        EditorGUILayout.LabelField(_strLabel, EditorStyles.miniBoldLabel);
        EditorGUILayout.LabelField(_strText, m_refWrap);
    }

    private void DrawLink(PerfDoctorLink _refLink)
    {
        EditorGUILayout.BeginHorizontal();
        GUILayout.Space(EditorGUI.indentLevel * 15.0f);
        using (new EditorGUI.DisabledScope(string.IsNullOrEmpty(_refLink.Path) == true))
        {
            if (GUILayout.Button(new GUIContent(_refLink.Label, _refLink.Path), EditorStyles.linkLabel, GUILayout.ExpandWidth(false)) == true)
                OpenLink(_refLink.Path, _refLink.Line);
        }

        if (string.IsNullOrEmpty(_refLink.Code) == false)
            GUILayout.Label(_refLink.Code, m_refCode);

        EditorGUILayout.EndHorizontal();
    }

    private static void OpenLink(string _strPath, int _iLine)
    {
        Object refObj = AssetDatabase.LoadMainAssetAtPath(_strPath);
        if (refObj == null)
            return;

        if (_iLine > 0 && refObj is MonoScript)
        {
            AssetDatabase.OpenAsset(refObj, _iLine);
            return;
        }

        Selection.activeObject = refObj;
        EditorGUIUtility.PingObject(refObj);
    }

    private void DrawTopLists()
    {
        SectionTitle("GC 를 가장 많이 만드는 곳");
        for (int i = 0; i < m_refReport.GcTop.Count && i < TOP_ROWS; ++i)
        {
            PerfDoctorGcSite refSite = m_refReport.GcTop[i];
            string strWhere = refSite.Parent != refSite.Owner && string.IsNullOrEmpty(refSite.Parent) == false ? $"{refSite.Owner} › {refSite.Parent}" : refSite.Owner;
            EditorGUILayout.BeginHorizontal();
            GUILayout.Label($"{StudioPerfRules.Bytes(refSite.AvgBytes)}/프레임", GUILayout.Width(90.0f));
            GUILayout.Label($"{strWhere}  ({refSite.FramesPct:F0}% 프레임){(string.IsNullOrEmpty(refSite.Why) == false ? " — " + refSite.Why : "")}", m_refWrap);
            if (string.IsNullOrEmpty(refSite.Script) == false && GUILayout.Button($"{Path.GetFileName(refSite.Script)}:{refSite.Line}", EditorStyles.linkLabel, GUILayout.ExpandWidth(false)) == true)
                OpenLink(refSite.Script, refSite.Line);

            EditorGUILayout.EndHorizontal();
        }

        SectionTitle("CPU 를 가장 많이 쓰는 곳 (자기 시간)");
        for (int i = 0; i < m_refReport.CpuTop.Count && i < TOP_ROWS + 2; ++i)
        {
            PerfDoctorMarker refMarker = m_refReport.CpuTop[i];
            EditorGUILayout.BeginHorizontal();
            GUILayout.Label(StudioPerfRules.Ms(refMarker.AvgMs), GUILayout.Width(90.0f));
            GUILayout.Label($"{refMarker.Name}  [{refMarker.Category}] 최대 {StudioPerfRules.Ms(refMarker.MaxMs)}", m_refWrap);
            if (string.IsNullOrEmpty(refMarker.Script) == false && GUILayout.Button($"{Path.GetFileName(refMarker.Script)}:{refMarker.Line}", EditorStyles.linkLabel, GUILayout.ExpandWidth(false)) == true)
                OpenLink(refMarker.Script, refMarker.Line);

            EditorGUILayout.EndHorizontal();
        }

        EditorGUILayout.Space(10.0f);
    }

    // ───────────── 모양 ─────────────

    private void SectionTitle(string _strText)
    {
        EditorGUILayout.Space(8.0f);
        EditorGUILayout.LabelField(_strText, EditorStyles.boldLabel);
    }

    private static void DrawRule()
    {
        Rect tRule = GUILayoutUtility.GetRect(1.0f, 1.0f, GUILayout.ExpandWidth(true));
        EditorGUI.DrawRect(tRule, new Color(0.5f, 0.5f, 0.5f, 0.3f));
    }

    private void EnsureStyles()
    {
        if (m_arrSeries == null)
        {
            string[] arrHex = EditorGUIUtility.isProSkin == true ? m_arrSeriesDark : m_arrSeriesLight;
            m_arrSeries = new Color[arrHex.Length];
            for (int i = 0; i < arrHex.Length; ++i)
                ColorUtility.TryParseHtmlString(arrHex[i], out m_arrSeries[i]);
        }

        if (m_refWrap == null)
            m_refWrap = new GUIStyle(EditorStyles.label) { wordWrap = true, richText = false };

        if (m_refTileValue == null)
            m_refTileValue = new GUIStyle(EditorStyles.boldLabel) { fontSize = 14, clipping = TextClipping.Clip };

        if (m_refCode == null)
            m_refCode = new GUIStyle(EditorStyles.miniLabel) { font = EditorStyles.standardFont, wordWrap = true };
    }

    private static Color SurfaceColor()
    {
        return EditorGUIUtility.isProSkin == true ? new Color(0.13f, 0.13f, 0.13f) : new Color(1.0f, 1.0f, 1.0f);
    }

    // dataviz 상태 색: 좋음 · 주의(warning) · 문제(critical)
    private static Color LevelColor(int _iLevel)
    {
        switch (_iLevel)
        {
            case 2:
                return new Color(0.863f, 0.235f, 0.239f);
            case 1:
                return new Color(0.984f, 0.702f, 0.082f);
            case 3:
                return new Color(0.6f, 0.6f, 0.6f);
            default:
                return new Color(0.039f, 0.675f, 0.137f);
        }
    }

    private static string LevelIcon(int _iLevel)
    {
        switch (_iLevel)
        {
            case 2:
                return "✕";
            case 1:
                return "!";
            default:
                return "✓";
        }
    }

    private static int SeverityLevel(string _strSeverity)
    {
        switch (_strSeverity)
        {
            case StudioPerfRules.SEV_CRITICAL:
                return 2;
            case StudioPerfRules.SEV_WARNING:
                return 1;
            case StudioPerfRules.SEV_INFO:
                return 3;
            default:
                return 0;
        }
    }

    private static string SeverityWord(string _strSeverity)
    {
        switch (_strSeverity)
        {
            case StudioPerfRules.SEV_CRITICAL:
                return "✕ 문제";
            case StudioPerfRules.SEV_WARNING:
                return "! 주의";
            case StudioPerfRules.SEV_INFO:
                return "i 참고";
            default:
                return "✓ 좋음";
        }
    }
}
