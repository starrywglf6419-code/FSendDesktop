# 文件闪传 · 桌面客户端

非官方个人复刻版 —— 把 fsend.cn 官方「网页方案连接手机」的体验完整搬进一个原生 WinUI 3 应用。

## 功能

- **设备连接**：云端设备列表（与官网 `/api/deviceList` 同源，匿名可用）+ 局域网 2333 端口扫描 + 手动输入 + 连接历史；支持 `--connect http://ip:2333` 命令行深链直连
- **文件浏览**：位置（内部存储/自定义/SD 卡）+ 分类（全部图片/视频/音乐/文档/压缩包/安装包/应用），网格/列表双视图，排序，搜索
- **传输**：单文件直下、多选 zip 打包下载、上传（文件选择器 + 拖拽）、进度百分比与速度显示
- **管理**：删除、重命名、复制、剪切、粘贴（含同名冲突处理：替换/保留两者/跳过）
- **图片缩略图**：图片类文件卡片直接渲染真实预览（LRU 缓存 + 并发限流）
- **文本消息**：与手机端 WebSocket 实时双向收发
- **已接收**：查看/下载/删除从电脑发到手机的文件
- **系统集成**：Windows 分享面板目标、常见文件类型"打开方式"注册
- **主题**：Mica 质感 + 浅色（暖象牙）/深色（暖炭，不过暗）/跟随系统

## 构建

要求：.NET 10 SDK（`global.json` 已锁定 10.0.401）

```powershell
# 编译（开发运行用解包模式）
dotnet build src/FSendDesktop -c Debug -p:Platform=x64 -p:WindowsPackageType=None -p:EnableMsixTooling=false

# 发布 + 打包自包含 MSIX（签名需先 winapp cert generate 生成与清单 Publisher 匹配的证书）
dotnet publish src/FSendDesktop -c Release -p:Platform=x64
winapp package src/FSendDesktop/bin/x64/Release/net10.0-windows10.0.26100.0/win-x64/publish `
  --cert src/FSendDesktop/devcert.pfx --output 文件闪传.msix --self-contained
```

> **注意**：`winapp package` 必须带 `--self-contained`，否则会把 `Microsoft.WindowsAppRuntime.2` 框架依赖写进 manifest，机器上没有 2.x 运行时会启动即崩（CoreMessagingXP.dll c0000602，日志是空的）。

安装：证书导入 `Cert:\LocalMachine\TrustedPeople` 后 `Add-AppxPackage 文件闪传.msix`（脚本：`tools/install-elevated.ps1`，证书密码走 `$env:FSEND_CERT_PWD`）。

## 协议研究

完整逆向结论（fsend.cn 云端检测原理、手机端 NanoHTTPD 全量 REST/WS API、上传 header 协议等）见上级目录 `research/研究结论.md`。

## 已知边界

- 屏幕投影（App 的 /screen）未实现
- 相册（album）管理未实现（官方网页有，低频使用）
- 缩略图仅限常见图片格式
