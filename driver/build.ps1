param(
    [string]$RustRoot = 'D:\Program File\SDKs\Rust',
    [string]$MingwBin = 'D:\Program File\Tools\msys64\mingw64\bin'
)

# Build ProtectCleaner.sys without Visual Studio / WDK:
#   Rust (x86_64-pc-windows-gnu) + mingw-w64 gcc/dlltool + hand-written ntoskrnl.def
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$env:CARGO_HOME  = Join-Path $RustRoot 'cargo'
$env:RUSTUP_HOME = Join-Path $RustRoot 'rustup'
$env:RUSTUP_TOOLCHAIN = 'stable-x86_64-pc-windows-gnu'
$env:PATH = (Join-Path $RustRoot 'cargo\bin') + ';' + $MingwBin + ';' + $env:PATH

Set-Location $root

Write-Host '[1/3] generating ntoskrnl.a from ntoskrnl.def ...'
& (Join-Path $MingwBin 'dlltool.exe') -m i386:x86-64 -k -d (Join-Path $root 'ntoskrnl.def') -l (Join-Path $root 'ntoskrnl.a')
if ($LASTEXITCODE -ne 0) { throw "dlltool failed ($LASTEXITCODE)" }

Write-Host '[2/3] cargo build --release ...'
& cargo build --release --target x86_64-pc-windows-gnu
if ($LASTEXITCODE -ne 0) { throw "cargo build failed ($LASTEXITCODE)" }

Write-Host '[3/3] linking ProtectCleaner.sys ...'
$outDir = Join-Path (Split-Path -Parent $root) 'bin'
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
$sys = Join-Path $outDir 'ProtectCleaner.sys'
$archive = Join-Path $root 'target\x86_64-pc-windows-gnu\release\libprotect_cleaner_driver.a'
& (Join-Path $MingwBin 'gcc.exe') -nostdlib -nostartfiles `
    '-Wl,--entry,DriverEntry' '-Wl,--subsystem,native' `
    '-Wl,--enable-reloc-section' '-Wl,--image-base,0x140000000' `
    '-Wl,--file-alignment,0x200' '-Wl,--section-alignment,0x1000' `
    -o $sys $archive (Join-Path $root 'ntoskrnl.a')
if ($LASTEXITCODE -ne 0) { throw "link failed ($LASTEXITCODE)" }
Write-Host "OK -> $sys"
Get-Item $sys | Select-Object FullName, Length
