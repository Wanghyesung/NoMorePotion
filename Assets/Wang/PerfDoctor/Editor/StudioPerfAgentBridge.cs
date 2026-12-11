using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

/*///////////////////////////////////////////
            PerfAgentRequest · PerfAgentDone · PerfAgentStatus
기능 : 에이전트(Tools/PerfDoctor/perf-agent.ps1 + Claude Code)와 열린 Unity 가 파일로 주고받는 것
       요청: Logs/PerfDoctor/requests/<id>.request.json  →  결과: <id>.done.json (숫자 요약 · 보고서 경로)
       상태: Logs/PerfDoctor/agent/status.json (스크립트가 쓰고 진단 창이 읽는다)
 *///////////////////////////////////////////

[Serializable]
public sealed class PerfAgentRequest
{
    public string Id = "";
    public string Mode = "scenario";
    public string Scenario = "";
    public int Seconds = 60;
    public bool Refreshed;
}

[Serializable]
public sealed class PerfAgentDoneSegment
{
    public string Label = "";
    public float Seconds;
    public float P50Ms;
    public float P95Ms;
    public float MaxMs;
    public int Hitches;
    public float GcAvgBytes;
}

[Serializable]
public sealed class PerfAgentDone
{
    public string Id = "";
    public bool Ok;
    public bool Pass;
    public string Summary = "";
    public string Report = "";
    public string Html = "";
    public string Source = "";
    public float P50Ms;
    public float P95Ms;
    public float P99Ms;
    public float MaxMs;
    public int Hitches;
    public float GcAvgBytes;
    public int GcCollects;
    public float HeapEndMB;
    public float TotalEndMB;
    public int Critical;
    public int Warning;
    public List<PerfAgentDoneSegment> Segments = new List<PerfAgentDoneSegment>();
    public PerfBotLog Bot = new PerfBotLog();
}

[Serializable]
public sealed class PerfAgentStatus
{
    public string Mode = "";
    public string State = "";
    public string Message = "";
    public string Detail = "";
    public string Output = "";
    public string PrUrl = "";
    public string Updated = "";
    public string Since = "";
    public int Pid;
}

/*///////////////////////////////////////////
            StudioPerfAgentBridge
기능 : 진단 도구 ↔ Claude 에이전트 다리 (메인 세션 = 지금 쓰는 에디터, 하위 세션 = 작업 사본 Unity)
       ① 요청 파일 감시: requests/<id>.request.json 이 있으면 이 에디터에서 진단 → <id>.done.json (예전 방식 — 지금 스크립트는 쓰지 않는다)
       ② 배치 모드 입구: 하위 세션. perf-agent.ps1 이 작업 사본(<프로젝트>_PerfWorker)을 맞춘 뒤
          Unity.exe -batchmode -projectPath <작업 사본> -executeMethod StudioPerfAgentBridge.Cli -doctorOut <메인 Logs/PerfDoctor> 로 빌드 · 플레이 · 분석
       ③ 에이전트 실행: 진단 창 버튼 → powershell perf-agent.ps1 -Mode play|human|analyze|fix|watch|schedule (창 없이 · 진행은 status.json)
       ④ PR 댓글 자동 확인: 켜 두면 Unity 가 열려 있는 동안 WATCH_MINUTES 마다 -Mode watch
 *///////////////////////////////////////////

[InitializeOnLoad]
public static class StudioPerfAgentBridge
{
    public const string REQUEST_SUFFIX = ".request.json";
    public const string DONE_SUFFIX = ".done.json";
    public const string PREF_WATCH = "PerfDoctor.WatchPr";
    private const double POLL_SECONDS = 2.0;
    private const double WATCH_MINUTES = 5.0;
    private const string ARG_REQUEST = "-doctorRequestId";
    private const string ARG_MODE = "-doctorMode";
    private const string ARG_SECONDS = "-doctorSeconds";

    private static double m_dNextPoll = 0.0;
    private static double m_dNextWatch = 0.0;

    public static string RequestDir => Path.Combine(PerfDoctorEnv.ReportDir, "requests");
    public static string AgentDir => Path.Combine(PerfDoctorEnv.ReportDir, "agent");
    public static string ScriptPath => Path.Combine(PerfDoctorEnv.ProjectDir, "Tools", "PerfDoctor", "perf-agent.ps1");
    public static string StatusPath => Path.Combine(AgentDir, "status.json");

    static StudioPerfAgentBridge()
    {
        if (Application.isBatchMode == true)
            return;

        EditorApplication.update -= Poll;
        EditorApplication.update += Poll;
        m_dNextWatch = EditorApplication.timeSinceStartup + 60.0;
    }

    // ───────────── ① 요청 파일 ─────────────

    private static void Poll()
    {
        double dNow = EditorApplication.timeSinceStartup;
        if (dNow < m_dNextPoll)
            return;

        m_dNextPoll = dNow + POLL_SECONDS;
        if (EditorApplication.isCompiling == true || EditorApplication.isUpdating == true || EditorApplication.isPlayingOrWillChangePlaymode == true)
            return;

        if (PerfDoctorEnv.IsBusy() == true || StudioPerfLive.State != StudioPerfLive.eState.Idle)
            return;

        if (Directory.Exists(RequestDir) == true)
        {
            string[] arrRequest = Directory.GetFiles(RequestDir, "*" + REQUEST_SUFFIX);
            if (arrRequest.Length > 0)
            {
                Array.Sort(arrRequest, StringComparer.Ordinal);
                Handle(arrRequest[0]);
                return;
            }
        }

        if (EditorPrefs.GetBool(PREF_WATCH, false) == true && dNow >= m_dNextWatch && AgentRunning() == false)
        {
            m_dNextWatch = dNow + WATCH_MINUTES * 60.0;
            StartAgent("watch", "");
        }
    }

    private static void Handle(string _strPath)
    {
        PerfAgentRequest refRequest;
        try
        {
            refRequest = JsonUtility.FromJson<PerfAgentRequest>(File.ReadAllText(_strPath));
        }
        catch (Exception refEx)
        {
            Debug.LogError($"[성능 진단] 요청 파일을 못 읽었다 — 지운다: {_strPath}\n{refEx.Message}");
            File.Delete(_strPath);
            return;
        }

        // 먼저 한 번 다시 읽는다 — 에이전트가 브랜치를 바꿨으면 컴파일 · 도메인 리로드가 따라오고, 끝난 뒤 다음 Poll 에서 이어진다
        if (refRequest.Refreshed == false)
        {
            refRequest.Refreshed = true;
            File.WriteAllText(_strPath, JsonUtility.ToJson(refRequest, true));
            AssetDatabase.Refresh();
            return;
        }

        File.Delete(_strPath);
        Debug.Log($"[성능 진단] 에이전트 요청 {refRequest.Id} — {refRequest.Mode} 진단 시작");
        PerfDoctorEnv.Queue(() =>
        {
            PerfDoctorEnv.Quiet = true;
            try
            {
                PerfDoctorResult refResult = Run(refRequest.Mode, refRequest.Seconds, refRequest.Scenario);
                WriteDone(refRequest.Id, refResult);
                return refResult;
            }
            finally
            {
                PerfDoctorEnv.Quiet = false;
            }
        });
    }

    private static PerfDoctorResult Run(string _strMode, int _iSeconds, string _strScenario)
    {
        StudioPerfDoctor.ePlay ePlay = _strMode == "scenario" ? StudioPerfDoctor.ePlay.Scenario : StudioPerfDoctor.ePlay.Human;
        return StudioPerfDoctor.RunBuild(Mathf.Max(8, _iSeconds), true, ePlay, _strScenario ?? "");
    }

    private static void WriteDone(string _strId, PerfDoctorResult _refResult)
    {
        PerfAgentDone refDone = new PerfAgentDone { Id = _strId, Pass = _refResult.Pass, Summary = _refResult.Summary, Report = _refResult.ReportPath };
        PerfDoctorReport refReport = null;
        if (string.IsNullOrEmpty(_refResult.ReportPath) == false && File.Exists(_refResult.ReportPath) == true)
            refReport = JsonUtility.FromJson<PerfDoctorReport>(File.ReadAllText(_refResult.ReportPath));

        if (refReport != null && refReport.Series != null && refReport.Series.FrameMs != null && refReport.Series.FrameMs.Length > 0)
        {
            PerfDoctorSummary refS = refReport.Stats;
            refDone.Ok = true;
            refDone.Html = Path.ChangeExtension(_refResult.ReportPath, ".html");
            refDone.Source = refReport.Source;
            refDone.P50Ms = refS.FrameP50Ms;
            refDone.P95Ms = refS.FrameP95Ms;
            refDone.P99Ms = refS.FrameP99Ms;
            refDone.MaxMs = refS.FrameMaxMs;
            refDone.Hitches = refS.Hitches;
            refDone.GcAvgBytes = refS.GcAvgBytes;
            refDone.GcCollects = refS.GcCollects;
            refDone.HeapEndMB = refS.HeapEndMB;
            refDone.TotalEndMB = refS.TotalEndMB;
            refDone.Critical = refS.Critical;
            refDone.Warning = refS.Warning;
            refDone.Bot = refReport.Bot ?? new PerfBotLog();
            for (int i = 0; i < refReport.Segments.Count; ++i)
            {
                PerfDoctorSegment refSeg = refReport.Segments[i];
                refDone.Segments.Add(new PerfAgentDoneSegment { Label = refSeg.Label, Seconds = refSeg.Seconds, P50Ms = refSeg.P50Ms, P95Ms = refSeg.P95Ms, MaxMs = refSeg.MaxMs, Hitches = refSeg.Hitches, GcAvgBytes = refSeg.GcAvgBytes });
            }
        }

        PerfDoctorEnv.Write(Path.Combine(RequestDir, _strId + DONE_SUFFIX), JsonUtility.ToJson(refDone, true));
    }

    // ───────────── ② 배치 모드 입구 ─────────────

    // Unity.exe -batchmode -projectPath <프로젝트> -executeMethod StudioPerfAgentBridge.Cli -doctorRequestId <id> [-doctorMode scenario|build] [-doctorScenario <파일>] [-doctorSeconds N]
    public static void Cli()
    {
        string[] arrArg = Environment.GetCommandLineArgs();
        string strId = StudioPerfBot.ReadArg(arrArg, ARG_REQUEST);
        string strMode = StudioPerfBot.ReadArg(arrArg, ARG_MODE);
        string strScenario = StudioPerfBot.ReadArg(arrArg, StudioPerfBot.ARG_SCENARIO);
        int.TryParse(StudioPerfBot.ReadArg(arrArg, ARG_SECONDS), out int iSeconds);
        if (strId.Length == 0)
            strId = "cli-" + PerfDoctorEnv.Stamp();

        PerfDoctorEnv.Quiet = true;
        PerfDoctorResult refResult = Run(strMode.Length > 0 ? strMode : "scenario", iSeconds > 0 ? iSeconds : StudioPerfDoctor.DEFAULT_SECONDS, strScenario);
        WriteDone(strId, refResult);
        EditorApplication.Exit(string.IsNullOrEmpty(refResult.ReportPath) == false && File.Exists(refResult.ReportPath) == true ? 0 : 1);
    }

    // ───────────── ③ 에이전트 실행 ─────────────

    // 빈 문자열이면 시작했다. 아니면 못 한 이유
    public static string StartAgent(string _strMode, string _strArgs)
    {
        if (AgentRunning() == true)
            return "에이전트가 이미 돌고 있다 — 끝난 뒤 다시";

        if (File.Exists(ScriptPath) == false)
            return $"스크립트가 없다: {PerfDoctorEnv.Relative(ScriptPath)}";

        Directory.CreateDirectory(AgentDir);
        ProcessStartInfo refInfo = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -File \"{ScriptPath}\" -Mode {_strMode} {_strArgs}")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = PerfDoctorEnv.ProjectDir,
        };

        try
        {
            Process.Start(refInfo);
        }
        catch (Exception refEx)
        {
            return $"powershell 을 못 띄웠다: {refEx.Message}";
        }

        WriteStatus(new PerfAgentStatus { Mode = _strMode, State = "starting", Message = "시작하는 중…", Updated = DateTime.Now.ToString("HH:mm:ss") });
        return "";
    }

    public static PerfAgentStatus ReadStatus()
    {
        if (File.Exists(StatusPath) == false)
            return null;

        try
        {
            return JsonUtility.FromJson<PerfAgentStatus>(File.ReadAllText(StatusPath));
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void WriteStatus(PerfAgentStatus _refStatus)
    {
        PerfDoctorEnv.Write(StatusPath, JsonUtility.ToJson(_refStatus, true));
    }

    // 상태 파일의 Pid 가 살아 있으면 돌고 있다 (도메인 리로드 뒤에도 안다)
    public static bool AgentRunning()
    {
        PerfAgentStatus refStatus = ReadStatus();
        if (refStatus == null || (refStatus.State != "running" && refStatus.State != "starting"))
            return false;

        if (refStatus.State == "starting")
            return true;

        try
        {
            Process refProcess = Process.GetProcessById(refStatus.Pid);
            return refProcess.HasExited == false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // 진단 창 [멈춤] — 이 도구가 띄운 에이전트(powershell)와 그 아래 하위 세션(작업 사본 Unity · 게임)을 함께 끈다
    public static string StopAgent()
    {
        PerfAgentStatus refStatus = ReadStatus();
        if (refStatus == null || refStatus.Pid <= 0 || AgentRunning() == false)
            return "돌고 있는 테스트가 없다";

        try
        {
            using (Process refKill = Process.Start(new ProcessStartInfo("taskkill.exe", $"/PID {refStatus.Pid} /T /F") { UseShellExecute = false, CreateNoWindow = true }))
                refKill.WaitForExit(10000);
        }
        catch (Exception refEx)
        {
            return $"멈추지 못했다: {refEx.Message}";
        }

        refStatus.State = "failed";
        refStatus.Message = "멈춤 — 직접 멈췄다";
        refStatus.Detail = "";
        refStatus.Updated = DateTime.Now.ToString("HH:mm:ss");
        WriteStatus(refStatus);
        return "";
    }

    // ───────────── 설치 확인 ─────────────

    public static string FindTool(string _strExe, params string[] _arrKnown)
    {
        for (int i = 0; i < _arrKnown.Length; ++i)
        {
            string strKnown = Environment.ExpandEnvironmentVariables(_arrKnown[i]);
            if (File.Exists(strKnown) == true)
                return strKnown;
        }

        string strPath = Environment.GetEnvironmentVariable("PATH") ?? "";
        string[] arrDir = strPath.Split(Path.PathSeparator);
        for (int i = 0; i < arrDir.Length; ++i)
        {
            if (string.IsNullOrEmpty(arrDir[i]) == true)
                continue;

            try
            {
                string strCandidate = Path.Combine(arrDir[i].Trim('"'), _strExe);
                if (File.Exists(strCandidate) == true)
                    return strCandidate;
            }
            catch (ArgumentException)
            {
                // PATH 에 이상한 글자가 든 항목 — 건너뛴다
            }
        }

        return "";
    }

    public static string FindClaude()
    {
        return FindTool("claude.exe", @"%USERPROFILE%\.local\bin\claude.exe");
    }

    public static string FindGh()
    {
        return FindTool("gh.exe", @"%ProgramFiles%\GitHub CLI\gh.exe");
    }
}
