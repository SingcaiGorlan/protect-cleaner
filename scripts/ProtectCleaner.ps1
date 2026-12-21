<#
.SYNOPSIS
    ProtectCleaner - 通用顽固服务 / 自保护组件清理脚本（Windows PowerShell 5.1+）。

.DESCRIPTION
    按“停止 → 杀进程 → 禁用 → 删除服务 → 清理注册表 → 删除文件（失败则重启后删除）”
    的顺序清理指定的服务或内核驱动。自动通过 UAC 提权。

.PARAMETER Service
    一个或多个 SCM 服务名（注册表 HKLM\SYSTEM\CurrentControlSet\Services\ 下的键名），
    例如 AlibabaProtect、AliPaladin。

.PARAMETER Path
    服务删除后要一并删除的文件或目录（可选，可多个）。

.PARAMETER ProcessName
    额外需要结束的进程名（不带 .exe，可多个）。

.PARAMETER LogPath
    日志路径，默认 桌面\protect-cleaner-cleanup.log。

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\ProtectCleaner.ps1 -Service AlibabaProtect,AliPaladin `
        -Path 'C:\Program Files (x86)\AlibabaProtect' -ProcessName AlibabaProtect
#>
param(
    [string[]]$Service = @(),
    [string[]]$Path = @(),
    [string[]]$ProcessName = @(),
    [string]$LogPath = (Join-Path ([Environment]::GetFolderPath('Desktop')) 'protect-cleaner-cleanup.log'),
    [switch]$NoElevate
)

$ErrorActionPreference = 'Continue'

# ---------- 日志 ----------
function Write-Log {
    param([string]$Message)
    $line = "[{0}] {1}" -f (Get-Date).ToString('HH:mm:ss'), $Message
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}

# ---------- 提权 ----------
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
$isAdmin = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    if ($NoElevate) {
        Write-Log "未以管理员身份运行，且指定了 -NoElevate，退出。"
        exit 2
    }
    Write-Log "当前非管理员，正在请求 UAC 提权..."
    $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-NoElevate',
                 '-LogPath', "`"$LogPath`"")
    if ($Service.Count -gt 0) { $argList += @('-Service', (($Service | ForEach-Object { "`"$_`"" }) -join ',')) }
    if ($Path.Count -gt 0) { $argList += @('-Path', (($Path | ForEach-Object { "`"$_`"" }) -join ',')) }
    if ($ProcessName.Count -gt 0) { $argList += @('-ProcessName', (($ProcessName | ForEach-Object { "`"$_`"" }) -join ',')) }
    try {
        Start-Process powershell.exe -Verb RunAs -ArgumentList $argList -Wait
    } catch {
        Write-Log "提权失败（用户取消或 UAC 被拒绝）: $($_.Exception.Message)"
        exit 3
    }
    exit 0
}

# ---------- 重启后删除支持 ----------
if (-not ('NativeMethods' -as [type])) {
    Add-Type -Namespace Win32 -Name NativeMethods -MemberDefinition @'
[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
public static extern bool MoveFileEx(string lpExistingFileName, string lpNewFileName, int dwFlags);
'@
}

function Schedule-RebootDelete {
    param([string]$TargetPath)
    try {
        $ok = [Win32.NativeMethods]::MoveFileEx($TargetPath, $null, 4)  # MOVEFILE_DELAY_UNTIL_REBOOT
        if ($ok) { Write-Log "  已计划重启后删除: $TargetPath" }
        else { Write-Log "  计划重启后删除失败 (Win32 $([Runtime.InteropServices.Marshal]::GetLastWin32Error())): $TargetPath" }
        return $ok
    } catch {
        Write-Log "  计划重启后删除异常: $($_.Exception.Message)"
        return $false
    }
}

function Get-ServiceImagePath {
    param([string]$Name)
    $key = "HKLM:\SYSTEM\CurrentControlSet\Services\$Name"
    if (-not (Test-Path -LiteralPath $key)) { return $null }
    $raw = (Get-ItemProperty -LiteralPath $key -ErrorAction SilentlyContinue).ImagePath
    if (-not $raw) { return $null }
    return $raw
}

function Resolve-ImagePath {
    param([string]$Raw)
    if (-not $Raw) { return '' }
    $s = $Raw.Trim()
    if ($s.StartsWith('\??\')) { $s = $s.Substring(4) }
    $s = [Environment]::ExpandEnvironmentVariables($s)
    if ($s.StartsWith('\SystemRoot\')) { $s = Join-Path $env:SystemRoot $s.Substring(12) }
    elseif ($s -match '^(?i)(system32|syswow64)\\') { $s = Join-Path $env:SystemRoot $s }
    if ($s.StartsWith('"')) {
        $q = $s.IndexOf('"', 1)
        if ($q -gt 0) { $s = $s.Substring(1, $q - 1) }
    } else {
        $exe = $s.IndexOf('.exe', [StringComparison]::OrdinalIgnoreCase)
        $sys = $s.IndexOf('.sys', [StringComparison]::OrdinalIgnoreCase)
        if ($exe -gt 0 -and ($sys -lt 0 -or $exe -lt $sys)) { $s = $s.Substring(0, $exe + 4) }
        elseif ($sys -gt 0) { $s = $s.Substring(0, $sys + 4) }
        else { $sp = $s.IndexOf(' '); if ($sp -gt 0) { $s = $s.Substring(0, $sp) } }
    }
    return $s
}

function Remove-TargetPath {
    param([string]$TargetPath)
    if (-not (Test-Path -LiteralPath $TargetPath)) {
        Write-Log "  路径不存在，跳过: $TargetPath"
        return $true
    }
    try {
        Remove-Item -LiteralPath $TargetPath -Recurse -Force -ErrorAction Stop
        Write-Log "  已删除: $TargetPath"
        return $true
    } catch {
        Write-Log "  直接删除失败: $($_.Exception.Message)（尝试接管所有权）"
    }
    try {
        $isDir = Test-Path -LiteralPath $TargetPath -PathType Container
        if ($isDir) {
            & takeown.exe /F $TargetPath /A /R /D Y 2>$null | Out-Null
            & icacls.exe $TargetPath /grant '*S-1-5-32-544:F' /T /C /Q 2>$null | Out-Null
        } else {
            & takeown.exe /F $TargetPath /A 2>$null | Out-Null
            & icacls.exe $TargetPath /grant '*S-1-5-32-544:F' /C /Q 2>$null | Out-Null
        }
        Remove-Item -LiteralPath $TargetPath -Recurse -Force -ErrorAction Stop
        Write-Log "  已删除（接管所有权后）: $TargetPath"
        return $true
    } catch {
        Write-Log "  接管所有权后仍无法删除: $($_.Exception.Message)"
    }
    # 仍被占用/加载：重启后删除
    if (Test-Path -LiteralPath $TargetPath -PathType Leaf) {
        Schedule-RebootDelete -TargetPath $TargetPath | Out-Null
    } else {
        $n = 0
        Get-ChildItem -LiteralPath $TargetPath -Recurse -File -Force -ErrorAction SilentlyContinue | ForEach-Object {
            if (Schedule-RebootDelete -TargetPath $_.FullName) { $n++ }
        }
        if (Schedule-RebootDelete -TargetPath $TargetPath) { $n++ }
        Write-Log "  路径被占用，已计划重启后删除 $n 项: $TargetPath"
    }
    return $false
}

Write-Log "================ 清理开始 (isAdmin=$isAdmin) ================"

# ---------- 本次要清理的服务 ----------
$targets = @($Service | Where-Object { $_ })
if ($targets.Count -eq 0) {
    Write-Log "未指定 -Service，退出。"
    exit 0
}

# ---------- 1. 停止 + 禁用 + 删除服务，并结束关联进程 ----------
$killedPids = @{}
foreach ($svcName in $targets) {
    Write-Log "--- 服务: $svcName ---"
    $svcKey = "HKLM:\SYSTEM\CurrentControlSet\Services\$svcName"
    $image = Get-ServiceImagePath -Name $svcName
    $exePath = if ($image) { Resolve-ImagePath -Raw $image } else { '' }
    if ($image) { Write-Log "  ImagePath: $image  =>  $exePath" }

    $svc = Get-Service -Name $svcName -ErrorAction SilentlyContinue
    if ($svc) {
        if ($svc.Status -ne 'Stopped') {
            try { Stop-Service -Name $svcName -Force -ErrorAction Stop; Write-Log "  服务已停止" }
            catch { Write-Log "  Stop-Service 未成功: $($_.Exception.Message)" }
            Start-Sleep -Milliseconds 400
        }
    } else {
        Write-Log "  SCM 中未找到该服务（可能已被标记删除或仅剩注册表项）"
    }

    # 关联进程：按可执行文件名 + 指定 ProcessName
    $names = New-Object System.Collections.Generic.HashSet[string]([StringComparer]::OrdinalIgnoreCase)
    if ($exePath -match '(?i)\.exe$') { [void]$names.Add([IO.Path]::GetFileNameWithoutExtension($exePath)) }
    foreach ($pn in $ProcessName) { if ($pn) { [void]$names.Add($pn) } }

    if ($names.Count -gt 0) {
        $procs = Get-Process -ErrorAction SilentlyContinue | Where-Object { $names.Contains($_.ProcessName) }
        foreach ($p in $procs) {
            if ($killedPids.ContainsKey($p.Id)) { continue }
            try {
                Stop-Process -Id $p.Id -Force -ErrorAction Stop
                $killedPids[$p.Id] = $true
                Write-Log "  已结束进程 PID $($p.Id) ($($p.ProcessName))"
            } catch {
                Write-Log "  无法结束进程 PID $($p.Id) ($($p.ProcessName)): $($_.Exception.Message)"
            }
        }
    }

    if (Test-Path -LiteralPath $svcKey) {
        try { Set-ItemProperty -LiteralPath $svcKey -Name Start -Value 4 -ErrorAction Stop; Write-Log "  注册表 Start 已设为 4 (禁用)" } catch { }
    }
    & sc.exe config $svcName start= disabled 2>&1 | Out-Null
    $delOut = & sc.exe delete $svcName 2>&1
    Write-Log "  sc delete $svcName => $($delOut -join ' ')"

    if (Test-Path -LiteralPath $svcKey) {
        try {
            Remove-Item -LiteralPath $svcKey -Recurse -Force -ErrorAction Stop
            Write-Log "  已删除服务注册表项"
        } catch {
            Write-Log "  删除服务注册表项失败: $($_.Exception.Message)"
        }
    }
}

# ---------- 2. 删除文件 ----------
$rebootNeeded = $false
$allPaths = New-Object System.Collections.Generic.List[string]
foreach ($p in $Path) { if ($p) { $allPaths.Add($p) } }
if ($allPaths.Count -eq 0) {
    # 未显式给 Path 时，自动清理服务 ImagePath 所在目录（若是独立安装目录）
    foreach ($svcName in $targets) {
        $img = Get-ServiceImagePath -Name $svcName
        if (-not $img) { continue }
        $exe = Resolve-ImagePath -Raw $img
        if ($exe -and (Test-Path -LiteralPath $exe)) {
            $dir = Split-Path -Parent $exe
            if ($dir -and $dir -notmatch '(?i)^[A-Z]:\\Windows(\\|$)') { $allPaths.Add($dir) }
        }
    }
}

Write-Log "--- 文件清理 ---"
foreach ($p in $allPaths) {
    $ok = Remove-TargetPath -TargetPath $p
    if (-not $ok) { $rebootNeeded = $true }
}

# ---------- 3. 结果检查 ----------
Write-Log "--- 结果检查 ---"
foreach ($svcName in $targets) {
    $svc = Get-Service -Name $svcName -ErrorAction SilentlyContinue
    $state = if ($svc) { $svc.Status } else { 'NotFound' }
    $keyExists = Test-Path -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$svcName"
    Write-Log "  ${svcName}: SCM=$state  注册表项=$keyExists"
    if ($keyExists) { $rebootNeeded = $true }
}
foreach ($p in $allPaths) {
    $exists = Test-Path -LiteralPath $p
    Write-Log "  路径 ${p}: 仍存在=$exists"
    if ($exists) { $rebootNeeded = $true }
}
Write-Log "  isAdmin=$isAdmin"
if ($rebootNeeded) {
    Write-Log "存在需要重启才能删除的驱动/文件：请重启电脑，重启后再次运行本脚本或验证脚本确认。"
} else {
    Write-Log "清理完成，无残留。"
}
Write-Log "日志文件: $LogPath"
