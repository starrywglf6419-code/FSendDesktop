# 画 256px 图标并打包成单帧 ICO
Add-Type -AssemblyName System.Drawing
$assets = Join-Path $PSScriptRoot "..\src\FSendDesktop\Assets"
New-Item -ItemType Directory -Force -Path $assets | Out-Null
$pngPath = Join-Path $assets "AppIcon256.png"
$icoPath = Join-Path $assets "AppIcon.ico"

if (!(Test-Path $pngPath)) {
    $size = 256
    $bmp = [System.Drawing.Bitmap]::new($size, $size)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::Transparent)
    $r = [int]($size * 0.22)
    $rect = [System.Drawing.Rectangle]::new(0, 0, $size - 1, $size - 1)
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddArc($rect.X, $rect.Y, 2*$r, 2*$r, 180, 90)
    $path.AddArc($rect.Right - 2*$r, $rect.Y, 2*$r, 2*$r, 270, 90)
    $path.AddArc($rect.Right - 2*$r, $rect.Bottom - 2*$r, 2*$r, 2*$r, 0, 90)
    $path.AddArc($rect.X, $rect.Bottom - 2*$r, 2*$r, 2*$r, 90, 90)
    $path.CloseFigure()
    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        ([System.Drawing.Point]::new(0,0)), (New-Object System.Drawing.Point($size,$size)),
        [System.Drawing.Color]::FromArgb(255,0xE1,0x8F,0x6B), [System.Drawing.Color]::FromArgb(255,0xC0,0x5A,0x38))
    $g.FillPath($brush, $path)
    $pen = New-Object System.Drawing.Pen([System.Drawing.Color]::White, ($size * 0.09))
    $pen.StartCap = 'Round'; $pen.EndCap = 'Round'; $pen.LineJoin = 'Round'
    $cx = $size / 2.0; $pad = $size * 0.30
    $g.DrawLine($pen, [float]$cx, [float]($size - $pad), [float]$cx, [float]$pad)
    $aw = $size * 0.18; $ah = $size * 0.18
    $g.DrawLine($pen, [float]($cx - $aw/2), [float]($pad + $ah), [float]$cx, [float]$pad)
    $g.DrawLine($pen, [float]($cx + $aw/2), [float]($pad + $ah), [float]$cx, [float]$pad)
    $g.Dispose()
    $bmp.Save($pngPath, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
}

$png = [IO.File]::ReadAllBytes($pngPath)
$fs = [IO.File]::Create($icoPath)
$w = New-Object IO.BinaryWriter($fs)
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]1)
$w.Write([byte]0); $w.Write([byte]0)      # 256x256 -> 0,0
$w.Write([byte]0); $w.Write([byte]0)
$w.Write([uint16]1); $w.Write([uint16]32)
$w.Write([uint32]$png.Length)
$w.Write([uint32]22)
$w.Write([byte[]]$png)
$w.Dispose(); $fs.Dispose()
Write-Host "AppIcon256.png + AppIcon.ico OK"
