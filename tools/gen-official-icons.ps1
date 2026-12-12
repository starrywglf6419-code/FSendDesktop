# 从官方 logo512.png 生成全套应用图标（含 ICO 多尺寸帧 + 各缩放磁贴，圆角透明背景）
Add-Type -AssemblyName System.Drawing
$assets = Join-Path $PSScriptRoot "..\src\FSendDesktop\Assets"
$src = Join-Path $assets "official-logo.png"

if (Test-Path $src) {
    $logo = [System.Drawing.Image]::FromFile($src)

    function New-Sized([int]$size, [string]$out) {
        $bmp = New-Object System.Drawing.Bitmap($size, $size)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
        $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $g.Clear([System.Drawing.Color]::Transparent)
        $g.DrawImage($logo, 0, 0, $size, $size)
        $g.Dispose()
        $bmp.Save($out, [System.Drawing.Imaging.ImageFormat]::Png)
        $bmp.Dispose()
    }

    foreach ($s in 100,125,150,200,400) {
        New-Sized ([int](44  * $s / 100)) (Join-Path $assets "Square44x44Logo.scale-$s.png")
        New-Sized ([int](150 * $s / 100)) (Join-Path $assets "Square150x150Logo.scale-$s.png")
        New-Sized ([int](50  * $s / 100)) (Join-Path $assets "StoreLogo.scale-$s.png")
        New-Sized ([int](310 * $s / 100)) (Join-Path $assets "Wide310x150Logo.scale-$s.png")
        New-Sized ([int](150 * $s / 100)) (Join-Path $assets "SmallTile.scale-$s.png")
        New-Sized ([int](310 * $s / 100)) (Join-Path $assets "LargeTile.scale-$s.png")
    }
    foreach ($t in 16,20,24,32,48,64,256) {
        New-Sized $t (Join-Path $assets "Square44x44Logo.targetsize-$t.png")
        New-Sized $t (Join-Path $assets "Square44x44Logo.targetsize-${t}_altform-unplated.png")
        New-Sized $t (Join-Path $assets "Square44x44Logo.targetsize-${t}_altform-lightunplated.png")
    }
    New-Sized 620 (Join-Path $assets "SplashScreen.scale-100.png")
    New-Sized 256 (Join-Path $assets "AppIcon256.png")

    # 多帧 ICO：16/32/48/64/128/256
    $frames = @(16,32,48,64,128,256)
    $pngs = @{}
    foreach ($f in $frames) {
        $p = Join-Path $env:TEMP "ico_$f.png"
        New-Sized $f $p
        $pngs[$f] = [IO.File]::ReadAllBytes($p)
    }
    $icoPath = Join-Path $assets "AppIcon.ico"
    $fs = [IO.File]::Create($icoPath)
    $w = New-Object IO.BinaryWriter($fs)
    $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$frames.Count)
    $offset = 6 + 16 * $frames.Count
    foreach ($f in $frames) {
        $png = $pngs[$f]
        $w.Write([byte]($(if ($f -ge 256) { 0 } else { $f })))
        $w.Write([byte]($(if ($f -ge 256) { 0 } else { $f })))
        $w.Write([byte]0); $w.Write([byte]0)
        $w.Write([uint16]1); $w.Write([uint16]32)
        $w.Write([uint32]$png.Length)
        $w.Write([uint32]$offset)
        $offset += $png.Length
    }
    foreach ($f in $frames) { $w.Write([byte[]]$pngs[$f]) }
    $w.Dispose(); $fs.Dispose()

    $logo.Dispose()
    Write-Host "official icons OK"
} else {
    Write-Host "official-logo.png missing"
}
