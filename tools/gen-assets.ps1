# 生成应用图标与磁贴 PNG（暖珊瑚底 + 白色上传箭头，圆角方块）
Add-Type -AssemblyName System.Drawing

$assets = Join-Path $PSScriptRoot "..\src\FSendDesktop\Assets"
New-Item -ItemType Directory -Force -Path $assets | Out-Null

function New-Icon([int]$size, [string]$name) {
    $bmp = [System.Drawing.Bitmap]::new($size, $size)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::Transparent)

    $r = [Math]::Max(4, [int]($size * 0.22))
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

    # 白色向上箭头
    $pen = New-Object System.Drawing.Pen([System.Drawing.Color]::White, [Math]::Max(2, $size * 0.09))
    $pen.StartCap = 'Round'; $pen.EndCap = 'Round'; $pen.LineJoin = 'Round'
    $cx = $size / 2.0
    $pad = $size * 0.30
    $g.DrawLine($pen, [float]$cx, [float]($size - $pad), [float]$cx, [float]$pad)
    $aw = $size * 0.18; $ah = $size * 0.18
    $g.DrawLine($pen, [float]($cx - $aw/2), [float]($pad + $ah), [float]$cx, [float]$pad)
    $g.DrawLine($pen, [float]($cx + $aw/2), [float]($pad + $ah), [float]$cx, [float]$pad)

    $g.Dispose()
    $out = Join-Path $assets $name
    $bmp.Save($out, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    Write-Host "  $name ($size px)"
}

Write-Host "生成图标资源 → $assets"
# 磁贴/应用图标 scale 系列
foreach ($s in 100,125,150,200,400) {
    New-Icon ([int](44   * $s / 100)) "Square44x44Logo.scale-$s.png"
    New-Icon ([int](150  * $s / 100)) "Square150x150Logo.scale-$s.png"
    New-Icon ([int](310  * $s / 100)) "LargeTile.scale-$s.png"
    New-Icon ([int](50   * $s / 100)) "StoreLogo.scale-$s.png"
    New-Icon ([int](310  * $s / 100)) "Wide310x150Logo.scale-$s.png"
    New-Icon ([int](150  * $s / 100)) "SmallTile.scale-$s.png"
}
New-Icon 620 "SplashScreen.scale-100.png"
# ico 用 256px 帧生成
New-Icon 256 "AppIcon256.png"
# 简易 ico：用 png 转 ico（多尺寸合成）
$iconPath = Join-Path $assets "AppIcon.ico"
Add-Type -TypeDefinition @"
using System;
using System.IO;
public static class IcoMaker {
    public static void Write(string pngPath, string icoPath, int size) {
        byte[] png = File.ReadAllBytes(pngPath);
        using (var fs = File.Create(icoPath))
        using (var w = new BinaryWriter(fs)) {
            w.Write((short)0); w.Write((short)1); w.Write((short)1);
            w.Write((byte)size == 256 ? (byte)0 : (byte)size);
            w.Write((byte)size); w.Write((byte)0); w.Write((byte)0);
            w.Write((short)1); w.Write((short)32);
            w.Write((int)png.Length); w.Write((int)22);
            w.Write(png);
        }
    }
}
"@
[IcoMaker]::Write((Join-Path $assets "AppIcon256.png"), $iconPath, 256)
Write-Host "完成"
