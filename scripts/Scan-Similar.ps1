<#
.SYNOPSIS
    扫描系统中可能具备自保护 / 常驻 / 非微软签名的服务、内核驱动与进程。

.OUTPUTS
    文本报告，同时写入 -OutFile（默认 桌面\similar-protect-scan.txt）。
#>
param(
    [string]$OutFile = (Join-Path ([Environment]::GetFolderPath('Desktop')) 'similar-protect-scan.txt')
)

$ErrorActionPreference = 'SilentlyContinue'
$lines = New-Object System.Collections.Generic.List[string]
$rx = 'Alibaba|AliPaladin|HoYo|mihoyo|TenTP|TenProtect|ACE-|AntiCheat|SGuard|npgg|QQProtect|QQPC|360|Kingsoft|ksafe|NetEase|netease|SGuard|Baidu|Xunlei|WPS|Sogou|Ludashi|Genie|iQIYI|Alipay|Aliedr|qutmdrv|Huorong|sysdiag|EasyAntiCheat|BEService|vgk|Vanguard|BattlEye|faceit|ESEA|TPGame|MhyProtect'

function Get-SignerName {
    param([string]$Path)
    if (-not $Path) { return '' }
    $q = $Path.Trim('"') -replace '^\\\?\?\\', '' -replace '^\\SystemRoot\\', ($env:SystemRoot + '\')
    $sig = Get-AuthenticodeSignature -LiteralPath $q
    if ($sig.SignerCertificate) { return ($sig.SignerCertificate.Subject -replace '^CN=([^,]+).*', '$1') }
    return ''
}

$lines.Add('===== 1. 已知自保护 / 反作弊 / 国产常驻 家族匹配（服务 + 驱动） =====')
foreach ($s in (Get-CimInstance Win32_Service)) {
    if ($s.Name -match $rx -or $s.DisplayName -match $rx -or $s.PathName -match $rx) {
        $signer = Get-SignerName -Path ($s.PathName -replace '^"([^"]+)".*$', '$1' -replace '^([A-Za-z]:\\[^ ]+).*$', '$1')
        $lines.Add(("SVC  {0,-30} {1,-8} {2,-8} signer={3,-34} {4}" -f $s.Name, $s.StartMode, $s.State, $signer, $s.PathName))
    }
}
foreach ($d in (Get-CimInstance Win32_SystemDriver)) {
    if ($d.Name -match $rx -or $d.PathName -match $rx) {
        $signer = Get-SignerName -Path $d.PathName
        $lines.Add(("DRV  {0,-30} {1,-8} {2,-8} signer={3,-34} {4}" -f $d.Name, $d.StartMode, $d.State, $signer, $d.PathName))
    }
}

$lines.Add('')
$lines.Add('===== 2. 运行中/自动启动 的非 Microsoft 签名内核驱动 =====')
foreach ($d in (Get-CimInstance Win32_SystemDriver | Where-Object { $_.State -eq 'Running' -or $_.StartMode -eq 'Auto' })) {
    $signer = Get-SignerName -Path $d.PathName
    if ($signer -notmatch 'Microsoft') {
        $lines.Add(("DRV  {0,-26} {1,-8} {2,-8} signer={3,-34} {4}" -f $d.Name, $d.StartMode, $d.State, $signer, $d.PathName))
    }
}

$lines.Add('')
$lines.Add('===== 3. 运行中、从非 Windows 目录启动、非 Microsoft 签名的进程 =====')
foreach ($p in (Get-CimInstance Win32_Process | Where-Object { $_.ExecutablePath })) {
    if ($p.ExecutablePath -match '^C:\\Windows\\') { continue }
    $signer = Get-SignerName -Path $p.ExecutablePath
    if ($signer -notmatch 'Microsoft') {
        $lines.Add(("{0,-6} {1,-30} signer={2,-28} {3}" -f $p.ProcessId, $p.Name, $signer, $p.ExecutablePath))
    }
}

$lines.Add('')
$lines.Add('===== 4. 非微软签名、运行中/自动启动的 Win32 服务 =====')
foreach ($s in (Get-CimInstance Win32_Service | Where-Object { $_.State -eq 'Running' -or $_.StartMode -eq 'Auto' })) {
    $exe = $s.PathName -replace '^"([^"]+)".*$', '$1' -replace '^([A-Za-z]:\\[^ ]+\.exe).*$', '$1'
    if ($exe -notmatch '^[A-Za-z]:\\') { continue }
    if ($exe -match '^C:\\Windows\\') { continue }
    $signer = Get-SignerName -Path $exe
    if ($signer -notmatch 'Microsoft') {
        $lines.Add(("SVC  {0,-26} {1,-8} {2,-8} signer={3,-30} {4}" -f $s.Name, $s.StartMode, $s.State, $signer, $exe))
    }
}

$lines | Set-Content -LiteralPath $OutFile -Encoding UTF8
$lines -join "`n"
Write-Host "报告已写入: $OutFile"
