# 管理员脚本：信任开发证书 + 安装 MSIX（一次性）
# 用法：$env:FSEND_CERT_PWD='<密码>' 后运行；未设置则交互输入。密码不写入本文件。
$log = Join-Path $PSScriptRoot "install-elevated.log"
Start-Transcript -Path $log -Force
try {
    Write-Host "== 导入证书到 本机\TrustedPeople =="
    $pfx = Join-Path $PSScriptRoot "..\src\FSendDesktop\devcert.pfx"
    $pwd2 = $env:FSEND_CERT_PWD
    if (-not $pwd2) { $pwd2 = Read-Host "输入 PFX 密码" }
    $cert = Import-PfxCertificate -FilePath $pfx -CertStoreLocation Cert:\LocalMachine\TrustedPeople `
        -Password (ConvertTo-SecureString $pwd2 -AsPlainText -Force)
    Write-Host "已导入: $($cert.Subject) $($cert.Thumbprint)"

    Write-Host "== 安装 MSIX =="
    $msix = Get-ChildItem (Join-Path $PSScriptRoot "..\src\FSendDesktop") -Filter *.msix | Select-Object -First 1
    if (-not $msix) { throw "找不到 msix"; }
    Add-AppxPackage -Path $msix.FullName
    Write-Host "MSIX 安装完成"
    Get-AppxPackage FSendDesktop | Format-List Name, Version, InstallLocation
}
catch {
    Write-Host "错误: $_"
}
finally {
    Stop-Transcript
}
