using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using UnityEditor;
using UnityEditor.Profiling;
using UnityEditorInternal;
using UnityEngine;
using Debug = UnityEngine.Debug;

/*///////////////////////////////////////////
            PerfDoctorResult
기능 : 진단 한 번의 결과 한 줄 — 통과(문제 0) · 요약 · 보고서 경로
 *///////////////////////////////////////////

public sealed class PerfDoctorResult
{
    public string ReportPath = "";
    public bool Pass;
    public string Summary = "";
    public string Output = "";
}

/*///////////////////////////////////////////
            StudioPerfDoctor
기능 : 성능 진단 — 버튼 하나로 "어디서 프레임 · GC · 메모리를 먹고, 왜, 어떻게 고치나" 를 그래프와 함께
       빌드(정확): 개발 빌드 → 플레이어를 -studioDoctor 로 실행(플레이 · 프로파일러 기록 · 메모리 조사)
                   → 기록(.raw)을 에디터 프로파일러로 읽어 StudioPerfAnalyzer → StudioPerfRules → 보고서
       에디터(바로): StudioPerfLive 가 Play 모드에서 기록한 프레임을 같은 분석에 넣는다
       결과: perf-doctor-<stamp>.json + .html (그래프) — 진단 창이 같은 JSON 을 그린다
       프로젝트마다 다른 것(경로 · 빌드 · 봇 · 작업 큐 · 메뉴)은 PerfDoctorEnv 한 파일에만 있다 — 이 파일은 어디서나 같다
 *///////////////////////////////////////////

public static class StudioPerfDoctor
{
    public const int DEFAULT_SECONDS = 20;
    public const int MAX_SECONDS = 600;
    public const int MIN_MINUTES = 1;
    public const int MAX_MINUTES = 10;
    public const string REPORT_PREFIX = "perf-doctor-";
    private const string PROFILE_DIR = "doctor";
    private const float WARMUP_SECONDS = 2.0f;
    private const int EXTRA_WAIT_MS = 4 * 60 * 1000;
    private const int POLL_MS = 500;
    private const int QUIT_GRACE_MS = 15 * 1000;
    private const string TEMPLATE_NAME = "PerfDoctorReport";
    private const string DATA_TOKEN = "/*__PERF_DATA__*/null";
    private const HierarchyFrameDataView.ViewModes VIEW_MODE = HierarchyFrameDataView.ViewModes.MergeSamplesWithTheSameName | HierarchyFrameDataView.ViewModes.HideEditorOnlySamples;

    // ───────────── 빌드로 정확하게 ─────────────

    // 플레이: 직접(사람) 또는 시나리오(StudioPerfBot 이 JSON 대로 플레이). 시나리오 · 봇 기록 · 목록은 Logs/PerfDoctor/scenario/
    public enum ePlay
    {
        Human,
        Scenario,
    }

    public const string SCENARIO_PREFIX = "scenario-";
    public const int SCENARIO_MAX_SECONDS = 1200;

    public static string ScenarioDir => Path.Combine(PerfDoctorEnv.ReportDir, "scenario");
    public static string CatalogPath => Path.Combine(ScenarioDir, "catalog.json");

    public static string LatestScenario()
    {
        if (Directory.Exists(ScenarioDir) == false)
            return "";

        string[] arrFile = Directory.GetFiles(ScenarioDir, SCENARIO_PREFIX + "*.json");
        List<string> listScenario = new List<string>();
        for (int i = 0; i < arrFile.Length; ++i)
        {
            if (arrFile[i].EndsWith(BOT_LOG_SUFFIX, StringComparison.Ordinal) == false)
                listScenario.Add(arrFile[i]);
        }

        listScenario.Sort(StringComparer.Ordinal);
        return listScenario.Count > 0 ? listScenario[listScenario.Count - 1] : "";
    }

    public const string BOT_LOG_SUFFIX = ".botlog.json";

    public static string BotLogPath(string _strScenario)
    {
        return Path.ChangeExtension(_strScenario, null) + BOT_LOG_SUFFIX;
    }

    public static PerfDoctorResult RunBuild(int _iSeconds, bool _bCallstacks)
    {
        return RunBuild(_iSeconds, _bCallstacks, ePlay.Human, "");
    }

    public static PerfDoctorResult RunBuild(int _iSeconds, bool _bCallstacks, ePlay _ePlay, string _strScenario)
    {
        int iSeconds = Mathf.Clamp(_iSeconds, 8, 600);
        string strPlayArgs = "";
        string strPlayNote = PerfDoctorEnv.HasBot == true ? "봇" : "직접";
        string strBotLog = "";
        PerfBotScenario refScenario = null;
        if (_ePlay == ePlay.Scenario)
        {
            string strScenario = string.IsNullOrEmpty(_strScenario) == false ? _strScenario : LatestScenario();
            refScenario = File.Exists(strScenario) == true ? ReadJson<PerfBotScenario>(strScenario) : null;
            if (refScenario == null)
                return Fail(ReportPath(PerfDoctorEnv.Stamp()), $"시나리오가 없다 — {PerfDoctorEnv.Relative(ScenarioDir)} 에 scenario-*.json 이 필요하다 (진단 창 '테스트 시작' 이 만든다)");

            // 봇이 다 끝나면 게임을 스스로 닫는다 — 측정 초는 넉넉한 안전선
            iSeconds = SCENARIO_MAX_SECONDS;
            strBotLog = BotLogPath(strScenario);
            if (File.Exists(strBotLog) == true)
                File.Delete(strBotLog);

            strPlayArgs = $" {StudioPerfBot.ARG_SCENARIO} \"{strScenario}\" {StudioPerfBot.ARG_LOG} \"{strBotLog}\" {StudioPerfBot.ARG_CATALOG} \"{CatalogPath}\"";
            strPlayNote = $"봇 시나리오 '{refScenario.Title}'";
        }

        string strStamp = PerfDoctorEnv.Stamp();
        string strOut = ReportPath(strStamp);

        // 1. Development 빌드 — 프로파일러 기록은 개발 빌드에서만 된다
        Progress("개발 빌드 중…", 0.1f);
        string strBuildError = PerfDoctorEnv.Build(out string strExe);
        if (strBuildError.Length > 0)
            return Fail(strOut, $"진단 빌드 실패 — {strBuildError}");

        // 2. 플레이어: StudioPerfCapture 가 프로파일러 기록 · 메모리 조사 (플레이 · 종료는 PerfDoctorEnv.PlayerArgs 가 정한다 — 봇 또는 사람)
        string strProfileDir = Path.Combine(PerfDoctorEnv.BuildDir, PROFILE_DIR);
        if (Directory.Exists(strProfileDir) == true)
            Directory.Delete(strProfileDir, true);

        Directory.CreateDirectory(strProfileDir);
        string strError = RunPlayer(strExe, strProfileDir, iSeconds, _bCallstacks, strPlayArgs);
        if (strError.Length > 0)
            return Fail(strOut, strError);

        // 3. 기록 읽기 → 분석 → 진단 → 보고서
        Progress("기록 분석 중…", 0.55f);
        PerfDoctorReport refReport = NewReport("build", $"{PerfDoctorEnv.Relative(PerfDoctorEnv.BuildDir)} · {strPlayNote} 플레이");
        refReport.Capture = ReadJson<PerfCaptureInfo>(Path.Combine(strProfileDir, StudioPerfCapture.INFO_FILE)) ?? new PerfCaptureInfo();
        refReport.CensusStart = ReadJson<PerfCensus>(Path.Combine(strProfileDir, StudioPerfCapture.CENSUS_START)) ?? new PerfCensus();
        refReport.CensusEnd = ReadJson<PerfCensus>(Path.Combine(strProfileDir, StudioPerfCapture.CENSUS_END)) ?? new PerfCensus();
        string[] arrScene = Directory.GetFiles(strProfileDir, StudioPerfCapture.CENSUS_SCENE_PREFIX + "*.json");
        Array.Sort(arrScene, StringComparer.Ordinal);
        for (int i = 0; i < arrScene.Length; ++i)
        {
            PerfCensus refScene = ReadJson<PerfCensus>(arrScene[i]);
            if (refScene != null)
                refReport.CensusScenes.Add(refScene);
        }

        if (strBotLog.Length > 0)
        {
            refReport.Bot = ReadJson<PerfBotLog>(strBotLog) ?? new PerfBotLog { Title = refScenario.Title, Instruction = refScenario.Instruction };
            refReport.BotLogPath = PerfDoctorEnv.Relative(strBotLog);
            if (refReport.Bot.Finished == false)
                refReport.Notes += (refReport.Notes.Length > 0 ? "\n" : "") + "봇이 시나리오를 끝내지 못하고 게임이 닫혔다 — 봇 기록의 마지막 단계를 본다";
        }
        if (refReport.Capture.Callstacks == true)
            refReport.Notes = "GC 할당 콜스택을 기록했다 — 할당이 많은 곳은 실제보다 조금 느리게 잡힌다";

        StudioPerfAnalyzer refAnalyzer = new StudioPerfAnalyzer(PerfDoctorEnv.TargetMs(), WARMUP_SECONDS, refReport.Capture.Callstacks);
        refAnalyzer.UseCensusWarmup();
        string[] arrChunk = Directory.GetFiles(strProfileDir, StudioPerfCapture.CHUNK_PREFIX + "*" + StudioPerfCapture.CHUNK_EXT);
        Array.Sort(arrChunk, StringComparer.Ordinal);
        if (arrChunk.Length == 0)
            return Fail(strOut, $"프로파일러 기록이 없다 — {PerfDoctorEnv.Relative(Path.Combine(strProfileDir, "player.log"))} 확인 (Development 빌드인지)");

        try
        {
            for (int i = 0; i < arrChunk.Length; ++i)
            {
                Progress($"기록 읽는 중 {i + 1}/{arrChunk.Length}", 0.6f + 0.35f * i / arrChunk.Length);
                ProfilerDriver.ClearAllFrames();
                if (ProfilerDriver.LoadProfile(arrChunk[i], false) == false)
                    continue;

                AddFrames(refAnalyzer, ProfilerDriver.firstFrameIndex, ProfilerDriver.lastFrameIndex);
            }
        }
        finally
        {
            ClearProgress();
        }

        if (refAnalyzer.AnalyzedCount == 0)
            return Fail(strOut, $"분석할 프레임이 없다 (기록 {refAnalyzer.FrameCount} 프레임 · 준비 {WARMUP_SECONDS}초) — 측정 초를 늘린다");

        return Finish(refReport, refAnalyzer, strStamp);
    }

    private static string RunPlayer(string _strExe, string _strProfileDir, int _iSeconds, bool _bCallstacks, string _strPlayArgs)
    {
        string strArgs = $"{PerfDoctorEnv.PlayerArgs(_iSeconds, _strProfileDir)} {StudioPerfCapture.ARG_DIR} \"{_strProfileDir}\" {StudioPerfCapture.ARG_WARMUP} {WARMUP_SECONDS.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            + $" -screen-fullscreen 0 -screen-width {PlayerSettings.defaultScreenWidth} -screen-height {PlayerSettings.defaultScreenHeight} -logFile \"{Path.Combine(_strProfileDir, "player.log")}\"";
        if (_bCallstacks == true)
            strArgs += " " + StudioPerfCapture.ARG_CALLSTACKS;

        strArgs += _strPlayArgs;

        string strPlaying = _strPlayArgs.Contains(StudioPerfBot.ARG_SCENARIO) == true ? "봇이 게임을 플레이하며 기록 중…" : $"게임 창에서 {_iSeconds / 60}분 {_iSeconds % 60}초 동안 직접 플레이한다 — 끝나면 저절로 닫힌다";
        Progress(strPlaying, 0.4f);
        string strInfo = Path.Combine(_strProfileDir, StudioPerfCapture.INFO_FILE);
        using (Process refProcess = Process.Start(new ProcessStartInfo(_strExe, strArgs) { UseShellExecute = false }))
        {
            // 프로파일러 기록(콜스택 포함)을 켠 플레이어는 PlayerConnection::Cleanup 뒤 종료가 멈추는 일이 있다 (GS-001 실측)
            // capture.json 은 기록을 모두 닫은 뒤 쓰므로, 그게 생기고 QUIT_GRACE_MS 안에 안 끝나면 꺼도 잃는 것이 없다
            Stopwatch refClock = Stopwatch.StartNew();
            long lDoneAt = -1;
            while (refProcess.WaitForExit(POLL_MS) == false)
            {
                if (lDoneAt < 0 && File.Exists(strInfo) == true)
                    lDoneAt = refClock.ElapsedMilliseconds;

                bool bLingering = lDoneAt >= 0 && refClock.ElapsedMilliseconds - lDoneAt > QUIT_GRACE_MS;
                bool bTimeout = refClock.ElapsedMilliseconds > _iSeconds * 1000L + EXTRA_WAIT_MS;
                if (bLingering == false && bTimeout == false)
                    continue;

                refProcess.Kill();
                refProcess.WaitForExit(POLL_MS);
                if (bLingering == true)
                    break;

                ClearProgress();
                return $"시간 초과 — {PerfDoctorEnv.TIMEOUT_HINT}";
            }
        }

        if (File.Exists(strInfo) == false)
        {
            ClearProgress();
            return $"플레이어가 기록을 마치지 못했다 — {PerfDoctorEnv.Relative(Path.Combine(_strProfileDir, "player.log"))} 확인";
        }

        return "";
    }

    // ───────────── 공통: 프레임 넣기 · 보고서 마무리 ─────────────

    public static void AddFrames(StudioPerfAnalyzer _refAnalyzer, int _iFirst, int _iLast)
    {
        for (int f = _iFirst; f <= _iLast; ++f)
        {
            using (HierarchyFrameDataView refView = ProfilerDriver.GetHierarchyFrameDataView(f, 0, VIEW_MODE, HierarchyFrameDataView.columnDontSort, false))
            {
                if (refView == null || refView.valid == false)
                    continue;

                _refAnalyzer.AddFrame(refView);
            }
        }
    }

    public static PerfDoctorReport NewReport(string _strMode, string _strSource)
    {
        return new PerfDoctorReport
        {
            Project = PerfDoctorEnv.ProjectName,
            Created = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
            Mode = _strMode,
            Source = _strSource,
        };
    }

    public static PerfDoctorResult Finish(PerfDoctorReport _refReport, StudioPerfAnalyzer _refAnalyzer, string _strStamp)
    {
        _refAnalyzer.Fill(_refReport);
        StudioPerfRules.Diagnose(_refReport, _refAnalyzer);

        PerfDoctorSummary refSum = _refReport.Stats;
        string strFirst = _refReport.Findings.Count > 0 ? _refReport.Findings[0].Title : "";
        string strSummary = $"문제 {refSum.Critical} · 주의 {refSum.Warning} · 참고 {refSum.Info} — p95 {StudioPerfRules.Ms(refSum.FrameP95Ms)} · GC {StudioPerfRules.Bytes(refSum.GcAvgBytes)}/프레임 · 끊김 {refSum.Hitches}번 · 1순위: {strFirst}";
        if (_refReport.Segments.Count > 0)
            strSummary += $" · 구간 {_refReport.Segments.Count}개 (가장 느린 곳: {SlowestSegment(_refReport)})";

        _refReport.Pass = refSum.Critical == 0;
        _refReport.Summary = strSummary;

        // Pass · Summary 를 넣은 뒤에 쓴다 — tools/unity.ps1 이 이 파일의 pass · summary 를 읽는다
        string strOut = ReportPath(_strStamp);
        string strHtml = Path.ChangeExtension(strOut, ".html");
        _refReport.HtmlPath = PerfDoctorEnv.Relative(strHtml);
        string strJson = JsonUtility.ToJson(_refReport);
        PerfDoctorEnv.Write(strOut, strJson);
        WriteHtml(strHtml, strJson);
        Debug.Log($"[성능 진단] {strSummary}\n  → {PerfDoctorEnv.Relative(strOut)}\n  → {_refReport.HtmlPath}{SegmentLines(_refReport)}");

        if (Application.isBatchMode == false && PerfDoctorEnv.Quiet == false)
            PerfDoctorEnv.ShowResult(strOut);

        return new PerfDoctorResult { Pass = refSum.Critical == 0, Summary = strSummary, Output = PerfDoctorEnv.Relative(strOut), ReportPath = strOut };
    }

    // p95 가 가장 높은 구간 — 요약 한 줄에 넣는다
    private static string SlowestSegment(PerfDoctorReport _refReport)
    {
        PerfDoctorSegment refWorst = null;
        for (int i = 0; i < _refReport.Segments.Count; ++i)
        {
            if (refWorst == null || _refReport.Segments[i].P95Ms > refWorst.P95Ms)
                refWorst = _refReport.Segments[i];
        }

        return refWorst == null ? "" : $"'{refWorst.Label}' p95 {StudioPerfRules.Ms(refWorst.P95Ms)}";
    }

    // Console · Editor.log 에도 구간 표를 남긴다 — 보고서를 안 열어도 구간별 숫자가 보인다
    private static string SegmentLines(PerfDoctorReport _refReport)
    {
        if (_refReport.Segments.Count == 0)
            return "";

        System.Text.StringBuilder refText = new System.Text.StringBuilder();
        for (int i = 0; i < _refReport.Segments.Count; ++i)
        {
            PerfDoctorSegment refSeg = _refReport.Segments[i];
            string strTop = refSeg.TopNames.Length > 0 ? $" · 1순위 {refSeg.TopNames[0]} {StudioPerfRules.Ms(refSeg.TopAvgMs[0])}" : "";
            refText.Append($"\n  구간 '{refSeg.Label}' {refSeg.Seconds:F1}초 — p50 {StudioPerfRules.Ms(refSeg.P50Ms)} · p95 {StudioPerfRules.Ms(refSeg.P95Ms)} · 최대 {StudioPerfRules.Ms(refSeg.MaxMs)} · 끊김 {refSeg.Hitches}번 · GC {StudioPerfRules.Bytes(refSeg.GcAvgBytes)}/프레임{strTop}");
        }

        return refText.ToString();
    }

    // HTML 틀(PerfDoctorReport.html)에 JSON 을 끼워 한 파일로 — 인터넷 없이 열린다
    private static void WriteHtml(string _strPath, string _strJson)
    {
        string strTemplate = FindTemplate();
        if (strTemplate.Length == 0)
        {
            Debug.LogWarning("[성능 진단] HTML 틀(PerfDoctorReport.html)을 못 찾아 JSON 만 썼다");
            return;
        }

        string strSafe = _strJson.Replace("</", "<\\/");
        PerfDoctorEnv.Write(_strPath, strTemplate.Replace(DATA_TOKEN, strSafe));
    }

    private static string FindTemplate()
    {
        string[] arrGuid = AssetDatabase.FindAssets(TEMPLATE_NAME, new[] { "Assets" });
        for (int i = 0; i < arrGuid.Length; ++i)
        {
            string strPath = AssetDatabase.GUIDToAssetPath(arrGuid[i]);
            if (strPath.EndsWith(TEMPLATE_NAME + ".html", StringComparison.Ordinal) == true)
                return File.ReadAllText(Path.GetFullPath(Path.Combine(Application.dataPath, "..", strPath)));
        }

        return "";
    }

    public static string ReportPath(string _strStamp)
    {
        return Path.Combine(PerfDoctorEnv.ReportDir, $"{REPORT_PREFIX}{_strStamp}.json");
    }

    public static string LatestReport()
    {
        if (Directory.Exists(PerfDoctorEnv.ReportDir) == false)
            return "";

        string[] arrFile = Directory.GetFiles(PerfDoctorEnv.ReportDir, REPORT_PREFIX + "*.json");
        if (arrFile.Length == 0)
            return "";

        Array.Sort(arrFile, StringComparer.Ordinal);
        return arrFile[arrFile.Length - 1];
    }

    // 에디터 Profiler 의 기록 칸 (기본 300) — 에디터 바로 진단이 2000 프레임까지 담게
    public static void TrySetHistory(int _iFrames)
    {
        MethodInfo refMethod = typeof(ProfilerDriver).GetMethod("SetMaxFrameHistoryLength", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        if (refMethod == null)
            return;

        try
        {
            refMethod.Invoke(null, new object[] { _iFrames });
        }
        catch (Exception)
        {
            // 못 늘리면 마지막 300 프레임만 분석한다 (보고서에 프레임 수가 나온다)
        }
    }

    private static T ReadJson<T>(string _strPath) where T : class
    {
        if (File.Exists(_strPath) == false)
            return null;

        try
        {
            return JsonUtility.FromJson<T>(File.ReadAllText(_strPath));
        }
        catch (Exception)
        {
            return null;
        }
    }

    // 실패도 같은 모양의 보고서로 남긴다 — 진단 창 · CLI 가 Summary 로 이유를 보인다
    private static PerfDoctorResult Fail(string _strOut, string _strSummary)
    {
        ClearProgress();
        PerfDoctorReport refReport = NewReport("build", "");
        refReport.Pass = false;
        refReport.Summary = _strSummary;
        PerfDoctorEnv.Write(_strOut, JsonUtility.ToJson(refReport));
        Debug.LogError($"[성능 진단] {_strSummary}");
        if (Application.isBatchMode == false && PerfDoctorEnv.Quiet == false)
            PerfDoctorEnv.ShowResult(_strOut);

        return new PerfDoctorResult { Pass = false, Summary = _strSummary, Output = PerfDoctorEnv.Relative(_strOut), ReportPath = _strOut };
    }

    // 배치 모드(하위 세션)에서는 로그에 한 줄 — perf-agent.ps1 이 읽어 진단 창에 '지금 하는 일' 로 보인다
    public const string PROGRESS_TAG = "[성능 진단 진행] ";
    private static string m_strLastProgress = "";

    private static void Progress(string _strText, float _fValue)
    {
        if (Application.isBatchMode == false)
        {
            EditorUtility.DisplayProgressBar("성능 진단", _strText, _fValue);
            return;
        }

        if (_strText == m_strLastProgress)
            return;

        m_strLastProgress = _strText;
        Debug.Log(PROGRESS_TAG + _strText);
    }

    private static void ClearProgress()
    {
        if (Application.isBatchMode == false)
            EditorUtility.ClearProgressBar();
    }
}
