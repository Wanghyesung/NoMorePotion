using System;
using System.Collections.Generic;

/*///////////////////////////////////////////
            PerfDoctorReport
기능 : 성능 진단 한 번의 결과 — runs/perf-doctor-<stamp>.json 그대로 (HTML 보고서 · 진단 창 · 에이전트가 같은 것을 읽는다)
       요약 숫자 · 프레임별 시계열 · 상위 표 · 메모리 조사 두 장 · 진단(무엇이 문제 · 왜 · 어떻게 고치나)
 *///////////////////////////////////////////

[Serializable]
public sealed class PerfDoctorReport
{
    public string Project = "";
    public string Created = "";
    public string Mode = "";
    public string Source = "";
    public string Notes = "";
    public float TargetMs;
    public float HitchMs;
    public int Frames;
    public int WarmupFrames;
    public float Seconds;
    public string[] Categories = new string[0];
    public string HtmlPath = "";
    public bool Pass;
    public string Summary = "";
    public PerfDoctorSummary Stats = new PerfDoctorSummary();
    public PerfDoctorSeries Series = new PerfDoctorSeries();
    public List<PerfDoctorFinding> Findings = new List<PerfDoctorFinding>();
    public List<PerfDoctorCategory> CategoryAvg = new List<PerfDoctorCategory>();
    public List<PerfDoctorMarker> CpuTop = new List<PerfDoctorMarker>();
    public List<PerfDoctorGcSite> GcTop = new List<PerfDoctorGcSite>();
    public List<PerfDoctorMarker> HitchCauses = new List<PerfDoctorMarker>();
    public List<PerfDoctorGrowth> Growth = new List<PerfDoctorGrowth>();
    public List<PerfDoctorSegment> Segments = new List<PerfDoctorSegment>();
    public PerfCensus CensusStart = new PerfCensus();
    public PerfCensus CensusEnd = new PerfCensus();
    public List<PerfCensus> CensusScenes = new List<PerfCensus>();
    public List<PerfDoctorSpawn> SpawnTop = new List<PerfDoctorSpawn>();
    public PerfBotLog Bot = new PerfBotLog();
    public string BotLogPath = "";
    public PerfCaptureInfo Capture = new PerfCaptureInfo();
}

/*///////////////////////////////////////////
            PerfDoctorSummary
기능 : 한눈에 보는 숫자 (준비 구간 · 조사 프레임 뺀 것)
       ToolMsAvg · ToolGcAvgBytes = 측정 · 개발 도구(프로파일러 · 개발용 연결 표시)가 쓴 몫 — 프레임 · GC 숫자에서 이미 뺐다
       Objects* = 게임 오브젝트 수 (분석 구간의 처음 · 가운데 · 끝)
 *///////////////////////////////////////////

[Serializable]
public sealed class PerfDoctorSummary
{
    public float FrameP50Ms;
    public float FrameP95Ms;
    public float FrameP99Ms;
    public float FrameMaxMs;
    public float Fps;
    public int SlowFrames;
    public int Hitches;
    public float GcAvgBytes;
    public float GcMaxBytes;
    public float GcFramesPct;
    public int GcCollects;
    public float GcCollectMs;
    public float HeapStartMB;
    public float HeapEndMB;
    public float TotalStartMB;
    public float TotalEndMB;
    public float TextureMB;
    public float MeshMB;
    public float DrawCallsAvg;
    public float SetPassAvg;
    public float BatchesAvg;
    public float TrianglesAvg;
    public float WaitAvgMs;
    public float ToolMsAvg;
    public float ToolGcAvgBytes;
    public int ObjectsStart;
    public int ObjectsMid;
    public int ObjectsEnd;
    public int Critical;
    public int Warning;
    public int Info;
}

/*///////////////////////////////////////////
            PerfDoctorSeries
기능 : 프레임별 시계열 — 준비 구간 포함 (WarmupFrames 앞은 그래프에서 흐리게)
       Cat 은 프레임 × 범주 (Categories 순서), Top 은 프레임 × 3 (Names 의 번호 · 자기 시간 ms)
 *///////////////////////////////////////////

[Serializable]
public sealed class PerfDoctorSeries
{
    public float[] FrameMs = new float[0];
    public float[] Cat = new float[0];
    public float[] GcKB = new float[0];
    public float[] HeapMB = new float[0];
    public float[] TotalMB = new float[0];
    public float[] TextureMB = new float[0];
    public float[] MeshMB = new float[0];
    public float[] DrawCalls = new float[0];
    public float[] GameObjects = new float[0];
    public int[] Collects = new int[0];
    public int[] Excluded = new int[0];
    public string[] Names = new string[0];
    public int[] TopName = new int[0];
    public float[] TopMs = new float[0];
    public int[] MarkFrames = new int[0];
    public string[] MarkLabels = new string[0];
}

/*///////////////////////////////////////////
            PerfDoctorCategory
기능 : 범주 하나의 프레임당 평균 (스크립트 · 렌더링 · 물리 …)
 *///////////////////////////////////////////

[Serializable]
public sealed class PerfDoctorCategory
{
    public string Name;
    public float AvgMs;
    public float Share;
}

/*///////////////////////////////////////////
            PerfDoctorMarker
기능 : 프로파일러 마커 하나 — 자기 시간(자식 뺀 시간) 기준
 *///////////////////////////////////////////

[Serializable]
public sealed class PerfDoctorMarker
{
    public string Name;
    public string Category;
    public float AvgMs;
    public float MaxMs;
    public float CallsPerFrame;
    public float FramesPct;
    public int HitchCount;
    public string Owner = "";
    public string Script = "";
    public int Line;
}

/*///////////////////////////////////////////
            PerfDoctorGcSite
기능 : GC 할당 한 곳 — Owner(가장 가까운 스크립트 마커) › Parent(바로 위 마커)
       Exact 면 콜스택으로 찾은 실제 줄, 아니면 Script/Line 은 정적 검사로 고른 의심 줄
       Code = 그 줄의 코드 · Why = 걸린 규칙 · Fix = 고치는 법
 *///////////////////////////////////////////

[Serializable]
public sealed class PerfDoctorGcSite
{
    public string Owner;
    public string Parent;
    public float AvgBytes;
    public float MaxBytes;
    public float CallsPerFrame;
    public float FramesPct;
    public bool Exact;
    public string Script = "";
    public int Line;
    public string Code = "";
    public string Why = "";
    public string Fix = "";
}

/*///////////////////////////////////////////
            PerfDoctorGrowth
기능 : 시작 → 끝 사이에 수가 늘어난 오브젝트 이름 하나
 *///////////////////////////////////////////

[Serializable]
public sealed class PerfDoctorGrowth
{
    public string Name;
    public int Start;
    public int End;
}

/*///////////////////////////////////////////
            PerfDoctorFinding
기능 : 진단 한 줄 — 무엇이 문제(Title) · 근거(Evidence) · 원인(Cause) · 개선 방향(Fix, 줄바꿈으로 단계) · 바로 가기(Links)
       Severity: critical | warning | info | good
 *///////////////////////////////////////////

[Serializable]
public sealed class PerfDoctorFinding
{
    public string Severity;
    public string Area;
    public string Title;
    public string Evidence;
    public string Cause;
    public string Fix;
    public float Impact;
    public List<PerfDoctorLink> Links = new List<PerfDoctorLink>();
}

/*///////////////////////////////////////////
            PerfDoctorLink
기능 : 진단에서 바로 여는 곳 — 스크립트 줄 또는 에셋 (경로는 unity/ 기준 Assets/…)
 *///////////////////////////////////////////

[Serializable]
public sealed class PerfDoctorLink
{
    public string Label;
    public string Path;
    public int Line;
    public string Code;
}

/*///////////////////////////////////////////
            PerfDoctorSegment
기능 : 구간 하나 — 기록 중에 적은 이름("포션" · "보스전")부터 다음 이름 앞까지 (준비 · 조사 프레임은 뺀다)
       StartFrame · EndFrame 은 Series 의 프레임 번호 (둘 다 포함) · 같은 이름을 여러 번 적으면 구간도 여러 개
       Top* = 그 구간에서 프레임마다 가장 비싼 마커 셋을 모아 평균 낸 상위
 *///////////////////////////////////////////

[Serializable]
public sealed class PerfDoctorSegment
{
    public string Label = "";
    public int StartFrame;
    public int EndFrame;
    public int Times = 1;
    public int Frames;
    public float Seconds;
    public float AvgMs;
    public float P50Ms;
    public float P95Ms;
    public float P99Ms;
    public float MaxMs;
    public float Fps;
    public int SlowFrames;
    public int Hitches;
    public float GcAvgBytes;
    public float GcMaxBytes;
    public int GcCollects;
    public float DrawCallsAvg;
    public float[] CatAvgMs = new float[0];
    public string[] TopNames = new string[0];
    public float[] TopAvgMs = new float[0];
}

/*///////////////////////////////////////////
            PerfDoctorSpawn
기능 : 누가 Instantiate 를 불렀나 — Owner = 가장 가까운 게임 코드 마커 (WorldObjectAutoSpawner.Start() 등)
       Calls · TotalMs 는 기록 전체(준비 · 씬 로딩 포함), MaxFrameMs 는 한 프레임에 몰린 가장 큰 몫
       Script · Line · Code 는 진단이 그 메서드(와 같은 파일에서 부르는 메서드)에서 찾은 Instantiate 줄
 *///////////////////////////////////////////

[Serializable]
public sealed class PerfDoctorSpawn
{
    public string Owner = "";
    public long Calls;
    public float TotalMs;
    public float MaxFrameMs;
    public int MaxFrameCalls;
    public int Frames;
    public string Script = "";
    public int Line;
    public string Code = "";
}
