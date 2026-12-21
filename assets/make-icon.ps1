<#
.SYNOPSIS
    生成 ProtectCleaner 图标：icon.png (512/256) 与多尺寸 icon.ico（16..256，PNG 压缩条目）。

.DESCRIPTION
    设计：切角深灰蓝底板 + 白色盾牌 + 琥珀色斜切带（“清除保护/斩断自保护”），
    明日方舟风格的黑/白/琥珀几何配色。纯 System.Drawing 绘制，无第三方依赖。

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
    # Draw in a 512x512 design space, render to a square bitmap with anti-aliasing.
    $bmp = New-Object System.Drawing.Bitmap($Size, $Size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)
    $scale = 512.0 / $Size
    $g.ScaleTransform([single]$scale, [single]$scale)

    # ---- tile background (clipped corners: top-right & bottom-left) ----
    $tile = New-Object System.Drawing.Drawing2D.GraphicsPath
    $pts = @(
        (New-Object System.Drawing.PointF(40, 40)),
        (New-Object System.Drawing.PointF(392, 40)),
        (New-Object System.Drawing.PointF(472, 120)),
        (New-Object System.Drawing.PointF(472, 472)),
        (New-Object System.Drawing.PointF(120, 472)),
        (New-Object System.Drawing.PointF(40, 392))
    )
    $tile.AddPolygon($pts)
    $bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.PointF(40, 40)),
        (New-Object System.Drawing.PointF(472, 472)),
        [System.Drawing.ColorTranslator]::FromHtml('#2C3442'),
        [System.Drawing.ColorTranslator]::FromHtml('#11151B'))
    $g.FillPath($bgBrush, $tile)

    # inner border
    $borderPen = New-Object System.Drawing.Pen([System.Drawing.ColorTranslator]::FromHtml('#4D596B'), 12)
    $borderPen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Miter
    $g.DrawPath($borderPen, $tile)

    # amber accent bar on the top-right cut edge
    $accentPen = New-Object System.Drawing.Pen([System.Drawing.ColorTranslator]::FromHtml('#FFC400'), 14)
    $g.DrawLine($accentPen, 392, 40, 472, 120)

    # ---- shield (off-white) ----
    $shield = New-Object System.Drawing.Drawing2D.GraphicsPath
    $shield.AddPolygon(@(
        (New-Object System.Drawing.PointF(148, 132)),
        (New-Object System.Drawing.PointF(364, 132)),
        (New-Object System.Drawing.PointF(364, 282)),
        (New-Object System.Drawing.PointF(256, 408)),
        (New-Object System.Drawing.PointF(148, 282))
    ))
    $shieldBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.PointF(148, 132)),
        (New-Object System.Drawing.PointF(364, 408)),
        [System.Drawing.ColorTranslator]::FromHtml('#FFFFFF'),
        [System.Drawing.ColorTranslator]::FromHtml('#C9D2DE'))
    $g.FillPath($shieldBrush, $shield)

    # subtle inner shield line
    $innerShieldPen = New-Object System.Drawing.Pen([System.Drawing.ColorTranslator]::FromHtml('#8D99AA'), 10)
    $innerShieldPen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Miter
    $g.DrawPath($innerShieldPen, $shield)

    # ---- amber diagonal slash (cut) with dark outline for contrast ----
    $slashDark = New-Object System.Drawing.Pen([System.Drawing.ColorTranslator]::FromHtml('#11151B'), 56)
    $slashDark.StartCap = [System.Drawing.Drawing2D.LineCap]::Square
    $slashDark.EndCap = [System.Drawing.Drawing2D.LineCap]::Square
    $g.DrawLine($slashDark, 104, 408, 408, 104)

    $slash = New-Object System.Drawing.Pen([System.Drawing.ColorTranslator]::FromHtml('#FFC400'), 32)
    $slash.StartCap = [System.Drawing.Drawing2D.LineCap]::Square
    $slash.EndCap = [System.Drawing.Drawing2D.LineCap]::Square
    $g.DrawLine($slash, 104, 408, 408, 104)

    $g.Dispose()
    return $bmp
}

# ---- render master PNGs ----
$master = New-IconBitmap 512
$masterPath = Join-Path $OutDir 'icon-512.png'
$master.Save($masterPath, [System.Drawing.Imaging.ImageFormat]::Png)

$png256Path = Join-Path $OutDir 'icon.png'
$b256 = New-IconBitmap 256
$b256.Save($png256Path, [System.Drawing.Imaging.ImageFormat]::Png)

# ---- build .ico with PNG-compressed entries ----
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
$bw.Write([uint16]0)                 # reserved
$bw.Write([uint16]1)                 # type: icon
$bw.Write([uint16]$sizes.Count)

$offset = 6 + 16 * $sizes.Count
foreach ($s in $sizes) {
    $data = $pngBytes[$s]
    $w = if ($s -ge 256) { 0 } else { $s }
    $h = if ($s -ge 256) { 0 } else { $s }
    $bw.Write([byte]$w)
    $bw.Write([byte]$h)
    $bw.Write([byte]0)               # color count
    $bw.Write([byte]0)               # reserved
    $bw.Write([uint16]1)             # planes
    $bw.Write([uint16]32)            # bit count
    $bw.Write([uint32]$data.Length)
    $bw.Write([uint32]$offset)
    $offset += $data.Length
}
foreach ($s in $sizes) { $bw.Write($pngBytes[$s]) }
$bw.Flush(); $bw.Dispose(); $fs.Dispose()

$master.Dispose(); $b256.Dispose()

Write-Host ("icon.ico  -> {0} ({1} bytes, sizes: {2})" -f $icoPath, (Get-Item $icoPath).Length, ($sizes -join ','))
Write-Host ("icon.png  -> {0} ({1} bytes)" -f $png256Path, (Get-Item $png256Path).Length)
Write-Host ("icon-512  -> {0} ({1} bytes)" -f $masterPath, (Get-Item $masterPath).Length)
