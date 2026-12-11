<#
    perf-agent.ps1 — NoMorePotion 성능 진단 에이전트 (Unity 진단 창 버튼 · 작업 스케줄러가 부른다)

    -Mode play     -InstructionFile <txt>           말로 시킨 플레이("포션 여러 개 던져 보고 보스전 하고 일부러 죽어 봐") → Claude 가 봇 시나리오(JSON)를 쓴다
                                                    → 개발 빌드에서 봇이 그대로 플레이하며 진단 → Claude 가 한 일 · 숫자 · 문제를 play-<stamp>.md 로 보고
    -Mode analyze  -Report <perf-doctor-*.json>     보고서 + 코드를 Claude 가 읽고 심화 분석(번호 목록)을 Logs/PerfDoctor/agent/analysis-<stamp>.md 로
    -Mode fix      -Analysis <md> [-Items "1,3"]    새 브랜치 perf/<stamp> (origin/feat/wang/tool 에서) → 고치기 전 재진단 → Claude 가 코드 수정
                                                    → 고친 뒤 재진단 → 커밋 · 푸시 → PR(feat/wang/tool) 에 전 · 후 숫자 → 원래 브랜치로
    -Mode watch                                     라벨 perf-doctor 인 열린 PR 의 새 댓글(저장소 주인 것만) → 같은 브랜치에서 반영 → 재진단 → 답 댓글
    -Mode nightly                                   마지막 시나리오로 봇이 플레이 · 진단 → 심화 분석 (코드는 안 바꾼다)
    -Mode schedule                                  매일 03:10 nightly 를 Windows 작업 스케줄러에 등록
    -Mode check                                     설치 확인만

    재진단: 마지막 시나리오(Logs/PerfDoctor/scenario/scenario-*.json)를 봇이 다시 플레이한다.
            Unity 가 열려 있으면 Logs/PerfDoctor/requests/<id>.request.json 을 두고 Unity 가 돌린 결과(<id>.done.json)를 기다린다.
            닫혀 있으면 Unity.exe -batchmode -executeMethod StudioPerfAgentBridge.Cli 로 직접 돌린다.
    안전: 댓글은 저장소 주인(gh 로그인 계정)이 쓴 것만 읽는다. 에이전트가 쓴 댓글은 표시(<!-- perf-doctor -->)로 건너뛴다.
          Claude 에게는 파일 읽기 · 고치기 · git diff/status 만 허락한다 — 커밋 · 푸시 · PR 은 이 스크립트가 한다.
#>
param(
    [string]$Mode = "check",
    [string]$Report = "",
    [string]$Analysis = "",
    [string]$Items = "",
    [string]$InstructionFile = ""
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$OutputEncoding = [System.Text.Encoding]::UTF8

$Root = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
Set-Location $Root
$BaseBranch = "feat/wang/tool"
$Label = "perf-doctor"
$Marker = "<!-- perf-doctor -->"
$ReportDir = Join-Path $Root "Logs\PerfDoctor"
$AgentDir = Join-Path $ReportDir "agent"
$RequestDir = Join-Path $ReportDir "requests"
$PromptDir = Join-Path $PSScriptRoot "prompts"
$ScenarioDir = Join-Path $ReportDir "scenario"
$StatusFile = Join-Path $AgentDir "status.json"
$StateFile = Join-Path $AgentDir "state.json"
$Stamp = Get-Date -Format "yyyyMMdd-HHmmss"
$LogFile = Join-Path $AgentDir "$Mode-$Stamp.log"
$RerunTimeoutMinutes = 40
New-Item -ItemType Directory -Force $AgentDir, $RequestDir, $ScenarioDir | Out-Null

# ───────────── 공통 ─────────────

function Write-Log([string]$Text) {
    $line = "[{0}] {1}" -f (Get-Date -Format "HH:mm:ss"), $Text
    Add-Content -Path $LogFile -Value $line -Encoding UTF8
}

$script:StatusMessage = ""
$script:StatusSince = Get-Date
function Set-Status([string]$State, [string]$Message, [string]$Output = "", [string]$PrUrl = "", [string]$Detail = "") {
    if ($Message -ne $script:StatusMessage) { $script:StatusSince = Get-Date }
    $script:StatusMessage = $Message
    $status = [ordered]@{ Mode = $Mode; State = $State; Message = $Message; Detail = $Detail; Output = $Output; PrUrl = $PrUrl; Updated = (Get-Date -Format "HH:mm:ss"); Since = $script:StatusSince.ToString("HH:mm:ss"); Pid = $PID }
    [System.IO.File]::WriteAllText($StatusFile, ($status | ConvertTo-Json), (New-Object System.Text.UTF8Encoding($false)))
    if (-not $Detail) { Write-Log "$State — $Message" }
}

# Claude 가 지금 하는 일을 한 줄로 (진단 창에 보인다)
function Get-ToolLine($Use) {
    $in = $Use.input
    $path = ""
    if ($in.file_path) { $path = Split-Path $in.file_path -Leaf }
    switch ($Use.name) {
        "Read" { return "읽는 중: $path" }
        "Grep" { return "코드 찾는 중: " + [string]$in.pattern }
        "Glob" { return "파일 찾는 중: " + [string]$in.pattern }
        "Edit" { return "고치는 중: $path" }
        "Write" { return "쓰는 중: $path" }
        "Bash" { return "명령: " + [string]$in.command }
        default { return [string]$Use.name }
    }
}

function Write-Utf8([string]$Path, [string]$Text) {
    [System.IO.File]::WriteAllText($Path, $Text, (New-Object System.Text.UTF8Encoding($false)))
}

function Find-Exe([string]$Name, [string[]]$Known) {
    foreach ($k in $Known) { $p = [Environment]::ExpandEnvironmentVariables($k); if (Test-Path $p) { return $p } }
    $cmd = Get-Command $Name -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    return ""
}

$Claude = Find-Exe "claude" @("%USERPROFILE%\.local\bin\claude.exe")
$Gh = Find-Exe "gh" @("%ProgramFiles%\GitHub CLI\gh.exe")
$Git = Find-Exe "git" @("%ProgramFiles%\Git\cmd\git.exe")

function Need-Claude { if (-not $Claude) { throw "Claude Code 가 없다 — PowerShell 에서 'irm https://claude.ai/install.ps1 | iex' 후 새 창에서 claude 로 로그인" } }
function Need-Gh { if (-not $Gh) { throw "GitHub CLI 가 없다 — 'winget install --id GitHub.cli' 후 새 창에서 'gh auth login'" } }
function Need-Git { if (-not $Git) { throw "git 이 없다 — Git for Windows 를 설치한다" } }

# PowerShell 5.1 은 Stop 상태에서 네이티브 명령의 stderr(진행 표시)를 오류로 바꾼다 — 이 안에서만 Continue
function Invoke-Git {
    $ErrorActionPreference = "Continue"
    $out = & $Git @args 2>&1
    $code = $LASTEXITCODE
    Write-Log ("git " + ($args -join " ") + " → " + $code)
    if ($code -ne 0) { throw ("git " + ($args -join " ") + " 실패: " + ($out -join " ")) }
    return $out
}

function Invoke-Gh {
    $ErrorActionPreference = "Continue"
    $out = & $Gh @args 2>&1
    $code = $LASTEXITCODE
    Write-Log ("gh " + ($args -join " ") + " → " + $code)
    if ($code -ne 0) { throw ("gh " + ($args -join " ") + " 실패: " + ($out -join " ")) }
    return $out
}

# Claude Code 한 번 — 지시는 prompts/<name>.md (시스템 프롬프트에 붙인다), 할 일은 짧은 한 줄
# 설치된 claude 가 아는 옵션만 쓴다 (버전마다 다르다)
$script:ClaudeHelp = $null
function Get-ClaudeHelp {
    if ($null -eq $script:ClaudeHelp) {
        $ErrorActionPreference = "Continue"
        $script:ClaudeHelp = ((& $Claude --help 2>&1) | Out-String)
    }
    return $script:ClaudeHelp
}

function Invoke-Claude([string]$PromptName, [string]$Task, [string]$Tools, [string]$PermissionMode) {
    Need-Claude
    $ErrorActionPreference = "Continue"
    $help = Get-ClaudeHelp
    $promptFile = Join-Path $PromptDir "$PromptName.md"
    # 옛 버전은 dontAsk 가 없다 — print 모드의 default 도 허용 안 된 도구는 물어볼 사람이 없어 거절된다
    if ($PermissionMode -eq "dontAsk" -and $help -notmatch "dontAsk") { $PermissionMode = "default" }
    $argList = @("-p", $Task, "--append-system-prompt-file", $promptFile, "--permission-mode", $PermissionMode, "--allowedTools", $Tools, "--output-format", "stream-json", "--verbose")
    if ($help -match "--permission-prompts") { $argList += @("--permission-prompts", "none") }
    Write-Log "claude $PromptName : $Task"
    $errFile = $LogFile + ".claude-stderr.txt"
    $message = $script:StatusMessage
    $steps = 0
    $json = $null
    # 한 줄씩 받아 지금 하는 일을 상태 파일에 쓴다 — 진단 창이 1초마다 보여 준다
    & $Claude @argList 2> $errFile | ForEach-Object {
        $line = [string]$_
        Add-Content -Path $LogFile -Value $line -Encoding UTF8
        $ev = $null
        try { $ev = $line | ConvertFrom-Json } catch { return }
        if ($null -eq $ev) { return }
        if ($ev.type -eq "result") { $json = $ev; return }
        if ($ev.type -eq "assistant" -and $ev.message -and $ev.message.content) {
            foreach ($c in $ev.message.content) {
                if ($c.type -eq "tool_use") {
                    $steps++
                    $detail = "[$steps] " + (Get-ToolLine $c)
                    if ($detail.Length -gt 140) { $detail = $detail.Substring(0, 140) + "…" }
                    Set-Status "running" $message "" "" $detail
                }
            }
        }
    }
    if ($null -eq $json) {
        $err = ""
        if (Test-Path $errFile) { $err = ((Get-Content $errFile | Where-Object { $_ -match "error" } | Select-Object -First 1) -as [string]) }
        if (-not $err) { $err = "응답 없음" }
        throw ("Claude Code 실행 실패: " + $err.Trim() + " — 'claude update' 로 업데이트해 보세요")
    }
    if ($json.is_error -eq $true) { throw ("Claude 실패: " + $json.result) }
    return [string]$json.result
}

# 답 끝의 ```json { ... } ``` 한 덩어리
function Get-JsonBlock([string]$Text) {
    $m = [regex]::Matches($Text, '```json\s*([\s\S]*?)\s*```')
    if ($m.Count -eq 0) { return $null }
    return ($m[$m.Count - 1].Groups[1].Value | ConvertFrom-Json)
}

function Test-CleanTree {
    $dirty = & $Git status --porcelain --untracked-files=no
    return [string]::IsNullOrWhiteSpace(($dirty -join ""))
}

function Get-LatestScenario {
    $f = Get-ChildItem $ScenarioDir -Filter "scenario-*.json" -ErrorAction SilentlyContinue | Where-Object { $_.Name -notlike "*.botlog.json" } | Sort-Object Name | Select-Object -Last 1
    if ($f) { return $f.FullName }
    return ""
}

# ───────────── 재진단 ─────────────

function Test-UnityOpen {
    $lock = Join-Path $Root "Temp\UnityLockfile"
    if (-not (Test-Path $lock)) { return $false }
    try { $s = [System.IO.File]::Open($lock, 'Open', 'ReadWrite', 'None'); $s.Close(); return $false } catch { return $true }
}

function Get-UnityExe {
    $ver = (Select-String -Path (Join-Path $Root "ProjectSettings\ProjectVersion.txt") -Pattern "m_EditorVersion:\s*(\S+)").Matches[0].Groups[1].Value
    $exe = Join-Path $env:ProgramFiles "Unity\Hub\Editor\$ver\Editor\Unity.exe"
    if (-not (Test-Path $exe)) { throw "Unity $ver 를 못 찾았다: $exe" }
    return $exe
}

# 시나리오로 봇이 플레이하며 진단 한 번 → done 객체 (실패하면 $null). 시나리오를 안 주면 마지막 시나리오
function Invoke-Rerun([string]$Tag, [string]$Scenario = "") {
    if (-not $Scenario) { $Scenario = Get-LatestScenario }
    if (-not $Scenario) { Write-Log "시나리오가 없어 재진단을 건너뛴다"; return $null }
    $id = "$Tag-" + (Get-Date -Format "yyyyMMdd-HHmmss")
    $done = Join-Path $RequestDir "$id.done.json"
    $name = Split-Path $Scenario -Leaf
    if (Test-UnityOpen) {
        Set-Status "running" "재진단($Tag) — 열린 Unity 에 요청 · 봇이 $name 대로 플레이 중 (Unity 가 몇 분 멈춘다)"
        $req = [ordered]@{ Id = $id; Mode = "scenario"; Scenario = $Scenario; Seconds = 60; Refreshed = $false }
        Write-Utf8 (Join-Path $RequestDir "$id.request.json") ($req | ConvertTo-Json)
    } else {
        Set-Status "running" "재진단($Tag) — Unity 배치 모드 · 봇이 $name 대로 플레이 중"
        $unity = Get-UnityExe
        $unityLog = Join-Path $AgentDir "unity-$id.log"
        $p = Start-Process -FilePath $unity -ArgumentList @("-batchmode", "-projectPath", "`"$Root`"", "-executeMethod", "StudioPerfAgentBridge.Cli", "-doctorRequestId", $id, "-doctorMode", "scenario", "-doctorScenario", "`"$Scenario`"", "-logFile", "`"$unityLog`"") -PassThru
        $p.WaitForExit($RerunTimeoutMinutes * 60 * 1000) | Out-Null
    }

    $deadline = (Get-Date).AddMinutes($RerunTimeoutMinutes)
    while (-not (Test-Path $done)) {
        if ((Get-Date) -gt $deadline) { Write-Log "재진단 시간 초과: $id"; return $null }
        Start-Sleep -Seconds 5
    }

    $result = Get-Content $done -Raw -Encoding UTF8 | ConvertFrom-Json
    if (-not $result.Ok) { Write-Log "재진단 실패: $($result.Summary)"; return $null }
    return $result
}

function Format-Compare($Before, $After) {
    if ($null -eq $Before -or $null -eq $After) { return "_전 · 후 재진단 숫자 없음 (시나리오가 없거나 재진단 실패)_" }
    $rows = @(
        @("보통 프레임 (p50)", ("{0:F1}ms" -f $Before.P50Ms), ("{0:F1}ms" -f $After.P50Ms)),
        @("느린 5% (p95)", ("{0:F1}ms" -f $Before.P95Ms), ("{0:F1}ms" -f $After.P95Ms)),
        @("가장 긴 프레임", ("{0:F0}ms" -f $Before.MaxMs), ("{0:F0}ms" -f $After.MaxMs)),
        @("끊김", "$($Before.Hitches)번", "$($After.Hitches)번"),
        @("GC / 프레임", ("{0:F0}B" -f $Before.GcAvgBytes), ("{0:F0}B" -f $After.GcAvgBytes)),
        @("GC 수거", "$($Before.GcCollects)번", "$($After.GcCollects)번"),
        @("전체 메모리 (끝)", ("{0:F0}MB" -f $Before.TotalEndMB), ("{0:F0}MB" -f $After.TotalEndMB)),
        @("진단 문제 · 주의", "$($Before.Critical) · $($Before.Warning)", "$($After.Critical) · $($After.Warning)")
    )
    $md = "| 지표 | 고치기 전 | 고친 뒤 |`n|---|---|---|`n"
    foreach ($r in $rows) { $md += "| $($r[0]) | $($r[1]) | $($r[2]) |`n" }
    if ($After.Segments -and $After.Segments.Count -gt 0) {
        $md += "`n**구간별 (고친 뒤)**`n`n| 구간 | p50 | p95 | 최대 | 끊김 |`n|---|---|---|---|---|`n"
        foreach ($s in $After.Segments) { $md += ("| {0} | {1:F1}ms | {2:F1}ms | {3:F0}ms | {4} |`n" -f $s.Label, $s.P50Ms, $s.P95Ms, $s.MaxMs, $s.Hitches) }
    }
    if ($After.Bot -and $After.Bot.Steps) {
        $md += "`n**봇 플레이 (고친 뒤)**: 실패 $($After.Bot.Failed)단계 · 던짐 $($After.Bot.Thrown) · 보스 타격 $($After.Bot.BossHits) · 처치 $($After.Bot.BossKills) · 사망 $($After.Bot.Deaths)`n"
    }
    $md += "`n같은 시나리오를 봇이 플레이해 잰 개발 빌드 숫자다. 월드 배치 · 몬스터 움직임이 매번 조금 달라 작은 차이는 오차일 수 있다."
    return $md
}

function Read-State {
    if (Test-Path $StateFile) {
        $s = Get-Content $StateFile -Raw -Encoding UTF8 | ConvertFrom-Json
        $s.Prs = @($s.Prs | Where-Object { $_ })
        return $s
    }
    return [pscustomobject]@{ Prs = @() }
}

function Save-State($State) { Write-Utf8 $StateFile ($State | ConvertTo-Json -Depth 5) }

# ───────────── 모드 ─────────────

function Run-Check {
    $lines = @()
    $lines += "Claude Code: " + $(if ($Claude) { $Claude } else { "없음" })
    $lines += "GitHub CLI: " + $(if ($Gh) { $Gh } else { "없음" })
    $lines += "git: " + $(if ($Git) { $Git } else { "없음" })
    $lines += "시나리오: " + $(if (Get-LatestScenario) { Get-LatestScenario } else { "없음" })
    Set-Status "done" ($lines -join " · ")
}

function Run-Analyze([string]$ReportPath) {
    if (-not (Test-Path $ReportPath)) { throw "보고서가 없다: $ReportPath" }
    Set-Status "running" "심화 분석 중 — Claude 가 보고서와 코드를 읽는다 (몇 분)"
    $rel = Resolve-Path -Relative $ReportPath
    $task = "성능 진단 보고서 $rel 를 심화 분석한다."
    $result = Invoke-Claude "analyze" $task "Read,Grep,Glob" "dontAsk"
    $out = Join-Path $AgentDir "analysis-$Stamp.md"
    Write-Utf8 $out ("<!-- report: $rel -->`n" + $result)
    Set-Status "done" "심화 분석 끝 — 진단 창에 보인다" $out
    return $out
}

function Run-Play([string]$InstructionPath) {
    Need-Claude
    if (-not (Test-Path $InstructionPath)) { throw "지시 파일이 없다: $InstructionPath" }
    $instruction = (Get-Content $InstructionPath -Raw -Encoding UTF8).Trim()

    # 1. 말 → 시나리오
    Set-Status "running" "Claude 가 시나리오를 쓰는 중 — '$instruction'"
    $relInstruction = Resolve-Path -Relative $InstructionPath
    $catalog = Join-Path $ScenarioDir "catalog.json"
    $catalogNote = "목록 없음 (첫 실행 — 코드와 bot-commands.md 로 정한다)"
    if (Test-Path $catalog) { $catalogNote = Resolve-Path -Relative $catalog }
    $answer = Invoke-Claude "play" "지시 $relInstruction 를 봇 시나리오로 바꾼다. 세계 목록: $catalogNote" "Read,Grep,Glob" "dontAsk"
    $scenario = Get-JsonBlock $answer
    if ($null -eq $scenario -or $null -eq $scenario.Steps -or @($scenario.Steps).Count -eq 0) { throw "Claude 가 시나리오 JSON 을 안 남겼다 — $LogFile" }
    $scenario | Add-Member -NotePropertyName Instruction -NotePropertyValue $instruction -Force
    $scenarioPath = Join-Path $ScenarioDir "scenario-$Stamp.json"
    Write-Utf8 $scenarioPath ($scenario | ConvertTo-Json -Depth 6)

    # 2. 봇 플레이 + 진단
    $done = Invoke-Rerun "play" $scenarioPath
    if ($null -eq $done) { throw "봇 플레이 · 진단 실패 — Unity Console · $LogFile 확인" }

    # 3. 보고
    Set-Status "running" "Claude 가 플레이 결과를 정리하는 중"
    $relReport = Resolve-Path -Relative $done.Report
    $relScenario = Resolve-Path -Relative $scenarioPath
    $botLog = $scenarioPath -replace '\.json$', '.botlog.json'
    $relBot = "없음"
    if (Test-Path $botLog) { $relBot = Resolve-Path -Relative $botLog }
    $report = Invoke-Claude "play-report" "지시 $relInstruction · 시나리오 $relScenario · 봇 기록 $relBot · 진단 보고서 $relReport 로 플레이 결과를 보고한다." "Read,Grep,Glob" "dontAsk"
    $out = Join-Path $AgentDir "play-$Stamp.md"
    Write-Utf8 $out ("<!-- report: $relReport -->`n<!-- scenario: $relScenario -->`n" + $report)
    Set-Status "done" "플레이 보고 끝 — $($done.Summary)" $out
}

function Run-Fix([string]$AnalysisPath, [string]$ItemList) {
    Need-Git; Need-Gh; Need-Claude
    if (-not (Test-Path $AnalysisPath)) { throw "분석 파일이 없다: $AnalysisPath" }
    if (-not (Test-CleanTree)) { throw "작업 트리에 커밋 안 한 변경이 있다 — 먼저 커밋하거나 되돌린 뒤 다시 (브랜치를 바꿔야 한다)" }

    $orig = (Invoke-Git rev-parse --abbrev-ref HEAD | Select-Object -Last 1).ToString().Trim()
    $branch = "perf/$Stamp"
    Set-Status "running" "브랜치 $branch 만드는 중 (origin/$BaseBranch 에서)"
    Invoke-Git fetch origin $BaseBranch | Out-Null
    Invoke-Git switch -c $branch "origin/$BaseBranch" | Out-Null
    try {
        $before = Invoke-Rerun "before"
        $items = $ItemList
        if ([string]::IsNullOrWhiteSpace($items)) { $items = "자동 해결: 가능 인 항목 전부" }
        Set-Status "running" "Claude 가 코드를 고치는 중 — 항목: $items"
        $relAnalysis = Resolve-Path -Relative $AnalysisPath
        $task = "심화 분석 $relAnalysis 의 항목 [$items] 을 고친다."
        $answer = Invoke-Claude "fix" $task "Read,Grep,Glob,Edit,Write,Bash(git diff *),Bash(git status *)" "acceptEdits"
        $meta = Get-JsonBlock $answer
        if ($null -eq $meta) { throw "Claude 가 결과 JSON 을 안 남겼다 — $LogFile 확인" }

        $changes = & $Git status --porcelain
        if ([string]::IsNullOrWhiteSpace(($changes -join ""))) { throw "Claude 가 바꾼 파일이 없다: $($meta.title)" }

        Invoke-Git add -A | Out-Null
        Invoke-Git commit -m $meta.title -m $meta.summary | Out-Null
        $after = Invoke-Rerun "after"

        Set-Status "running" "푸시 · PR 올리는 중"
        Invoke-Git push -u origin $branch | Out-Null
        try { & $Gh label create $Label --color "D93F0B" --description "성능 진단 에이전트 PR" 2>&1 | Out-Null } catch { }
        $body = "$Marker`n" + $meta.body + "`n`n## 전 · 후 (봇 시나리오)`n`n" + (Format-Compare $before $after) + "`n`n---`n심화 분석: ``$relAnalysis`` · 고친 항목: $items`n이 PR 에 댓글을 달면 (Unity 진단 창의 PR 댓글 확인이 켜져 있을 때) 에이전트가 반영하고 다시 잰다."
        $bodyFile = Join-Path $AgentDir "pr-body-$Stamp.md"
        Write-Utf8 $bodyFile $body
        $url = (Invoke-Gh pr create --base $BaseBranch --head $branch --title $meta.title --body-file $bodyFile --label $Label | Select-Object -Last 1).ToString().Trim()

        $state = Read-State
        $state.Prs = @($state.Prs) + @([pscustomobject]@{ Url = $url; Branch = $branch; LastCommentId = 0 })
        Save-State $state
        Set-Status "done" "PR 을 올렸다 — 리뷰하고 머지하거나 댓글을 단다" $bodyFile $url
    } finally {
        if (Test-CleanTree) { Invoke-Git switch $orig | Out-Null } else { Write-Log "작업 트리가 깨끗하지 않아 $branch 에 남는다" }
    }
}

function Run-Watch {
    Need-Git; Need-Gh; Need-Claude
    Set-Status "running" "PR 댓글 확인 중"
    $owner = (Invoke-Gh api user --jq ".login" | Select-Object -Last 1).ToString().Trim()
    $prs = (Invoke-Gh pr list --label $Label --state open --json "number,headRefName,url" | Out-String) | ConvertFrom-Json
    $state = Read-State
    $handled = 0
    foreach ($pr in $prs) {
        $entry = @($state.Prs) | Where-Object { $_.Branch -eq $pr.headRefName } | Select-Object -First 1
        if ($null -eq $entry) {
            $entry = [pscustomobject]@{ Url = $pr.url; Branch = $pr.headRefName; LastCommentId = 0 }
            $state.Prs = @($state.Prs) + @($entry)
        }

        $issue = (Invoke-Gh api "repos/{owner}/{repo}/issues/$($pr.number)/comments" | Out-String) | ConvertFrom-Json
        $review = (Invoke-Gh api "repos/{owner}/{repo}/pulls/$($pr.number)/comments" | Out-String) | ConvertFrom-Json
        $new = @()
        foreach ($c in @($issue) + @($review)) {
            if ($null -eq $c -or $c.user.login -ne $owner) { continue }
            if ([long]$c.id -le [long]$entry.LastCommentId) { continue }
            if ($c.body -like "*$Marker*") { continue }
            $where = ""
            if ($c.path) { $where = " ($($c.path):$($c.line))" }
            $new += [pscustomobject]@{ Id = [long]$c.id; Text = "- 댓글$where`: $($c.body)" }
        }

        if ($new.Count -eq 0) { continue }
        if (-not (Test-CleanTree)) { throw "작업 트리에 커밋 안 한 변경이 있다 — PR #$($pr.number) 댓글 반영을 미룬다" }

        $orig = (Invoke-Git rev-parse --abbrev-ref HEAD | Select-Object -Last 1).ToString().Trim()
        Invoke-Git fetch origin $pr.headRefName | Out-Null
        Invoke-Git switch $pr.headRefName | Out-Null
        try {
            Invoke-Git pull --ff-only origin $pr.headRefName | Out-Null
            $commentsFile = Join-Path $AgentDir "comments-$($pr.number)-$Stamp.md"
            Write-Utf8 $commentsFile (($new | Sort-Object Id | ForEach-Object { $_.Text }) -join "`n")
            Set-Status "running" "PR #$($pr.number) 댓글 $($new.Count)개 반영 중"
            $relComments = Resolve-Path -Relative $commentsFile
            $answer = Invoke-Claude "review" "PR #$($pr.number) 리뷰 댓글 $relComments 을 반영한다." "Read,Grep,Glob,Edit,Write,Bash(git diff *),Bash(git status *),Bash(git log *)" "acceptEdits"
            $meta = Get-JsonBlock $answer
            $reply = ""
            $changes = & $Git status --porcelain
            if (-not [string]::IsNullOrWhiteSpace(($changes -join ""))) {
                $title = "PR #$($pr.number) 리뷰 반영"
                if ($meta -and $meta.title) { $title = $meta.title }
                Invoke-Git add -A | Out-Null
                Invoke-Git commit -m $title | Out-Null
                $after = Invoke-Rerun "review"
                Invoke-Git push origin $pr.headRefName | Out-Null
                $reply = "$Marker`n" + $(if ($meta) { $meta.reply } else { $title }) + "`n`n" + (Format-Compare $null $after)
                if ($after) { $reply = "$Marker`n" + $(if ($meta) { $meta.reply } else { $title }) + "`n`n**고친 뒤 (봇 시나리오)**: p50 {0:F1}ms · p95 {1:F1}ms · 최대 {2:F0}ms · 끊김 {3}번 · GC {4:F0}B/프레임" -f $after.P50Ms, $after.P95Ms, $after.MaxMs, $after.Hitches, $after.GcAvgBytes }
            } else {
                $reply = "$Marker`n" + $(if ($meta) { $meta.reply } else { "바꿀 코드가 없었다." })
            }

            $replyFile = Join-Path $AgentDir "reply-$($pr.number)-$Stamp.md"
            Write-Utf8 $replyFile $reply
            Invoke-Gh pr comment $pr.number --body-file $replyFile | Out-Null
            $entry.LastCommentId = ($new | Measure-Object -Property Id -Maximum).Maximum
            Save-State $state
            $handled++
        } finally {
            if (Test-CleanTree) { Invoke-Git switch $orig | Out-Null }
        }
    }

    Save-State $state
    Set-Status "done" "PR 댓글 확인 끝 — 반영한 PR $handled 개"
}

function Run-Nightly {
    Set-Status "running" "매일 밤 자동 진단 — 마지막 시나리오로 봇 플레이"
    $done = Invoke-Rerun "nightly"
    if ($null -eq $done) { throw "자동 진단 실패 (시나리오 없음 · 시간 초과) — $LogFile" }
    Run-Analyze $done.Report | Out-Null
    Set-Status "done" "매일 밤 진단 · 심화 분석 끝 — $($done.Summary)"
}

function Run-Schedule {
    $ErrorActionPreference = "Continue"
    $cmd = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`" -Mode nightly"
    & schtasks.exe /Create /TN "NoMorePotion PerfDoctor Nightly" /SC DAILY /ST 03:10 /TR $cmd /F 2>&1 | ForEach-Object { Write-Log $_ }
    if ($LASTEXITCODE -ne 0) { throw "작업 스케줄러 등록 실패 — $LogFile" }
    Set-Status "done" "매일 03:10 자동 진단을 등록했다 (작업 스케줄러: NoMorePotion PerfDoctor Nightly)"
}

try {
    Set-Status "running" "시작"
    switch ($Mode) {
        "check" { Run-Check }
        "play" { Run-Play $InstructionFile }
        "analyze" { Run-Analyze $Report | Out-Null }
        "fix" { Run-Fix $Analysis $Items }
        "watch" { Run-Watch }
        "nightly" { Run-Nightly }
        "schedule" { Run-Schedule }
        default { throw "모르는 모드: $Mode" }
    }
} catch {
    Set-Status "failed" ($_.Exception.Message) $LogFile
    exit 1
}
