#!/bin/bash
# FSendDesktop 迭代打包安装（同版本就地更新）
ROOT="C:/Users/Admin/Documents/Starry Projects/文件闪传/FSendDesktop"
cd "$ROOT"
VER=$(grep -o 'Version="[0-9.]*"' src/FSendDesktop/Package.appxmanifest | head -1 | sed 's/Version="//;s/"//')
echo "版本: $VER"
powershell -NoProfile -Command "Get-Process FSendDesktop -ErrorAction SilentlyContinue | Stop-Process -Force" 2>/dev/null
rm -rf src/FSendDesktop/obj src/FSendDesktop/bin
dotnet publish src/FSendDesktop -c Release 2>&1 | grep -E "WMC9999|error CS|已成功生成" | head -3
BIN=src/FSendDesktop/bin/Release/net10.0-windows10.0.26100.0/win-x64
cp "$BIN/AppxManifest.xml" "$BIN/publish/Package.appxmanifest"
cp "$BIN/AppxManifest.xml" "$BIN/publish/AppxManifest.xml"
winapp package "$BIN/publish" --cert src/FSendDesktop/devcert.pfx --output 文件闪传.msix 2>&1 | tail -1
powershell -NoProfile -Command "Import-Module Appx; Add-AppxPackage -Path 'C:\Users\Admin\Documents\Starry Projects\文件闪传\FSendDesktop\文件闪传.msix' -ForceApplicationUpdate; 'INSTALL-OK'" 2>&1 | tail -1
