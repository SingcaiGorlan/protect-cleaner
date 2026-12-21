<#
.SYNOPSIS
    ProtectCleaner 更新发布脚本（发布-订阅模式的“发布端”）。

.DESCRIPTION
    1. 以指定版本号发布 WPF 界面（dotnet publish，版本号写入程序集）
    2. 打包 bin\ui 为 ProtectCleaner-<Version>-win-x64.zip
    3. 计算 SHA-256 / 大小，读取并合并 update-manifest.json 中对应频道（stable / beta）
    4. 输出到 -OutDir（默认 dist\），把该目录内容上传到任意静态 HTTP(S) 主机即可

    客户端（ProtectCleaner 界面 → “检查更新”）订阅 update-manifest.json 地址与频道：
    发现清单版本号高于本地程序集版本时，下载 zip、校验 SHA-256、解压到
    %LOCALAPPDATA%\ProtectCleaner\update\staging 并生成应用脚本，重启后替换文件。

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\Publish-Update.ps1 `
        -Version 1.1.0 -Channel stable -BaseUrl https://example.com/protect-cleaner `
        -Notes "新增 Everything 风格界面与联网更新"
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$Version,

    [ValidateSet('stable', 'beta')]
    [string]$Channel = 'stable',

    [Parameter(Mandatory = $true)]
    [string]$BaseUrl,

    [string]$Notes = '',
    [string]$OutDir = '',
    [string]$Configuration = 'Release',
    [string]$UiDir = '',
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $OutDir) { $OutDir = Join-Path $root 'dist' }

if ($Version -notmatch '^\d+\.\d+\.\d+([\.\-][0-9A-Za-z\.\-]+)?$') {
    throw "版本号格式无效：$Version（示例：1.1.0）"
}

if (-not $UiDir) { $UiDir = Join-Path $root 'bin\ui' }
$uiDir = $UiDir
$uiProj = Join-Path $root 'ui\ProtectCleaner.Ui.csproj'

$cliProj = Join-Path $root 'cli\ProtectCleaner.Cli.csproj'
if (-not $SkipBuild) {
    Write-Host "[1/4] dotnet publish UI + CLI (Version=$Version) ..."
    & dotnet publish $uiProj -c $Configuration -o $uiDir "-p:Version=$Version" --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish UI 失败 ($LASTEXITCODE)" }
    & dotnet publish $cliProj -c $Configuration -o $uiDir "-p:Version=$Version" --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish CLI (pctl) 失败 ($LASTEXITCODE)" }
    $shellProj = Join-Path $root 'shell\PclShell.csproj'
    if (Test-Path $shellProj) {
        $shellOut = Join-Path $uiDir 'shell'
        & dotnet publish $shellProj -c $Configuration -o $shellOut --nologo
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish PclSearch 失败 ($LASTEXITCODE)" }
    }
} else {
    Write-Host "[1/4] 跳过构建（-SkipBuild），使用现有 $uiDir"
}

if (-not (Test-Path (Join-Path $uiDir 'ProtectCleaner.exe'))) {
    throw "未找到 $uiDir\ProtectCleaner.exe，请先构建或去掉 -SkipBuild"
}

# 将 Rust 核心 CLI（pcl.exe：文件索引 + Everything 式查询）一并打入便携包
$pclExe = Join-Path $root 'core\target\x86_64-pc-windows-gnu\release\pcl.exe'
if (Test-Path $pclExe) {
    Copy-Item -LiteralPath $pclExe -Destination (Join-Path $uiDir 'pcl.exe') -Force
    $shellDir = Join-Path $uiDir 'shell'
    if (Test-Path $shellDir) { Copy-Item -LiteralPath $pclExe -Destination (Join-Path $shellDir 'pcl.exe') -Force }
}

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$zipName = "ProtectCleaner-$Version-win-x64.zip"
$zipPath = Join-Path $OutDir $zipName

Write-Host "[2/4] 打包 $zipName ..."
if (Test-Path $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
Compress-Archive -Path (Join-Path $uiDir '*') -DestinationPath $zipPath -CompressionLevel Optimal

Write-Host "[3/5] 计算 SHA-256（便携版） ..."
$hash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
$size = (Get-Item -LiteralPath $zipPath).Length
$base = $BaseUrl.TrimEnd('/')
$url = $base + '/' + $zipName
$released = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')

$assets = @()
$assets += [pscustomobject]@{ rid = 'win-x64'; file = $zipName; url = $url; sha256 = $hash; size = $size }

# ---- 安装版（Setup EXE，内嵌便携 zip 负载） ----
$setupName = "ProtectCleaner-Setup-$Version-win-x64.exe"
$setupPath = Join-Path $OutDir $setupName
if (-not $SkipBuild) {
    $instProj = Join-Path $root 'installer\ProtectCleaner.Installer.csproj'
    $instOut = Join-Path $root 'installer\out'
    Write-Host "[4/5] 构建安装版 $setupName ..."
    if (Test-Path $instOut) { Remove-Item -Recurse -Force $instOut }
    & dotnet publish $instProj -c $Configuration -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        "-p:PayloadZip=$zipPath" "-p:Version=$Version" -o $instOut --nologo
    if ($LASTEXITCODE -ne 0) { throw "安装器构建失败 ($LASTEXITCODE)" }
    Copy-Item -LiteralPath (Join-Path $instOut 'ProtectCleanerSetup.exe') -Destination $setupPath -Force
}
if (Test-Path $setupPath) {
    Write-Host "[4/5] 计算 SHA-256（安装版） ..."
    $setupHash = (Get-FileHash -LiteralPath $setupPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $setupSize = (Get-Item -LiteralPath $setupPath).Length
    $assets += [pscustomobject]@{ rid = 'win-x64-setup'; file = $setupName; url = ($base + '/' + $setupName); sha256 = $setupHash; size = $setupSize }
}

$manifestPath = Join-Path $OutDir 'update-manifest.json'
$manifest = $null
if (Test-Path $manifestPath) {
    try { $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json } catch { $manifest = $null }
}
if ($null -eq $manifest) {
    $manifest = [pscustomobject]@{ schema = 1; channels = [pscustomobject]@{} }
}
if ($null -eq $manifest.channels) { $manifest | Add-Member -NotePropertyName channels -NotePropertyValue ([pscustomobject]@{}) -Force }

$channelObj = [pscustomobject]@{
    version  = $Version
    released = $released
    notes    = $Notes
    assets   = @($assets)
}
$manifest.channels | Add-Member -NotePropertyName $Channel -NotePropertyValue $channelObj -Force

Write-Host "[5/5] 写入 $manifestPath ..."
$json = $manifest | ConvertTo-Json -Depth 8
[IO.File]::WriteAllText($manifestPath, $json, (New-Object System.Text.UTF8Encoding($false)))

Write-Host ''
Write-Host '发布完成：'
Write-Host ("  便携版 : {0}  ({1:N0} 字节)" -f $zipPath, $size)
if (Test-Path $setupPath) { Write-Host ("  安装版 : {0}  ({1:N0} 字节)" -f $setupPath, (Get-Item $setupPath).Length) }
Write-Host ("  SHA256 : {0}" -f $hash)
Write-Host ("  清单   : {0}" -f $manifestPath)
Write-Host ("  频道   : {0}  version={1}" -f $Channel, $Version)
Write-Host ("  下载地址: {0}" -f $url)
Write-Host ''
Write-Host '下一步：把 OutDir 下的 zip 和 update-manifest.json 上传到静态站点（或本地测试用 `python -m http.server`）。'
