<#
.SYNOPSIS
    生成 ProtectCleaner 图标（v2：高对比琥珀黄底板 + 白盾 + 深色斜切带）。

.DESCRIPTION
    深色底板在小尺寸/深色任务栏上发黑不可见，v2 改为：
      · 琥珀黄渐变底板（#FFD54A -> #FFB000）+ 深色粗描边（#0F1319）
      · 白色盾牌 + 深色描边
      · 深色斜切带（带白色隔离边），表达“斩断自保护 / 清理”
    在 16px 及深色/浅色背景上均清晰可辨。纯 System.Drawing 绘制，无第三方依赖。

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File assets\make-icon.ps1
#>
param(
    [string]$OutDir = $PSScriptRoot
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

if (-not $OutDir) { $OutDir = Split-Path -Parent $MyInvocation.MyCommand.Path }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

function New-IconBitmap([int]$Size) {
    $bmp = New-Object System.Drawing.Bitmap($Size, $Size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)
    # design space is 512x512 -> scale down to the requested pixel size
    $scale = $Size / 512.0
    $g.ScaleTransform([single]$scale, [single]$scale)

    # ---- amber tile with clipped corners ----
    $tile = New-Object System.Drawing.Drawing2D.GraphicsPath
    $tile.AddPolygon(@(
        (New-Object System.Drawing.PointF(36, 36)),
        (New-Object System.Drawing.PointF(390, 36)),
        (New-Object System.Drawing.PointF(476, 122)),
        (New-Object System.Drawing.PointF(476, 476)),
        (New-Object System.Drawing.PointF(122, 476)),
        (New-Object System.Drawing.PointF(36, 390))
    ))
    $bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.PointF(36, 36)),
        (New-Object System.Drawing.PointF(476, 476)),
        [System.Drawing.ColorTranslator]::FromHtml('#FFD54A'),
        [System.Drawing.ColorTranslator]::FromHtml('#FFAF00'))
    $g.FillPath($bgBrush, $tile)

    $borderPen = New-Object System.Drawing.Pen([System.Drawing.ColorTranslator]::FromHtml('#0F1319'), 22)
    $borderPen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Miter
    $g.DrawPath($borderPen, $tile)

    # dark corner accent on the cut edge
    $accentPen = New-Object System.Drawing.Pen([System.Drawing.ColorTranslator]::FromHtml('#0F1319'), 14)
    $g.DrawLine($accentPen, 352, 62, 446, 156)

    # ---- white shield with dark outline ----
    $shield = New-Object System.Drawing.Drawing2D.GraphicsPath
    $shield.AddPolygon(@(
        (New-Object System.Drawing.PointF(256, 96)),
        (New-Object System.Drawing.PointF(396, 150)),
        (New-Object System.Drawing.PointF(396, 286)),
        (New-Object System.Drawing.PointF(256, 416)),
        (New-Object System.Drawing.PointF(116, 286)),
        (New-Object System.Drawing.PointF(116, 150))
    ))
    $shieldBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.PointF(116, 96)),
        (New-Object System.Drawing.PointF(396, 416)),
        [System.Drawing.ColorTranslator]::FromHtml('#FFFFFF'),
        [System.Drawing.ColorTranslator]::FromHtml('#E9EEF4'))
    $g.FillPath($shieldBrush, $shield)
    $shieldPen = New-Object System.Drawing.Pen([System.Drawing.ColorTranslator]::FromHtml('#0F1319'), 18)
    $shieldPen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Miter
    $g.DrawPath($shieldPen, $shield)

    # ---- diagonal slash: white halo + dark band (cut through the shield) ----
    $halo = New-Object System.Drawing.Pen([System.Drawing.ColorTranslator]::FromHtml('#FFFFFF'), 74)
    $halo.StartCap = [System.Drawing.Drawing2D.LineCap]::Square
    $halo.EndCap = [System.Drawing.Drawing2D.LineCap]::Square
    $g.DrawLine($halo, 92, 420, 420, 92)

    $slash = New-Object System.Drawing.Pen([System.Drawing.ColorTranslator]::FromHtml('#0F1319'), 40)
    $slash.StartCap = [System.Drawing.Drawing2D.LineCap]::Square
    $slash.EndCap = [System.Drawing.Drawing2D.LineCap]::Square
    $g.DrawLine($slash, 92, 420, 420, 92)

    # small amber square cut-out at slash center (reads as "removed / clean")
    $dotPen = New-Object System.Drawing.Pen([System.Drawing.ColorTranslator]::FromHtml('#FFC400'), 18)
    $g.DrawLine($dotPen, 236, 276, 276, 236)

    $g.Dispose()
    return $bmp
}

$master = New-IconBitmap 512
$masterPath = Join-Path $OutDir 'icon-512.png'
$master.Save($masterPath, [System.Drawing.Imaging.ImageFormat]::Png)

$png256Path = Join-Path $OutDir 'icon.png'
$b256 = New-IconBitmap 256
$b256.Save($png256Path, [System.Drawing.Imaging.ImageFormat]::Png)

$sizes = @(16, 24, 32, 48, 64, 128, 256)
$pngBytes = @{}
foreach ($s in $sizes) {
    $b = New-IconBitmap $s
    $ms = New-Object System.IO.MemoryStream
    $b.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngBytes[$s] = $ms.ToArray()
    $ms.Dispose()
    $b.Dispose()
}

$icoPath = Join-Path $OutDir 'icon.ico'
$fs = [System.IO.File]::Create($icoPath)
$bw = New-Object System.IO.BinaryWriter($fs)
$bw.Write([uint16]0)
$bw.Write([uint16]1)
$bw.Write([uint16]$sizes.Count)

$offset = 6 + 16 * $sizes.Count
foreach ($s in $sizes) {
    $data = $pngBytes[$s]
    $w = if ($s -ge 256) { 0 } else { $s }
    $h = if ($s -ge 256) { 0 } else { $s }
    $bw.Write([byte]$w)
    $bw.Write([byte]$h)
    $bw.Write([byte]0)
    $bw.Write([byte]0)
    $bw.Write([uint16]1)
    $bw.Write([uint16]32)
    $bw.Write([uint32]$data.Length)
    $bw.Write([uint32]$offset)
    $offset += $data.Length
}
foreach ($s in $sizes) { $bw.Write($pngBytes[$s]) }
$bw.Flush(); $bw.Dispose(); $fs.Dispose()

# preview strip: 16/32/48/64/128 on dark and light backgrounds (for review)
$strip = New-Object System.Drawing.Bitmap(660, 200)
$sg = [System.Drawing.Graphics]::FromImage($strip)
$sg.Clear([System.Drawing.ColorTranslator]::FromHtml('#161B23'))
$darkBrush = New-Object System.Drawing.SolidBrush([System.Drawing.ColorTranslator]::FromHtml('#161B23'))
$lightBrush = New-Object System.Drawing.SolidBrush([System.Drawing.ColorTranslator]::FromHtml('#F3F5F8'))
$sg.FillRectangle($lightBrush, 0, 100, 660, 100)
$x = 16
foreach ($s in @(16, 24, 32, 48, 64, 128)) {
    $b = New-IconBitmap $s
    $sg.DrawImage($b, $x, (100 - $s) / 2)
    $sg.DrawImage($b, $x, 100 + (100 - $s) / 2)
    $x += $s + 28
    $b.Dispose()
}
$strip.Save((Join-Path $OutDir 'icon-preview.png'), [System.Drawing.Imaging.ImageFormat]::Png)
$sg.Dispose(); $strip.Dispose()

$master.Dispose(); $b256.Dispose()

Write-Host ("icon.ico  -> {0} ({1} bytes, sizes: {2})" -f $icoPath, (Get-Item $icoPath).Length, ($sizes -join ','))
Write-Host ("icon.png  -> {0} ({1} bytes)" -f $png256Path, (Get-Item $png256Path).Length)
Write-Host ("icon-512  -> {0} ({1} bytes)" -f $masterPath, (Get-Item $masterPath).Length)
