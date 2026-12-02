param(
    [ValidateRange(2, 4)]
    [int]$Players = 2,
    [string]$Configuration = "Release",
    [string]$Sts2GameDir = $env:STS2_GAME_DIR,
    [int]$TimeoutSeconds = 120,
    [switch]$SkipBuild,
    [switch]$Interactive,
    [switch]$Clean
)

$ErrorActionPreference = "Stop"

$localConfig = Join-Path $PSScriptRoot "build.local.ps1"
if (Test-Path -LiteralPath $localConfig) {
    . $localConfig
}

if (-not $Sts2GameDir) {
    throw "请通过 -Sts2GameDir、环境变量 STS2_GAME_DIR 或 build.local.ps1 指定杀戮尖塔2目录。"
}

$exePath = Join-Path $Sts2GameDir "SlayTheSpire2.exe"
if (-not (Test-Path -LiteralPath $exePath)) {
    throw "找不到游戏主程序: $exePath"
}

if (-not $SkipBuild) {
    Write-Host "=== [1/3] 编译并部署 Mod ($Configuration) ===" -ForegroundColor Cyan
    & (Join-Path $PSScriptRoot "build.ps1") -Configuration $Configuration -Install -IncludeTestHarness:(-not $Interactive)
    if ($LASTEXITCODE -ne 0) {
        throw "构建或部署失败。"
    }
}

$existing = Get-Process -Name "SlayTheSpire2" -ErrorAction SilentlyContinue
if ($existing) {
    if ($Clean) {
        Write-Host "正在清理已有 SlayTheSpire2 进程..." -ForegroundColor Yellow
        $existing | Stop-Process -Force
        Start-Sleep -Seconds 1
    } else {
        throw "检测到已有正在运行的 SlayTheSpire2 进程（PID: $($existing.Id -join ', ')）。请先关闭游戏，或加 -Clean 参数自动清理。"
    }
}

$timestamp = Get-Date -Format "yyyyMMdd-HHmmss"
$artifactDir = Join-Path $PSScriptRoot "test-artifacts\$timestamp"
New-Item -ItemType Directory -Path $artifactDir -Force | Out-Null

# Window layout for up to 4 instances (cleanly tiled on 1080p/1440p desktops)
$positions = @(
    "20,30",
    "660,30",
    "20,400",
    "660,400"
)
$resolution = if ($Players -le 2) { "1280x720" } else { "960x540" }

$procs = New-Object System.Collections.Generic.List[System.Diagnostics.Process]

function Start-GameInstance([string]$role, [string[]]$extraArgs, [string]$logPrefix, [string]$pos) {
    $argList = @(
        "--force-steam=off",
        "--windowed",
        "--resolution", $resolution,
        "--position", $pos
    ) + $extraArgs

    if (-not $Interactive) {
        $argList += @(
            "`"--cardreminder-test=$artifactDir`"",
            "--cardreminder-test-role=$role",
            "--cardreminder-test-players=$Players"
        )
    }

    $stdoutLog = Join-Path $artifactDir "$logPrefix.stdout.log"
    $stderrLog = Join-Path $artifactDir "$logPrefix.stderr.log"

    Write-Host "启动 [$logPrefix] ($role): $($argList -join ' ')"
    $p = Start-Process -FilePath $exePath `
        -ArgumentList $argList `
        -WorkingDirectory $Sts2GameDir `
        -RedirectStandardOutput $stdoutLog `
        -RedirectStandardError $stderrLog `
        -PassThru
    $procs.Add($p)
    return $p
}

Write-Host ""
Write-Host "=== [2/3] 启动本地 $Players 人联机实例 ===" -ForegroundColor Cyan
Write-Host "测试产物目录: $artifactDir"

$hostProc = Start-GameInstance -role "host" -extraArgs @("--fastmp=host_standard") -logPrefix "host" -pos $positions[0]
Start-Sleep -Seconds 3

for ($i = 1; $i -lt $Players; $i++) {
    $clientId = 1000 + $i
    Start-GameInstance -role "client" -extraArgs @("--fastmp=join", "--clientId=$clientId") -logPrefix "client$i" -pos $positions[$i] | Out-Null
    Start-Sleep -Seconds 1
}

if ($Interactive) {
    Write-Host ""
    Write-Host "已以手动交互模式启动 $Players 个联机窗口。" -ForegroundColor Green
    Write-Host "游戏内按 `` (反引号) 打开 DevConsole；完整验收清单见 TESTING.md。"
    exit 0
}

Write-Host ""
Write-Host "=== [3/3] 等待自动化实机回归测试完成 (超时 ${TimeoutSeconds}s) ===" -ForegroundColor Cyan

$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
$timedOut = $false

while (-not $hostProc.HasExited) {
    if ((Get-Date) -gt $deadline) {
        $timedOut = $true
        break
    }
    Start-Sleep -Milliseconds 500
}

# Allow clients a brief grace window to observe DONE.txt and quit cleanly
Start-Sleep -Seconds 2
foreach ($p in $procs) {
    if (-not $p.HasExited) {
        try { $p.Kill() } catch {}
    }
}

$reportMd = Join-Path $artifactDir "report.md"
$reportJson = Join-Path $artifactDir "report.json"

Write-Host ""
if ($timedOut) {
    Write-Host "[TIMEOUT] 测试超过 ${TimeoutSeconds}s 未完成。请查看日志: $artifactDir" -ForegroundColor Red
    exit 1
}

if (Test-Path -LiteralPath $reportMd) {
    Get-Content -LiteralPath $reportMd -Raw -Encoding UTF8 | Write-Host
}

if (-not (Test-Path -LiteralPath $reportJson)) {
    Write-Host "[ERROR] 未生成 report.json（Host 退出码: $($hostProc.ExitCode)）。请查看日志: $artifactDir" -ForegroundColor Red
    exit 1
}

$parsed = Get-Content -LiteralPath $reportJson -Raw -Encoding UTF8 | ConvertFrom-Json
$shots = Get-ChildItem (Join-Path $artifactDir "screenshots") -Filter "*.png" -ErrorAction SilentlyContinue
Write-Host ""
Write-Host "实机截图 ($($shots.Count) 张): $(Join-Path $artifactDir 'screenshots')" -ForegroundColor Cyan
foreach ($s in $shots) {
    Write-Host "  - $($s.FullName)"
}

if ($parsed.allPassed) {
    Write-Host ""
    Write-Host "=== 实机测试全部通过 ($($parsed.passedCount)/$($parsed.totalCount)) ===" -ForegroundColor Green
    exit 0
} else {
    Write-Host ""
    Write-Host "=== 实机测试存在失败 ($($parsed.passedCount)/$($parsed.totalCount)) ===" -ForegroundColor Red
    exit 1
}
