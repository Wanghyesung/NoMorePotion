<#
    perf-agent.ps1 — NoMorePotion 성능 진단 에이전트 (Unity 진단 창 버튼 · 작업 스케줄러가 부른다)

    메인 세션 = 지금 쓰는 Unity 에디터 (멈추지 않는다)
    하위 세션 = 작업 사본(<프로젝트>_PerfWorker)의 배치 모드 Unity — 빌드 · 게임 실행 · 분석을 여기서 한다
                처음에 git worktree 로 만들고 Library 를 복사한다. 테스트마다 Assets · Packages · ProjectSettings 를 메인에서 맞춘다.
                결과(perf-doctor-*.json/.html · 시나리오 · 봇 기록)는 메인의 Logs/PerfDoctor 에 쓴다 (-doctorOut)

    -Mode play     -Minutes N -InstructionFile <txt>  Claude 가 지시(비면 자동)로 N분 봇 시나리오를 쓴다 → 하위 세션에서 봇이 플레이 · 진단
                                                      → Claude 가 보고를 써서 HTML 보고서의 'Claude 보고' 칸에 넣는다
    -Mode human    -Minutes N                         하위 세션이 빌드 → 게임 창에서 사람이 N분 플레이 → 진단 → HTML
    -Mode analyze  -Report <perf-doctor-*.json>       보고서 + 코드를 Claude 가 읽고 번호 목록 보고를 그 HTML 에 넣는다
    -Mode fix      -Report <json> [-Items "1,3"]      작업 사본을 새 브랜치 perf/<stamp> (origin/feat/wang/tool) 로 → 고치기 전 재기 → Claude 가 수정
                                                      → 고친 뒤 재기 → 커밋 · 푸시 → PR(feat/wang/tool) 에 전 · 후 숫자. 메인 작업 트리는 건드리지 않는다
    -Mode watch                                       라벨 perf-doctor 인 열린 PR 의 새 댓글(저장소 주인 것만) → 작업 사본에서 반영 → 재기 → 답 댓글
    -Mode nightly                                     Claude 가 알아서 5분 테스트 (play 와 같다, 코드는 안 바꾼다)
    -Mode schedule                                    매일 03:10 nightly 를 Windows 작업 스케줄러에 등록
    -Mode check                                       설치 확인만

    안전: 작업 사본에서만 git switch · reset · clean 을 한다 (경로를 확인한 뒤). 메인 작업 트리는 읽기만.
          댓글은 저장소 주인(gh 로그인 계정)이 쓴 것만 읽는다. 에이전트가 쓴 댓글은 표시(<!-- perf-doctor -->)로 건너뛴다.
          Claude 에게는 파일 읽기 · 고치기 · git diff/status 만 허락한다 — 커밋 · 푸시 · PR 은 이 스크립트가 한다.
#>
param(
    [string]$Mode = "check",
    [string]$Report = "",
    [string]$Items = "",
    [string]$InstructionFile = "",
    [int]$Minutes = 3
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$OutputEncoding = [System.Text.Encoding]::UTF8

$Root = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path.TrimEnd("\")
Set-Location $Root
$WorkerRoot = Join-Path (Split-Path $Root -Parent) ((Split-Path $Root -Leaf) + "_PerfWorker")
$SyncDirs = @("Assets", "Packages", "ProjectSettings")
$RuleFiles = @("AGENTS.md", ".codex")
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
$WorkerTimeoutMinutes = 150
$ClaudeOpen = '<script id="claude-report" type="text/markdown">'
$Minutes = [Math]::Max(1, [Math]::Min(10, $Minutes))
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

# 네이티브 명령 한 번 — 인자는 배열로 받는다 (PowerShell 이 -f · --base 같은 것을 자기 옵션으로 읽지 않게)
# PowerShell 5.1 은 Stop 상태에서 stderr(진행 표시)를 오류로 바꾼다 — 이 안에서만 Continue
function Invoke-Tool([string]$Exe, [string[]]$ArgList, [string]$Name) {
    $ErrorActionPreference = "Continue"
    $out = & $Exe @ArgList 2>&1
    $code = $LASTEXITCODE
    Write-Log ("$Name " + ($ArgList -join " ") + " → " + $code)
    if ($code -ne 0) { throw ("$Name " + ($ArgList -join " ") + " 실패: " + ($out -join " ")) }
    return $out
}

function Git-Main([string[]]$ArgList) { Need-Git; return Invoke-Tool $Git (@("-C", $Root) + $ArgList) "git" }
function Gh-Main([string[]]$ArgList) { Need-Gh; return Invoke-Tool $Gh $ArgList "gh" }

# 작업 사본에서만 — 먼저 그 폴더가 정말 작업 사본(메인이 아닌 git worktree)인지 본다
function Git-Worker([string[]]$ArgList) {
    Assert-Worker
    return Invoke-Tool $Git (@("-C", $WorkerRoot) + $ArgList) "git(작업 사본)"
}

# ───────────── Claude ─────────────

# 설치된 claude 가 아는 옵션만 쓴다 (버전마다 다르다)
$script:ClaudeHelp = $null
function Get-ClaudeHelp {
    if ($null -eq $script:ClaudeHelp) {
        $ErrorActionPreference = "Continue"
        $script:ClaudeHelp = ((& $Claude --help 2>&1) | Out-String)
    }
    return $script:ClaudeHelp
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

# Claude Code 한 번 — 지시는 prompts/<name>.md (시스템 프롬프트에 붙인다), 할 일은 짧은 한 줄 (큰따옴표 없이)
# $Cwd 가 작업 사본이면 메인의 Logs/PerfDoctor 를 읽을 수 있게 --add-dir 로 연다
function Invoke-Claude([string]$PromptName, [string]$Task, [string]$Tools, [string]$PermissionMode, [string]$Cwd = $Root) {
    Need-Claude
    $ErrorActionPreference = "Continue"
    $help = Get-ClaudeHelp
    $promptFile = Join-Path $PromptDir "$PromptName.md"
    # 옛 버전은 dontAsk 가 없다 — print 모드의 default 도 허용 안 된 도구는 물어볼 사람이 없어 거절된다
    if ($PermissionMode -eq "dontAsk" -and $help -notmatch "dontAsk") { $PermissionMode = "default" }
    $argList = @("-p", $Task, "--append-system-prompt-file", $promptFile, "--permission-mode", $PermissionMode, "--allowedTools", $Tools, "--output-format", "stream-json", "--verbose")
    if ($help -match "--permission-prompts") { $argList += @("--permission-prompts", "none") }
    if ($Cwd -ne $Root -and $help -match "--add-dir") { $argList += @("--add-dir", $ReportDir) }
    Write-Log "claude $PromptName ($Cwd) : $Task"
    $errFile = $LogFile + ".claude-stderr.txt"
    $message = $script:StatusMessage
    $steps = 0
    $json = $null
    Push-Location $Cwd
    try {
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
    } finally {
        Pop-Location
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

# ───────────── HTML 의 Claude 보고 칸 ─────────────

# 보고서 HTML 의 <script id="claude-report"> 칸에 마크다운을 넣는다 (다시 넣으면 바꾼다)
function Set-HtmlClaude([string]$JsonPath, [string]$Markdown) {
    $html = [System.IO.Path]::ChangeExtension($JsonPath, ".html")
    if (-not (Test-Path $html)) { throw "HTML 보고서가 없다: $html" }
    $text = [System.IO.File]::ReadAllText($html, [System.Text.Encoding]::UTF8)
    $i = $text.IndexOf($ClaudeOpen)
    if ($i -lt 0) { throw "HTML 이 옛 틀이라 Claude 보고 칸이 없다 — 테스트를 다시 돌리면 새 틀로 만든다: $html" }
    $start = $i + $ClaudeOpen.Length
    $end = $text.IndexOf("</script>", $start)
    $safe = $Markdown.Replace("</", "<\/")
    Write-Utf8 $html ($text.Substring(0, $start) + $safe + $text.Substring($end))
    return $html
}

function Get-HtmlClaude([string]$JsonPath) {
    $html = [System.IO.Path]::ChangeExtension($JsonPath, ".html")
    if (-not (Test-Path $html)) { return "" }
    $text = [System.IO.File]::ReadAllText($html, [System.Text.Encoding]::UTF8)
    $i = $text.IndexOf($ClaudeOpen)
    if ($i -lt 0) { return "" }
    $start = $i + $ClaudeOpen.Length
    $end = $text.IndexOf("</script>", $start)
    return $text.Substring($start, $end - $start).Replace("<\/", "</").Trim()
}

function Get-LatestScenario {
    $f = Get-ChildItem $ScenarioDir -Filter "scenario-*.json" -ErrorAction SilentlyContinue | Where-Object { $_.Name -notlike "*.botlog.json" } | Sort-Object Name | Select-Object -Last 1
    if ($f) { return $f.FullName }
    return ""
}

# ───────────── 하위 세션 (작업 사본) ─────────────

function Test-WorkerGit {
    if (-not $Git) { return $false }
    if (-not (Test-Path (Join-Path $WorkerRoot ".git"))) { return $false }
    $ErrorActionPreference = "Continue"
    $top = (& $Git -C $WorkerRoot rev-parse --show-toplevel 2>$null | Select-Object -Last 1)
    if (-not $top) { return $false }
    return (([string]$top).Replace("/", "\").TrimEnd("\") -ieq $WorkerRoot.TrimEnd("\"))
}

function Assert-Worker {
    if ($WorkerRoot.TrimEnd("\") -ieq $Root.TrimEnd("\")) { throw "작업 사본 경로가 메인과 같다 — 멈춘다" }
    if (-not (Test-WorkerGit)) { throw "작업 사본이 git worktree 가 아니다 — 멈춘다: $WorkerRoot" }
}

function Test-LockedBy([string]$ProjectDir) {
    $lock = Join-Path $ProjectDir "Temp\UnityLockfile"
    if (-not (Test-Path $lock)) { return $false }
    try { $s = [System.IO.File]::Open($lock, 'Open', 'ReadWrite', 'None'); $s.Close(); return $false } catch { return $true }
}

function Get-UnityExe {
    $ver = (Select-String -Path (Join-Path $Root "ProjectSettings\ProjectVersion.txt") -Pattern "m_EditorVersion:\s*(\S+)").Matches[0].Groups[1].Value
    $exe = Join-Path $env:ProgramFiles "Unity\Hub\Editor\$ver\Editor\Unity.exe"
    if (-not (Test-Path $exe)) { throw "Unity $ver 를 못 찾았다: $exe" }
    return $exe
}

function Invoke-Robocopy([string]$From, [string]$To, [string[]]$Extra) {
    $ErrorActionPreference = "Continue"
    $argList = @($From, $To) + $Extra + @("/R:1", "/W:1", "/MT:8", "/XJ", "/NFL", "/NDL", "/NJH", "/NJS", "/NP")
    & robocopy @argList | Out-Null
    $code = $LASTEXITCODE
    Write-Log "robocopy $From → $To ($code)"
    if ($code -ge 8) { throw "복사 실패 ($From → $To, robocopy $code)" }
}

# 처음 한 번: git worktree(체크아웃 없이) + Library 복사 — 첫 임포트를 줄인다
function Initialize-Worker {
    Need-Git
    if (Test-WorkerGit) { return }
    if (Test-Path $WorkerRoot) { throw "작업 사본 자리에 다른 폴더가 있다 — 확인하고 지운 뒤 다시: $WorkerRoot" }
    Set-Status "running" "작업 사본 만드는 중 (처음 한 번) — $WorkerRoot"
    Git-Main @("worktree", "prune") | Out-Null
    Git-Main @("worktree", "add", "--no-checkout", "--detach", $WorkerRoot, "HEAD") | Out-Null
    $lib = Join-Path $Root "Library"
    if (Test-Path $lib) {
        Set-Status "running" "작업 사본에 Library 복사 중 (처음 한 번 · 크기에 따라 수 분)"
        Invoke-Robocopy $lib (Join-Path $WorkerRoot "Library") @("/E", "/XF", "*-lock", "*.lock")
    }
}

function Copy-RuleFiles {
    foreach ($r in $RuleFiles) {
        $src = Join-Path $Root $r
        if (-not (Test-Path $src)) { continue }
        if ((Get-Item $src -Force).PSIsContainer) { Invoke-Robocopy $src (Join-Path $WorkerRoot $r) @("/MIR") }
        else { Copy-Item $src (Join-Path $WorkerRoot $r) -Force }
    }
}

# 플레이 테스트: 지금 메인 에디터의 상태 그대로 (커밋 안 한 것 · git 밖 반입 폴더 포함)
function Sync-WorkerFromMain {
    Initialize-Worker
    if (Test-LockedBy $WorkerRoot) { throw "작업 사본 Unity 가 열려 있다 — 닫거나 끝난 뒤 다시: $WorkerRoot" }
    Set-Status "running" "작업 사본을 지금 프로젝트와 맞추는 중"
    foreach ($d in $SyncDirs) { Invoke-Robocopy (Join-Path $Root $d) (Join-Path $WorkerRoot $d) @("/MIR") }
    Copy-RuleFiles
}

# 고치기 · 리뷰: 작업 사본만 브랜치로 + git 밖 반입 폴더는 메인에서
function Sync-WorkerToBranch([string]$Branch, [string]$StartPoint) {
    Initialize-Worker
    if (Test-LockedBy $WorkerRoot) { throw "작업 사본 Unity 가 열려 있다 — 닫거나 끝난 뒤 다시: $WorkerRoot" }
    Set-Status "running" "작업 사본을 $Branch 로 ($StartPoint)"
    Git-Worker @("switch", "-f", "-C", $Branch, $StartPoint) | Out-Null
    Git-Worker (@("clean", "-fd", "--") + $SyncDirs) | Out-Null
    $ErrorActionPreference = "Continue"
    $ignored = & $Git -C $Root -c core.quotepath=false ls-files --others --ignored --exclude-standard --directory -- @SyncDirs 2>$null
    $ErrorActionPreference = "Stop"
    foreach ($p in @($ignored)) {
        if (-not $p) { continue }
        $rel = ([string]$p).Replace("/", "\").TrimEnd("\")
        $src = Join-Path $Root $rel
        $dst = Join-Path $WorkerRoot $rel
        if (Test-Path $src -PathType Container) { Invoke-Robocopy $src $dst @("/MIR") }
        elseif (Test-Path $src) { New-Item -ItemType Directory -Force (Split-Path $dst -Parent) | Out-Null; Copy-Item $src $dst -Force }
    }
    Copy-RuleFiles
}

# 배치 모드 Unity 가 바꾼 추적 파일(ProjectSettings 재저장 등)을 되돌린다 — Claude 의 변경만 커밋되게
function Reset-WorkerTree {
    Git-Worker @("reset", "--hard") | Out-Null
    Git-Worker (@("clean", "-fd", "--") + $SyncDirs) | Out-Null
}

# 잠긴(쓰는 중) 로그의 끝부분
function Read-Tail([string]$Path, [int]$Bytes = 65536) {
    if (-not (Test-Path $Path)) { return @() }
    try {
        $fs = [System.IO.File]::Open($Path, 'Open', 'Read', 'ReadWrite')
        try {
            $len = $fs.Length
            $start = [Math]::Max(0, $len - $Bytes)
            $fs.Seek($start, 'Begin') | Out-Null
            $buf = New-Object byte[] ($len - $start)
            $read = $fs.Read($buf, 0, $buf.Length)
            return ([System.Text.Encoding]::UTF8.GetString($buf, 0, $read) -split "`r?`n")
        } finally { $fs.Dispose() }
    } catch { return @() }
}

# 진단 창의 '지금: …' — 작업 사본 Unity 로그의 [성능 진단 진행] 줄, 게임이 돌면 봇의 마지막 줄
function Get-WorkerProgress([string]$UnityLog, [string]$PlayerLog, [datetime]$Since) {
    $lines = @(Read-Tail $UnityLog)
    $stage = ""
    for ($i = $lines.Count - 1; $i -ge 0; $i--) {
        if ($lines[$i] -match '\[성능 진단 진행\] (.+)$') { $stage = $Matches[1].Trim(); break }
    }
    if (-not $stage) {
        $stage = "작업 사본 Unity 여는 중 (임포트 · 컴파일)"
        for ($i = $lines.Count - 1; $i -ge 0; $i--) {
            if ($lines[$i] -match 'Start importing (.+?) using') { $stage += " — " + ($Matches[1] -split '[\\/]')[-1]; break }
        }
        return $stage
    }
    if ((Test-Path $PlayerLog) -and (Get-Item $PlayerLog).LastWriteTime -gt $Since) {
        $pl = @(Read-Tail $PlayerLog 32768)
        for ($i = $pl.Count - 1; $i -ge 0; $i--) {
            if ($pl[$i] -match '\[성능 진단 봇\] (.+)$') { return "$stage — 봇: " + $Matches[1].Trim() }
        }
    }
    return $stage
}

function Get-WorkerError([string]$UnityLog) {
    $lines = @(Read-Tail $UnityLog 262144)
    $hit = $lines | Where-Object { $_ -match 'error CS\d+|\[성능 진단\].*(실패|없다|초과)|Aborting batchmode|Scripts have compiler errors|Exception:' } | Select-Object -Last 3
    if ($hit) { return (($hit | ForEach-Object { $_.Trim() }) -join " / ") }
    return "작업 사본 Unity 가 결과 없이 끝났다 — $UnityLog 확인"
}

# 하위 세션 한 번: 작업 사본 Unity 배치 모드 → 빌드 · 게임 · 분석 → 메인 Logs/PerfDoctor 에 보고서 → done 객체 (실패하면 $null)
$script:WorkerError = ""
function Invoke-WorkerRun([string]$Tag, [string]$DoctorMode, [string]$Scenario, [int]$Seconds) {
    if ($DoctorMode -eq "scenario" -and -not $Scenario) { $script:WorkerError = "시나리오가 없다"; return $null }
    $id = "$Tag-" + (Get-Date -Format "yyyyMMdd-HHmmss")
    $done = Join-Path $RequestDir "$id.done.json"
    $unity = Get-UnityExe
    $unityLog = Join-Path $AgentDir "unity-$id.log"
    $playerLog = Join-Path $WorkerRoot "Builds\PerfDoctor\doctor\player.log"
    $argList = @("-batchmode", "-projectPath", "`"$WorkerRoot`"", "-executeMethod", "StudioPerfAgentBridge.Cli", "-doctorRequestId", $id, "-doctorMode", $DoctorMode, "-doctorOut", "`"$ReportDir`"", "-logFile", "`"$unityLog`"")
    if ($Scenario) { $argList += @("-doctorScenario", "`"$Scenario`"") }
    if ($Seconds -gt 0) { $argList += @("-doctorSeconds", [string]$Seconds) }
    $message = $script:StatusMessage
    $since = Get-Date
    $p = Start-Process -FilePath $unity -ArgumentList $argList -PassThru -WindowStyle Hidden
    $deadline = (Get-Date).AddMinutes($WorkerTimeoutMinutes)
    while (-not $p.HasExited) {
        if ((Get-Date) -gt $deadline) {
            try { & taskkill.exe /PID $p.Id /T /F | Out-Null } catch { }
            $script:WorkerError = "시간 초과 ($WorkerTimeoutMinutes 분) — $unityLog"
            return $null
        }
        Start-Sleep -Seconds 3
        $detail = Get-WorkerProgress $unityLog $playerLog $since
        if ($detail) { Set-Status "running" $message "" "" $detail }
    }

    if (-not (Test-Path $done)) { $script:WorkerError = Get-WorkerError $unityLog; return $null }
    $result = Get-Content $done -Raw -Encoding UTF8 | ConvertFrom-Json
    if (-not $result.Ok) { $script:WorkerError = $result.Summary; return $null }
    return $result
}

function Format-Compare($Before, $After) {
    if ($null -eq $Before -or $null -eq $After) { return "_전 · 후 숫자 없음 (시나리오가 없거나 재기 실패)_" }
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
    $md += "`n같은 시나리오를 봇이 작업 사본에서 플레이해 잰 개발 빌드 숫자다. 월드 배치 · 몬스터 움직임이 매번 조금 달라 작은 차이는 오차일 수 있다."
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
    $lines += "작업 사본: " + $(if (Test-WorkerGit) { $WorkerRoot } else { "아직 없음 (첫 테스트에서 만든다)" })
    Set-Status "done" ($lines -join " · ")
}

function Run-Analyze([string]$ReportPath) {
    if (-not (Test-Path $ReportPath)) { throw "보고서가 없다: $ReportPath" }
    $ReportPath = (Resolve-Path $ReportPath).Path
    Set-Status "running" "심화 분석 중 — Claude 가 보고서와 코드를 읽는다 (몇 분)"
    $result = Invoke-Claude "analyze" "성능 진단 보고서 $ReportPath 를 심화 분석한다." "Read,Grep,Glob" "dontAsk"
    $html = Set-HtmlClaude $ReportPath $result
    Set-Status "done" "심화 분석 끝 — HTML 의 Claude 보고 칸에 넣었다" $html
}

# Claude 가 시나리오를 쓰고 → 하위 세션에서 봇이 플레이 · 진단 → Claude 보고를 HTML 에
function Run-Play([string]$InstructionPath, [int]$Min) {
    Need-Claude
    $instruction = ""
    if ($InstructionPath -and (Test-Path $InstructionPath)) {
        $raw = Get-Content $InstructionPath -Raw -Encoding UTF8
        if ($raw) { $instruction = $raw.Trim() }
    }
    $auto = [string]::IsNullOrWhiteSpace($instruction)

    # 1. 말(또는 자동) → 시나리오
    $what = $(if ($auto) { "알아서 골고루 · $Min 분" } else { "'$instruction' · $Min 분" })
    Set-Status "running" "Claude 가 시나리오를 쓰는 중 — $what"
    $catalog = Join-Path $ScenarioDir "catalog.json"
    $catalogNote = $(if (Test-Path $catalog) { $catalog } else { "없음 (첫 실행 — 코드와 bot-commands.md 로 정한다)" })
    $task = $(if ($auto) { "지시 없음 — 자동. 플레이 시간 $Min 분짜리 봇 시나리오를 만든다. 세계 목록: $catalogNote" } else { "지시 파일 $InstructionPath 를 플레이 시간 $Min 분짜리 봇 시나리오로 바꾼다. 세계 목록: $catalogNote" })
    $answer = Invoke-Claude "play" $task "Read,Grep,Glob" "dontAsk"
    $scenario = Get-JsonBlock $answer
    if ($null -eq $scenario -or $null -eq $scenario.Steps -or @($scenario.Steps).Count -eq 0) { throw "Claude 가 시나리오 JSON 을 안 남겼다 — $LogFile" }
    $scenario | Add-Member -NotePropertyName Instruction -NotePropertyValue $instruction -Force
    $scenario | Add-Member -NotePropertyName Minutes -NotePropertyValue $Min -Force
    $scenarioPath = Join-Path $ScenarioDir "scenario-$Stamp.json"
    Write-Utf8 $scenarioPath ($scenario | ConvertTo-Json -Depth 6)

    # 2. 하위 세션: 작업 사본 맞추기 → 빌드 → 봇 플레이 → 분석
    Sync-WorkerFromMain
    Set-Status "running" "하위 세션 — 빌드 → 봇이 $Min 분 플레이 → 분석 ('$($scenario.Title)')"
    $done = Invoke-WorkerRun "play" "scenario" $scenarioPath 0
    if ($null -eq $done) { throw "하위 세션 테스트 실패 — $script:WorkerError" }

    # 3. 보고 → HTML
    Set-Status "running" "Claude 가 결과를 정리하는 중"
    $botLog = $scenarioPath -replace '\.json$', '.botlog.json'
    if (-not (Test-Path $botLog)) { $botLog = "없음" }
    $who = $(if ($auto) { "지시 없음(자동)" } else { "지시 파일 $InstructionPath" })
    $report = Invoke-Claude "play-report" "$who · 시나리오 $scenarioPath · 봇 기록 $botLog · 진단 보고서 $($done.Report) 로 플레이 결과를 보고한다." "Read,Grep,Glob" "dontAsk"
    $html = Set-HtmlClaude $done.Report $report
    Set-Status "done" $done.Summary $html
}

# 하위 세션이 빌드한 게임을 사람이 N분 플레이 → 진단 → HTML (Claude 없이)
function Run-Human([int]$Min) {
    Sync-WorkerFromMain
    Set-Status "running" "하위 세션 — 빌드가 끝나면 게임 창이 뜬다 → $Min 분 플레이 (저절로 닫힌다) → 분석"
    $done = Invoke-WorkerRun "human" "build" "" ($Min * 60)
    if ($null -eq $done) { throw "하위 세션 테스트 실패 — $script:WorkerError" }
    $html = [System.IO.Path]::ChangeExtension($done.Report, ".html")
    Set-Status "done" $done.Summary $html
}

function Run-Fix([string]$ReportPath, [string]$ItemList) {
    Need-Git; Need-Gh; Need-Claude
    if (-not (Test-Path $ReportPath)) { throw "보고서가 없다: $ReportPath" }
    $ReportPath = (Resolve-Path $ReportPath).Path
    $analysis = Get-HtmlClaude $ReportPath
    if (-not $analysis) { throw "이 결과의 HTML 에 Claude 보고가 없다 — 심화 분석을 먼저 한다" }
    $inputFile = Join-Path $AgentDir "fix-input-$Stamp.md"
    Write-Utf8 $inputFile $analysis

    $branch = "perf/$Stamp"
    Git-Main @("fetch", "origin", $BaseBranch) | Out-Null
    try {
        Sync-WorkerToBranch $branch "origin/$BaseBranch"
        $scenario = Get-LatestScenario
        Set-Status "running" "고치기 전 재기 — 작업 사본($branch)에서 마지막 시나리오로 봇 플레이"
        $before = Invoke-WorkerRun "before" "scenario" $scenario 0
        if ($null -eq $before) { Write-Log "고치기 전 재기 실패: $script:WorkerError" }
        Reset-WorkerTree

        $items = $ItemList
        if ([string]::IsNullOrWhiteSpace($items)) { $items = "자동 해결: 가능 인 항목 전부" }
        Set-Status "running" "Claude 가 작업 사본에서 코드를 고치는 중 — 항목: $items"
        $answer = Invoke-Claude "fix" "Claude 보고 $inputFile 의 항목 [$items] 을 고친다. 진단 보고서: $ReportPath" "Read,Grep,Glob,Edit,Write,Bash(git diff *),Bash(git status *)" "acceptEdits" $WorkerRoot
        $meta = Get-JsonBlock $answer
        if ($null -eq $meta) { throw "Claude 가 결과 JSON 을 안 남겼다 — $LogFile 확인" }

        $changes = Git-Worker @("status", "--porcelain")
        if ([string]::IsNullOrWhiteSpace(($changes -join ""))) { throw "Claude 가 바꾼 파일이 없다: $($meta.title)" }
        Git-Worker @("add", "-A") | Out-Null
        Git-Worker @("commit", "-m", $meta.title, "-m", $meta.summary) | Out-Null

        Set-Status "running" "고친 뒤 재기 — 같은 시나리오로 봇 플레이"
        $after = Invoke-WorkerRun "after" "scenario" $scenario 0
        if ($null -eq $after) { Write-Log "고친 뒤 재기 실패: $script:WorkerError" }

        Set-Status "running" "푸시 · PR 올리는 중"
        Git-Worker @("push", "-u", "origin", $branch) | Out-Null
        try { Gh-Main @("label", "create", $Label, "--color", "D93F0B", "--description", "성능 진단 에이전트 PR") | Out-Null } catch { }
        $reportName = Split-Path $ReportPath -Leaf
        $body = "$Marker`n" + $meta.body + "`n`n## 전 · 후 (봇 시나리오)`n`n" + (Format-Compare $before $after) + "`n`n---`n진단 결과: ``$reportName`` · 고친 항목: $items`n이 PR 에 댓글을 달면 (Unity 진단 창의 PR 댓글 확인이 켜져 있을 때) 에이전트가 반영하고 다시 잰다."
        $bodyFile = Join-Path $AgentDir "pr-body-$Stamp.md"
        Write-Utf8 $bodyFile $body
        $url = (Gh-Main @("pr", "create", "--base", $BaseBranch, "--head", $branch, "--title", $meta.title, "--body-file", $bodyFile, "--label", $Label) | Select-Object -Last 1).ToString().Trim()

        $state = Read-State
        $state.Prs = @($state.Prs) + @([pscustomobject]@{ Url = $url; Branch = $branch; LastCommentId = 0 })
        Save-State $state
        Set-Status "done" "PR 을 올렸다 — 리뷰하고 머지하거나 댓글을 단다" "" $url
    } finally {
        Remove-Item $inputFile -ErrorAction SilentlyContinue
    }
}

function Run-Watch {
    Need-Git; Need-Gh; Need-Claude
    Set-Status "running" "PR 댓글 확인 중"
    $owner = (Gh-Main @("api", "user", "--jq", ".login") | Select-Object -Last 1).ToString().Trim()
    $prs = (Gh-Main @("pr", "list", "--label", $Label, "--state", "open", "--json", "number,headRefName,url") | Out-String) | ConvertFrom-Json
    $state = Read-State
    $handled = 0
    foreach ($pr in @($prs)) {
        if ($null -eq $pr) { continue }
        $entry = @($state.Prs) | Where-Object { $_.Branch -eq $pr.headRefName } | Select-Object -First 1
        if ($null -eq $entry) {
            $entry = [pscustomobject]@{ Url = $pr.url; Branch = $pr.headRefName; LastCommentId = 0 }
            $state.Prs = @($state.Prs) + @($entry)
        }

        $issue = (Gh-Main @("api", "repos/{owner}/{repo}/issues/$($pr.number)/comments") | Out-String) | ConvertFrom-Json
        $review = (Gh-Main @("api", "repos/{owner}/{repo}/pulls/$($pr.number)/comments") | Out-String) | ConvertFrom-Json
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

        Git-Main @("fetch", "origin", $pr.headRefName) | Out-Null
        Sync-WorkerToBranch $pr.headRefName "origin/$($pr.headRefName)"
        $commentsFile = Join-Path $AgentDir "comments-$($pr.number)-$Stamp.md"
        Write-Utf8 $commentsFile (($new | Sort-Object Id | ForEach-Object { $_.Text }) -join "`n")
        Set-Status "running" "PR #$($pr.number) 댓글 $($new.Count)개 반영 중 (작업 사본)"
        $answer = Invoke-Claude "review" "PR #$($pr.number) 리뷰 댓글 $commentsFile 을 반영한다." "Read,Grep,Glob,Edit,Write,Bash(git diff *),Bash(git status *),Bash(git log *)" "acceptEdits" $WorkerRoot
        $meta = Get-JsonBlock $answer
        $reply = ""
        $changes = Git-Worker @("status", "--porcelain")
        if (-not [string]::IsNullOrWhiteSpace(($changes -join ""))) {
            $title = "PR #$($pr.number) 리뷰 반영"
            if ($meta -and $meta.title) { $title = $meta.title }
            Git-Worker @("add", "-A") | Out-Null
            Git-Worker @("commit", "-m", $title) | Out-Null
            Set-Status "running" "PR #$($pr.number) 고친 뒤 재기"
            $after = Invoke-WorkerRun "review" "scenario" (Get-LatestScenario) 0
            Git-Worker @("push", "origin", "HEAD:$($pr.headRefName)") | Out-Null
            $reply = "$Marker`n" + $(if ($meta) { $meta.reply } else { $title })
            if ($after) { $reply += "`n`n**고친 뒤 (봇 시나리오)**: p50 {0:F1}ms · p95 {1:F1}ms · 최대 {2:F0}ms · 끊김 {3}번 · GC {4:F0}B/프레임" -f $after.P50Ms, $after.P95Ms, $after.MaxMs, $after.Hitches, $after.GcAvgBytes }
        } else {
            $reply = "$Marker`n" + $(if ($meta) { $meta.reply } else { "바꿀 코드가 없었다." })
        }

        $replyFile = Join-Path $AgentDir "reply-$($pr.number)-$Stamp.md"
        Write-Utf8 $replyFile $reply
        Gh-Main @("pr", "comment", [string]$pr.number, "--body-file", $replyFile) | Out-Null
        $entry.LastCommentId = ($new | Measure-Object -Property Id -Maximum).Maximum
        Save-State $state
        $handled++
    }

    Save-State $state
    Set-Status "done" "PR 댓글 확인 끝 — 반영한 PR $handled 개"
}

function Run-Schedule {
    $ErrorActionPreference = "Continue"
    $cmd = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`" -Mode nightly"
    & schtasks.exe /Create /TN "NoMorePotion PerfDoctor Nightly" /SC DAILY /ST 03:10 /TR $cmd /F 2>&1 | ForEach-Object { Write-Log $_ }
    if ($LASTEXITCODE -ne 0) { throw "작업 스케줄러 등록 실패 — $LogFile" }
    Set-Status "done" "매일 03:10 자동 테스트를 등록했다 (작업 스케줄러: NoMorePotion PerfDoctor Nightly)"
}

try {
    Set-Status "running" "시작"
    switch ($Mode) {
        "check" { Run-Check }
        "play" { Run-Play $InstructionFile $Minutes }
        "human" { Run-Human $Minutes }
        "analyze" { Run-Analyze $Report }
        "fix" { Run-Fix $Report $Items }
        "watch" { Run-Watch }
        "nightly" { Run-Play "" 5 }
        "schedule" { Run-Schedule }
        default { throw "모르는 모드: $Mode" }
    }
} catch {
    Set-Status "failed" ($_.Exception.Message) $LogFile
    exit 1
}
