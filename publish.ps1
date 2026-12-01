<#
.SYNOPSIS
    一键构建、打包并同步发布 ShowMore（Mod ID: CardReminder）到多个平台（Steam 创意工坊 / Nexus Mods / GitHub Release）。

.EXAMPLE
    # 仅测试构建、打包与配置检查（不实际上传）
    .\publish.ps1 -DryRun

    # 同时发布到 Steam 创意工坊 和 N网（使用 CardReminder.json 中的当前版本）
    .\publish.ps1 -ChangeNote "v0.1.1 修复若干问题"

    # 自动更新版本号并同时发布到 Steam 和 N网
    .\publish.ps1 -Version "0.1.1" -ChangeNote "v0.1.1 优化队友手牌显示"

    # 仅发布到某一个平台
    .\publish.ps1 -Targets Steam -ChangeNote "v0.1.1 更新说明"
    .\publish.ps1 -Targets Nexus -ChangeNote "v0.1.1 更新说明"
#>
param(
    [ValidateSet("Steam", "Nexus", "GitHub")]
    [string[]]$Targets = @("Steam", "Nexus"),

    [string]$Version = "",
    [string]$ChangeNote = "",
    [string]$ChangeNoteFile = "",
    [string]$Configuration = "Release",
    [switch]$SkipBuild,
    [switch]$DryRun,

    # Steam Workshop
    [string]$UploaderExe = $env:STS2_MOD_UPLOADER,

    # Nexus Mods (v3 API)
    [string]$NexusApiKey = $env:NEXUSMODS_API_KEY,
    [string]$NexusFileId = $env:NEXUSMODS_FILE_ID,
    [string]$NexusModId = $env:NEXUSMODS_MOD_ID,
    [string]$NexusFileName = "",
    [ValidateSet("main", "optional", "miscellaneous")]
    [string]$NexusCategory = "main",
    [string]$NexusFileDescription = "",
    [Nullable[bool]]$NexusUpdateModVersion = $null,
    [Nullable[bool]]$NexusArchiveExisting = $null,
    [ValidateSet("Folder", "ModsFolder", "Flat")]
    [string]$NexusZipLayout = "",
    [string]$NexusApiBase = "",
    [int]$NexusPollTimeoutSeconds = 180,

    # GitHub Release (可选，需要已安装并登录 gh CLI)
    [string]$GitHubTagPrefix = "v"
)

$ErrorActionPreference = "Stop"

# 加载本地配置（均已被 .gitignore 忽略，不会提交到 Git）
foreach ($cfgName in @("build.local.ps1", "publish.local.ps1")) {
    $cfgPath = Join-Path $PSScriptRoot $cfgName
    if (Test-Path -LiteralPath $cfgPath) {
        . $cfgPath
    }
}

# 填充默认值（允许在 publish.local.ps1 中覆盖）
if (-not $NexusFileName) { $NexusFileName = "ShowMore" }
if (-not $NexusZipLayout) { $NexusZipLayout = "Folder" }
if (-not $NexusApiBase) { $NexusApiBase = "https://api.nexusmods.com/v3" }
if ($null -eq $NexusUpdateModVersion) { $NexusUpdateModVersion = $true }
if ($null -eq $NexusArchiveExisting) { $NexusArchiveExisting = $true }

$NexusApiBase = $NexusApiBase.TrimEnd("/")

# 去重目标列表，保持顺序
$normalizedTargets = New-Object System.Collections.Generic.List[string]
foreach ($t in $Targets) {
    if (-not $normalizedTargets.Contains($t)) {
        $normalizedTargets.Add($t)
    }
}

function Write-Utf8NoBom([string]$Path, [string]$Content) {
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($Path, $Content, $utf8NoBom)
}

function New-CleanZip([string]$SourceDir, [string[]]$FileNames, [string]$DestinationZip, [string]$EntryPrefix) {
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem

    $destDir = Split-Path -Parent $DestinationZip
    if ($destDir -and -not (Test-Path -LiteralPath $destDir)) {
        New-Item -ItemType Directory -Path $destDir -Force | Out-Null
    }
    if (Test-Path -LiteralPath $DestinationZip) {
        Remove-Item -LiteralPath $DestinationZip -Force
    }

    $normalizedPrefix = $EntryPrefix.Trim("/")
    $zip = [System.IO.Compression.ZipFile]::Open($DestinationZip, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($name in $FileNames) {
            $srcFile = Join-Path $SourceDir $name
            if (-not (Test-Path -LiteralPath $srcFile)) { continue }
            $entryName = if ($normalizedPrefix) { "$normalizedPrefix/$name" } else { $name }
            [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $zip,
                $srcFile,
                $entryName,
                [System.IO.Compression.CompressionLevel]::Optimal
            ) | Out-Null
        }
    }
    finally {
        $zip.Dispose()
    }
}

function Get-ZipEntryList([string]$ZipPath) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [System.IO.Compression.ZipFile]::OpenRead($ZipPath)
    try {
        return @($zip.Entries | ForEach-Object { $_.FullName })
    }
    finally {
        $zip.Dispose()
    }
}

function Invoke-NexusJsonRequest {
    param(
        [System.Net.Http.HttpClient]$Client,
        [string]$Method,
        [string]$Url,
        [string]$ApiKey,
        [object]$Body = $null
    )

    $req = New-Object System.Net.Http.HttpRequestMessage([System.Net.Http.HttpMethod]::new($Method), $Url)
    $req.Headers.Add("apikey", $ApiKey)
    $req.Headers.Add("accept", "application/json")

    if ($null -ne $Body) {
        $json = $Body | ConvertTo-Json -Depth 10 -Compress
        $req.Content = New-Object System.Net.Http.StringContent($json, [System.Text.Encoding]::UTF8, "application/json")
    }

    $resp = $Client.SendAsync($req).GetAwaiter().GetResult()
    $respBody = $resp.Content.ReadAsStringAsync().GetAwaiter().GetResult()

    if (-not $resp.IsSuccessStatusCode) {
        throw "Nexus Mods API 请求失败 ($Method $Url) -> HTTP $([int]$resp.StatusCode) $($resp.ReasonPhrase)`n$respBody"
    }

    if ([string]::IsNullOrWhiteSpace($respBody)) {
        return $null
    }
    return ($respBody | ConvertFrom-Json)
}

function Publish-ToSteam {
    param(
        [string]$PkgDir,
        [string]$WorkspaceDir,
        [string]$WorkshopJsonPath,
        [string]$Note,
        [string]$UploaderPath,
        [bool]$IsDryRun
    )

    Write-Host ""
    Write-Host "========== [Steam 创意工坊] ==========" -ForegroundColor Cyan

    $contentDir = Join-Path $WorkspaceDir "content"
    New-Item -ItemType Directory -Path $contentDir -Force | Out-Null
    Get-ChildItem -LiteralPath $contentDir -File -ErrorAction SilentlyContinue | Remove-Item -Force

    $copied = @()
    foreach ($f in @("CardReminder.dll", "CardReminder.json", "CardReminder.pdb")) {
        $src = Join-Path $PkgDir $f
        if (Test-Path -LiteralPath $src) {
            Copy-Item -LiteralPath $src -Destination (Join-Path $contentDir $f) -Force
            $copied += $f
        }
    }
    Write-Host "已同步 workshop/content: $($copied -join ', ')"

    if ($Note) {
        $wsRaw = Get-Content -LiteralPath $WorkshopJsonPath -Raw -Encoding UTF8
        $wsObj = $wsRaw | ConvertFrom-Json
        if ($wsObj.changeNote -ne $Note) {
            if ($IsDryRun) {
                Write-Host "[DryRun] 将更新 workshop/workshop.json 的 changeNote 为: $Note"
            }
            else {
                $wsObj.changeNote = $Note
                $updatedJson = $wsObj | ConvertTo-Json -Depth 10
                Write-Utf8NoBom -Path $WorkshopJsonPath -Content ($updatedJson + "`n")
                Write-Host "已更新 workshop/workshop.json 的 changeNote"
            }
        }
    }

    if ($IsDryRun) {
        Write-Host "[DryRun] 跳过执行: `"$UploaderPath`" upload -w `"$WorkspaceDir`"" -ForegroundColor Yellow
        return
    }

    Write-Host "正在调用 ModUploader 上传: $WorkspaceDir"
    Push-Location (Split-Path -Parent $UploaderPath)
    try {
        & $UploaderPath upload -w $WorkspaceDir
        if ($LASTEXITCODE -ne 0) {
            throw "ModUploader 上传失败，退出码 $LASTEXITCODE"
        }
    }
    finally {
        Pop-Location
    }
    Write-Host "[Steam 创意工坊] 发布成功！" -ForegroundColor Green
}

function Publish-ToNexus {
    param(
        [string]$ZipPath,
        [string]$ModVersion,
        [string]$Note,
        [string]$ApiKey,
        [string]$FileId,
        [string]$ModId,
        [string]$DisplayName,
        [string]$Category,
        [string]$FileDescription,
        [bool]$UpdateModVersion,
        [bool]$ArchiveExisting,
        [string]$ApiBase,
        [int]$PollTimeoutSeconds,
        [bool]$IsDryRun
    )

    Write-Host ""
    Write-Host "========== [Nexus Mods (N网)] ==========" -ForegroundColor Cyan

    $zipInfo = Get-Item -LiteralPath $ZipPath
    $zipEntries = Get-ZipEntryList -ZipPath $ZipPath
    Write-Host "待上传压缩包 : $($zipInfo.FullName) ($($zipInfo.Length) bytes)"
    Write-Host "压缩包内结构 : $($zipEntries -join ', ')"
    Write-Host "目标 File ID : $(if ($FileId) { $FileId } else { '<未配置>' })"
    Write-Host "目标 Mod ID  : $(if ($ModId) { $ModId } else { '<未配置 - 不推送 Changelog>' })"
    Write-Host "文件显示名   : $DisplayName (v$ModVersion, category=$Category)"
    Write-Host "同步主页版本 : $UpdateModVersion | 归档旧文件: $ArchiveExisting"

    if ($IsDryRun) {
        $keyState = if ($ApiKey) { "已配置 (长度 $($ApiKey.Length))" } else { "未配置" }
        Write-Host "[DryRun] API Key 状态: $keyState" -ForegroundColor Yellow
        Write-Host "[DryRun] 跳过调用 Nexus Mods v3 API 上传流程。" -ForegroundColor Yellow
        return
    }

    Add-Type -AssemblyName System.Net.Http

    $zipBytes = [System.IO.File]::ReadAllBytes($ZipPath)
    $md5Provider = [System.Security.Cryptography.MD5]::Create()
    try {
        $md5Bytes = $md5Provider.ComputeHash($zipBytes)
    }
    finally {
        $md5Provider.Dispose()
    }
    $md5Hex = ([System.BitConverter]::ToString($md5Bytes) -replace "-", "").ToLowerInvariant()

    $handler = New-Object System.Net.Http.HttpClientHandler
    $client = New-Object System.Net.Http.HttpClient($handler)
    $client.Timeout = [TimeSpan]::FromMinutes(10)
    $client.DefaultRequestHeaders.UserAgent.ParseAdd("ShowMore-PublishScript/1.0")

    try {
        # 1. 创建上传会话
        Write-Host "1/5 创建 Nexus 上传会话..."
        $createUploadBody = [ordered]@{
            size_bytes = [int64]$zipBytes.Length
            filename   = $zipInfo.Name
            md5        = $md5Hex
        }
        $uploadResp = Invoke-NexusJsonRequest -Client $client -Method "POST" -Url "$ApiBase/uploads" -ApiKey $ApiKey -Body $createUploadBody
        $uploadData = if ($null -ne $uploadResp.data) { $uploadResp.data } else { $uploadResp }
        $uploadId = [string]$uploadData.id
        $presignedUrl = [string]$uploadData.presigned_url

        if (-not $uploadId -or -not $presignedUrl) {
            throw "创建上传会话返回异常，缺少 id 或 presigned_url：$($uploadResp | ConvertTo-Json -Depth 10)"
        }
        Write-Host "    upload_id = $uploadId"

        # 2. 直传文件到预签名 URL
        Write-Host "2/5 上传压缩包到对象存储..."
        $putReq = New-Object System.Net.Http.HttpRequestMessage([System.Net.Http.HttpMethod]::Put, $presignedUrl)
        $byteContent = New-Object System.Net.Http.ByteArrayContent(, $zipBytes)
        $byteContent.Headers.ContentMD5 = $md5Bytes
        if ($presignedUrl -match "X-Amz-SignedHeaders=[^&]*content-disposition") {
            $byteContent.Headers.TryAddWithoutValidation("Content-Disposition", "attachment; filename=`"$($zipInfo.Name)`"") | Out-Null
        }
        if ($presignedUrl -match "X-Amz-SignedHeaders=[^&]*content-type") {
            $byteContent.Headers.ContentType = [System.Net.Http.Headers.MediaTypeHeaderValue]::Parse("application/octet-stream")
        }
        $putReq.Content = $byteContent

        $putResp = $client.SendAsync($putReq).GetAwaiter().GetResult()
        if (-not $putResp.IsSuccessStatusCode) {
            $errText = $putResp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
            throw "上传到预签名 URL 失败 -> HTTP $([int]$putResp.StatusCode) $($putResp.ReasonPhrase)`n$errText"
        }

        # 3. 结束上传会话
        Write-Host "3/5 提交上传完成（finalise）..."
        Invoke-NexusJsonRequest -Client $client -Method "POST" -Url "$ApiBase/uploads/$uploadId/finalise" -ApiKey $ApiKey | Out-Null

        # 4. 轮询等待后台校验完成变为 available
        Write-Host "4/5 等待 Nexus 后台处理校验..."
        $deadline = (Get-Date).AddSeconds($PollTimeoutSeconds)
        $ready = $false
        while ((Get-Date) -lt $deadline) {
            $statusResp = Invoke-NexusJsonRequest -Client $client -Method "GET" -Url "$ApiBase/uploads/$uploadId" -ApiKey $ApiKey
            $statusData = if ($null -ne $statusResp.data) { $statusResp.data } else { $statusResp }
            $state = [string]$statusData.state

            if ($state -eq "available") {
                $ready = $true
                break
            }
            if ($state -in @("failed", "error", "expired", "aborted")) {
                throw "Nexus 后台处理上传失败，当前状态: $state`n$($statusResp | ConvertTo-Json -Depth 10)"
            }
            Write-Host "    当前状态: $state，2 秒后重试..."
            Start-Sleep -Seconds 2
        }
        if (-not $ready) {
            throw "等待 Nexus 上传变为 available 超时（>${PollTimeoutSeconds}s），upload_id=$uploadId"
        }

        # 5. 创建新文件版本
        Write-Host "5/5 发布新版本到文件链 (file_id=$FileId)..."
        $versionBody = [ordered]@{
            upload_id             = $uploadId
            name                  = $DisplayName
            version               = $ModVersion
            file_category         = $Category
            update_mod_version    = $UpdateModVersion
            archive_existing_file = $ArchiveExisting
        }
        if ($FileDescription) {
            $versionBody["description"] = $FileDescription
        }

        $verResp = Invoke-NexusJsonRequest -Client $client -Method "POST" -Url "$ApiBase/mod-files/$FileId/versions" -ApiKey $ApiKey -Body $versionBody
        $verData = if ($null -ne $verResp.data) { $verResp.data } else { $verResp }
        Write-Host "    已创建版本，返回 ID: $($verData.id)"

        # 6. 可选：推送 Changelog
        if ($Note -and $ModId) {
            Write-Host "正在推送 Changelog 到 mod_id=$ModId..."
            $changelogBody = [ordered]@{
                version   = $ModVersion
                changelog = $Note
            }
            Invoke-NexusJsonRequest -Client $client -Method "POST" -Url "$ApiBase/mods/$ModId/changelogs" -ApiKey $ApiKey -Body $changelogBody | Out-Null
            Write-Host "    Changelog 已同步。"
        }
        elseif ($Note -and -not $ModId) {
            Write-Warning "提供了 ChangeNote 但未配置 NexusModId，已跳过推送 N网 Changelog。"
        }

        Write-Host "[Nexus Mods (N网)] 发布成功！" -ForegroundColor Green
    }
    finally {
        $client.Dispose()
        $handler.Dispose()
    }
}

function Publish-ToGitHub {
    param(
        [string]$ZipPath,
        [string]$ModVersion,
        [string]$TagPrefix,
        [string]$Note,
        [bool]$IsDryRun
    )

    Write-Host ""
    Write-Host "========== [GitHub Release] ==========" -ForegroundColor Cyan

    $tag = "$TagPrefix$ModVersion"
    $releaseNote = if ($Note) { $Note } else { "Release $tag" }

    if ($IsDryRun) {
        Write-Host "[DryRun] 跳过执行: gh release create $tag `"$ZipPath`" --title `"$tag`" --notes ..." -ForegroundColor Yellow
        return
    }

    & gh release create $tag $ZipPath --title $tag --notes $releaseNote
    if ($LASTEXITCODE -ne 0) {
        throw "gh release create 失败，退出码 $LASTEXITCODE"
    }
    Write-Host "[GitHub Release] 发布成功 ($tag)！" -ForegroundColor Green
}

# ==================== 1. 读取版本与更新日志 ====================
$manifestPath = Join-Path $PSScriptRoot "CardReminder.json"
$manifestObj = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json

if ($Version) {
    if ($Version -notmatch '^[a-zA-Z0-9.-]+$') {
        throw "版本号 '$Version' 格式不合法（仅允许字母、数字、点、连字符，以兼容 N网 API）。"
    }
    if ($manifestObj.version -ne $Version) {
        if ($DryRun) {
            Write-Host "[DryRun] 将更新 CardReminder.json 版本号: $($manifestObj.version) -> $Version"
        }
        else {
            $manifestObj.version = $Version
            Write-Utf8NoBom -Path $manifestPath -Content (($manifestObj | ConvertTo-Json -Depth 10) + "`n")
            Write-Host "已更新 CardReminder.json 版本号为: $Version"
        }
    }
    $resolvedVersion = $Version
}
else {
    $resolvedVersion = [string]$manifestObj.version
}

if ($ChangeNoteFile) {
    if (-not (Test-Path -LiteralPath $ChangeNoteFile)) {
        throw "找不到更新日志文件: $ChangeNoteFile"
    }
    $ChangeNote = (Get-Content -LiteralPath $ChangeNoteFile -Raw -Encoding UTF8).Trim()
}

$workspaceDir = Join-Path $PSScriptRoot "workshop"
$workshopJsonPath = Join-Path $workspaceDir "workshop.json"
if (-not $ChangeNote -and (Test-Path -LiteralPath $workshopJsonPath)) {
    $wsFallback = Get-Content -LiteralPath $workshopJsonPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($wsFallback.changeNote) {
        $ChangeNote = [string]$wsFallback.changeNote
    }
}

# ==================== 2. 发布前配置检查（避免发一半失败） ====================
Write-Host "========================================"
Write-Host "发布版本 : $resolvedVersion ($Configuration)"
Write-Host "目标平台 : $($normalizedTargets -join ', ')"
Write-Host "更新说明 : $(if ($ChangeNote) { ($ChangeNote -split "`r?`n")[0] } else { '<无>' })"
if ($DryRun) { Write-Host "运行模式 : DryRun（仅构建打包和校验，不实际上传）" -ForegroundColor Yellow }
Write-Host "========================================"

$errors = New-Object System.Collections.Generic.List[string]

if ($normalizedTargets.Contains("Steam")) {
    if (-not $UploaderExe -or -not (Test-Path -LiteralPath $UploaderExe)) {
        $errors.Add("Steam: 找不到官方上传工具 ModUploader.exe（请在 build.local.ps1 / publish.local.ps1 配置 `$UploaderExe，或设置环境变量 STS2_MOD_UPLOADER）。")
    }
    if (-not (Test-Path -LiteralPath $workshopJsonPath)) {
        $errors.Add("Steam: 找不到 $workshopJsonPath。")
    }
}

if ($normalizedTargets.Contains("Nexus")) {
    $resolvedNexusFileName = $NexusFileName.Replace("{version}", $resolvedVersion)
    if ($resolvedNexusFileName.Length -gt 50 -or $resolvedNexusFileName -notmatch "^[a-zA-Z0-9 _'().-]+$") {
        $errors.Add("Nexus: NexusFileName '$resolvedNexusFileName' 不符合 N网规则（最多 50 字符，仅允许英文/数字/空格/_'().-）。")
    }
    if ($resolvedVersion.Length -gt 50 -or $resolvedVersion -notmatch '^[a-zA-Z0-9.-]+$') {
        $errors.Add("Nexus: 版本号 '$resolvedVersion' 不符合 N网规则（仅允许英文/数字/./-）。")
    }
    if ($NexusFileDescription -and $NexusFileDescription.Length -gt 255) {
        $errors.Add("Nexus: NexusFileDescription 不能超过 255 个字符。")
    }
    if (-not $DryRun) {
        if (-not $NexusApiKey) {
            $errors.Add("Nexus: 缺少 API Key（请在 publish.local.ps1 配置 `$NexusApiKey，或设置环境变量 NEXUSMODS_API_KEY）。")
        }
        if (-not $NexusFileId) {
            $errors.Add("Nexus: 缺少 File ID（请先在 N网手动创建 Mod 并上传首个文件后，在 publish.local.ps1 配置 `$NexusFileId 或环境变量 NEXUSMODS_FILE_ID）。")
        }
    }
}

if ($normalizedTargets.Contains("GitHub")) {
    if (-not (Get-Command gh -ErrorAction SilentlyContinue)) {
        $errors.Add("GitHub: 找不到 gh CLI（请安装 GitHub CLI 并执行 gh auth login）。")
    }
}

if ($errors.Count -gt 0) {
    Write-Host ""
    Write-Host "发布前检查未通过，请先补齐以下配置：" -ForegroundColor Red
    foreach ($e in $errors) {
        Write-Host "  - $e" -ForegroundColor Red
    }
    throw "发布已中止。"
}

# ==================== 3. 构建与打包 ====================
$distRoot = Join-Path $PSScriptRoot "dist"
$pkgDir = Join-Path $distRoot "CardReminder-$resolvedVersion"

if (-not $SkipBuild) {
    Write-Host ""
    Write-Host "========== [构建与打包] ==========" -ForegroundColor Cyan
    & (Join-Path $PSScriptRoot "build.ps1") -Configuration $Configuration -Package
}

if (-not (Test-Path -LiteralPath $pkgDir)) {
    throw "找不到打包目录: $pkgDir（如使用了 -SkipBuild，请先执行一次 build.ps1 -Package）。"
}

# 为 N网 / GitHub 生成符合 STS2 规范的压缩包（默认包含 CardReminder/ 目录层）
$nexusZipPath = Join-Path $distRoot "CardReminder-$resolvedVersion-nexus.zip"
if ($normalizedTargets.Contains("Nexus") -or $normalizedTargets.Contains("GitHub")) {
    $packageFiles = if ($Configuration -eq "Release") {
        @("CardReminder.dll", "CardReminder.json")
    }
    else {
        @("CardReminder.dll", "CardReminder.pdb", "CardReminder.json")
    }

    $entryPrefix = switch ($NexusZipLayout) {
        "Folder"     { "CardReminder" }
        "ModsFolder" { "mods/CardReminder" }
        "Flat"       { "" }
    }
    New-CleanZip -SourceDir $pkgDir -FileNames $packageFiles -DestinationZip $nexusZipPath -EntryPrefix $entryPrefix
}

# ==================== 4. 按目标平台依次发布 ====================
if ($normalizedTargets.Contains("Steam")) {
    Publish-ToSteam `
        -PkgDir $pkgDir `
        -WorkspaceDir $workspaceDir `
        -WorkshopJsonPath $workshopJsonPath `
        -Note $ChangeNote `
        -UploaderPath $UploaderExe `
        -IsDryRun ([bool]$DryRun)
}

if ($normalizedTargets.Contains("Nexus")) {
    Publish-ToNexus `
        -ZipPath $nexusZipPath `
        -ModVersion $resolvedVersion `
        -Note $ChangeNote `
        -ApiKey $NexusApiKey `
        -FileId $NexusFileId `
        -ModId $NexusModId `
        -DisplayName $resolvedNexusFileName `
        -Category $NexusCategory `
        -FileDescription $NexusFileDescription `
        -UpdateModVersion ([bool]$NexusUpdateModVersion) `
        -ArchiveExisting ([bool]$NexusArchiveExisting) `
        -ApiBase $NexusApiBase `
        -PollTimeoutSeconds $NexusPollTimeoutSeconds `
        -IsDryRun ([bool]$DryRun)
}

if ($normalizedTargets.Contains("GitHub")) {
    Publish-ToGitHub `
        -ZipPath $nexusZipPath `
        -ModVersion $resolvedVersion `
        -TagPrefix $GitHubTagPrefix `
        -Note $ChangeNote `
        -IsDryRun ([bool]$DryRun)
}

Write-Host ""
if ($DryRun) {
    Write-Host "DryRun 检查完成，未执行实际上传。" -ForegroundColor Yellow
}
else {
    Write-Host "所有目标平台 ($($normalizedTargets -join ', ')) 已发布完成！" -ForegroundColor Green
}
