using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

/*///////////////////////////////////////////
            PerfDoctorEnv  (단독판)
기능 : 성능 진단이 프로젝트마다 달라지는 것만 모은 곳 — 경로 · 개발 빌드 · 플레이 인자 · 작업 실행 · 메뉴 · 목표 프레임
       단독판: 스튜디오 공통 코드 없이 돈다. 결과 Logs/PerfDoctor · 빌드 Builds/PerfDoctor (둘 다 .gitignore 안)
       봇이 없다 — 빌드 진단은 뜬 게임 창에서 사람이 플레이하고, 준비 뒤 N 초가 지나면 게임이 스스로 닫힌다(-doctorSeconds)
       나머지 파일(StudioPerf* · PerfDoctorReport*)은 GameStudio templates/unity-studio 의 것과 같다 — 고칠 때는 거기서 고쳐 복사한다
 *///////////////////////////////////////////

public static class PerfDoctorEnv
{
    public const string TOOL_FOLDER = "/PerfDoctor/";
    public const string BUILD_MODE_LABEL = "빌드로 정확하게 (직접 플레이)";
    public const string TIMEOUT_HINT = "게임 창이 떴는지 · 시작 화면(로그인 · 로딩)에서 멈추지 않았는지 player.log 확인";
    private const string EXE_NAME = "Game.exe";
    private const string PREF_TARGET_FPS = "PerfDoctor.TargetFps";
    private const int DEFAULT_TARGET_FPS = 60;

    private static bool m_bBusy = false;

    // 에이전트 · 요청 파일로 돌릴 때는 끝나고 브라우저 · 창을 띄우지 않는다
    public static bool Quiet = false;

    public static bool HasBot => false;
    public static string ProjectDir => Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
    public static string ProjectName => Path.GetFileName(ProjectDir);
    // 하위 세션(작업 사본 Unity)은 -doctorOut <메인 프로젝트의 Logs/PerfDoctor> 로 결과를 메인 쪽에 쓴다
    public const string ARG_OUT = "-doctorOut";
    private static string m_strReportDir = null;

    public static string ReportDir
    {
        get
        {
            if (m_strReportDir == null)
            {
                string strOut = StudioPerfBot.ReadArg(Environment.GetCommandLineArgs(), ARG_OUT);
                m_strReportDir = strOut.Length > 0 ? Path.GetFullPath(strOut) : Path.Combine(ProjectDir, "Logs", "PerfDoctor");
            }

            return m_strReportDir;
        }
    }
    public static string BuildDir => Path.Combine(ProjectDir, "Builds", "PerfDoctor");

    [MenuItem("Tools/성능 진단 창", false, 2000)]
    private static void OpenWindow()
    {
        StudioPerfDoctorWindow.Open();
    }

    // 진단이 끝나면 HTML 보고서 페이지만 브라우저로 연다 — 실패해서 페이지가 없으면 창에 이유를 보인다
    public static void ShowResult(string _strJsonPath)
    {
        string strHtml = Path.ChangeExtension(_strJsonPath, ".html");
        if (File.Exists(strHtml) == true)
        {
            EditorUtility.OpenWithDefaultApp(strHtml);
            return;
        }

        StudioPerfDoctorWindow.ShowReport(_strJsonPath);
    }

    public static string Stamp()
    {
        return DateTime.Now.ToString("yyyyMMdd-HHmmss");
    }

    public static string Relative(string _strPath)
    {
        string strFull = Path.GetFullPath(_strPath);
        string strRoot = ProjectDir + Path.DirectorySeparatorChar;
        if (strFull.StartsWith(strRoot, StringComparison.OrdinalIgnoreCase) == true)
            strFull = strFull.Substring(strRoot.Length);

        return strFull.Replace('\\', '/');
    }

    public static void Write(string _strPath, string _strText)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_strPath));
        File.WriteAllText(_strPath, _strText, new UTF8Encoding(false));
    }

    // 목표 프레임 — EditorPrefs PerfDoctor.TargetFps (없으면 60fps)
    public static float TargetMs()
    {
        return 1000.0f / Mathf.Max(1, EditorPrefs.GetInt(PREF_TARGET_FPS, DEFAULT_TARGET_FPS));
    }

    // Builds/PerfDoctor 에 Development 빌드 — 빈 문자열이면 성공
    // 지금 빌드 대상이 PC 가 아니면 하지 않는다: 대상을 바꾸면 프로젝트 전체를 다시 임포트한다
    public static string Build(out string _strExe)
    {
        _strExe = Path.Combine(BuildDir, EXE_NAME);
        BuildTarget eTarget = EditorUserBuildSettings.activeBuildTarget;
        if (eTarget != BuildTarget.StandaloneWindows64 && eTarget != BuildTarget.StandaloneWindows)
            return $"지금 빌드 대상이 {eTarget} 이다 — '에디터에서 바로' 로 재거나, Build Profiles 에서 Windows 로 바꾼 뒤 다시";

        List<string> listScene = new List<string>();
        EditorBuildSettingsScene[] arrScene = EditorBuildSettings.scenes;
        for (int i = 0; i < arrScene.Length; ++i)
        {
            if (arrScene[i].enabled == true)
                listScene.Add(arrScene[i].path);
        }

        if (listScene.Count == 0)
            return "Build Settings 에 켜진 씬이 없다";

        Directory.CreateDirectory(BuildDir);
        BuildPlayerOptions tOptions = new BuildPlayerOptions
        {
            scenes = listScene.ToArray(),
            locationPathName = _strExe,
            target = eTarget,
            options = BuildOptions.Development,
        };

        BuildReport refReport = BuildPipeline.BuildPlayer(tOptions);
        if (refReport.summary.result != BuildResult.Succeeded)
            return $"{refReport.summary.result} — 오류 {refReport.summary.totalErrors}개 (Console 확인)";

        return "";
    }

    // 봇이 없으니 캡처가 준비 뒤 N 초에 게임을 닫는다
    public static string PlayerArgs(int _iSeconds, string _strProfileDir)
    {
        return $"{StudioPerfCapture.ARG_SECONDS} {_iSeconds}";
    }

    // 버튼을 누른 그 GUI 이벤트가 끝난 뒤 바로 돈다 (빌드 · 플레이 동안 에디터는 멈춘다)
    public static bool Queue(Func<PerfDoctorResult> _funcWork)
    {
        if (m_bBusy == true)
            return false;

        m_bBusy = true;
        EditorApplication.delayCall += () =>
        {
            try
            {
                _funcWork();
            }
            finally
            {
                m_bBusy = false;
            }
        };

        return true;
    }

    public static bool IsBusy()
    {
        return m_bBusy;
    }
}
