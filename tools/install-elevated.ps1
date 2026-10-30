# 管理员脚本：信任开发证书 + 安装 MSIX（一次性）
$log = "C:\Users\Admin\Documents\Starry Projects\文件闪传\FSendDesktop\tools\install-elevated.log"
Start-Transcript -Path $log -Force
try {
    Write-Host "== 导入证书到 本机\TrustedPeople =="
    $pfx = "C:\Users\Admin\Documents\Starry Projects\文件闪传\FSendDesktop\src\FSendDesktop\devcert.pfx"
    $cert = Import-PfxCertificate -FilePath $pfx -CertStoreLocation Cert:\LocalMachine\TrustedPeople `
        -Password (ConvertTo-SecureString 'password' -AsPlainText -Force)
    Write-Host "已导入: $($cert.Subject) $($cert.Thumbprint)"

    Write-Host "== 安装 MSIX =="
    Add-AppxPackage -Path "C:\Users\Admin\Documents\Starry Projects\文件闪传\FSendDesktop\src\FSendDesktop\文件闪传-1.0.0-x64.msix"
    Write-Host "MSIX 安装完成"
    Get-AppxPackage FSendDesktop | Format-List Name, Version, InstallLocation
}
catch {
    Write-Host "错误: $_"
}
finally {
    Stop-Transcript
}
