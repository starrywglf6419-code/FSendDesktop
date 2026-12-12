# FSendDesktop · 文件闪传桌面客户端

原生 **WinUI 3** 文件闪传桌面客户端（.NET 10），完整复刻并增强「网页方案连接手机」的体验，提供局域网高速互联、全功能文件与相册管理、独立媒体查看器、实时屏幕投影及双向文本消息。

[![Release](https://img.shields.io/github/v/release/starrywglf6419-code/FSendDesktop?style=flat-square)](https://github.com/starrywglf6419-code/FSendDesktop/releases/latest)
[![Platform](https://img.shields.io/badge/Platform-Windows%20x64%20(MSIX)-0078D4?style=flat-square)](https://github.com/starrywglf6419-code/FSendDesktop/releases)

---

## 核心功能

- **设备连接 (`ConnectPage`)**：云端设备列表（与官网 `/api/deviceList` 同源）+ 局域网 `2333` 端口自动扫描 + 手动输入 + 连接历史，支持 `--connect http://ip:2333` 命令行直连。
- **文件浏览与管理 (`FilesPage` / `SearchPage`)**：支持内部存储 / SD 卡 / 自定义目录及分类视图（图片/视频/音乐/文档/压缩包/安装包/应用），网格与列表双视图、排序与全局搜索；支持删除、重命名、复制、剪切、粘贴（含同名冲突策略：替换/保留两者/跳过）。
- **图库与相册管理 (`GalleryPage` / `AlbumsPage`)**：
  - 图库支持时间线月刻度分组与图片缩略图 LRU 缓存并发预览。
  - 完整支持手机相册管理（相册列表、封面预览、`AlbumMoveDialog` 移动照片等）。
- **独立媒体查看器 (`MediaViewerWindow`)**：支持适应窗口、滚轮缩放、键盘左右切图等流畅看图体验。
- **屏幕投影 (`ScreenWindow`)**：支持手机端 `/screen` 实时投屏窗口。
- **双向消息与已接收 (`MessagesPage` / `ReceivedPage`)**：与手机端 WebSocket 实时双向文本消息收发（带 `MessageCache` 本地缓存与全屏输入），以及已接收文件的查看、下载与清理。
- **高速传输队列 (`TransfersPage`)**：支持单文件直下、多选 ZIP 打包下载、文件选择器/拖拽上传，实时显示进度与速度，通过 `Windows.System.Launcher` 安全打开本地文件与目录。
- **系统集成与外观 (`SettingsPage`)**：支持系统托盘右键菜单、Windows 分享面板目标、常见文件类型「打开方式」注册，以及 Mica 质感浅色/深色/跟随系统主题。

---

## 目录结构

```text
FSendDesktop/
├── global.json                   # .NET 10 SDK 版本锁定 (10.0.401)
├── src/FSendDesktop/
│   ├── Views/                    # Connect / Files / Gallery / Albums / MediaViewer / Screen / Messages / Received / Search / Transfers / Settings
│   ├── ViewModels/               # 页面与设备卡片 ViewModel
│   ├── Services/                 # FSendClient / DeviceSession / TransferManager / ThumbLoader / MessageCache / AppSettings / UrlGuard
│   ├── Infrastructure/           # 窗口辅助、托盘菜单、错误服务、相册移动弹窗、日志与格式化工具
│   ├── Models/                   # 数据模型
│   └── Assets/                   # 应用图标与 MSIX 全尺寸 MRT 资源
├── tests/
│   ├── FSendDesktop.Tests/       # 核心逻辑单元测试
│   └── ApiSmokeTest/             # 接口冒烟测试
└── tools/                        # 图标生成与安装辅助脚本
```

---

## 构建、测试与安装

要求：**.NET 10 SDK**（见 `global.json`）。

```powershell
# 运行单元测试
dotnet test tests/FSendDesktop.Tests/FSendDesktop.Tests.csproj -c Release

# 编译（解包调试模式）
dotnet build src/FSendDesktop -c Debug -p:Platform=x64 -p:WindowsPackageType=None -p:EnableMsixTooling=false

# 发布并打包自包含 MSIX
dotnet publish src/FSendDesktop -c Release -p:Platform=x64
winapp package src/FSendDesktop/bin/x64/Release/net10.0-windows10.0.26100.0/win-x64/publish `
  --cert src/FSendDesktop/devcert.pfx --output 文件闪传.msix --self-contained
```

> **提示**：`winapp package` 需配合 `--self-contained` 使用，避免写入对未预装 `Microsoft.WindowsAppRuntime.2` 环境的框架依赖。

安装：前往 [Releases](https://github.com/starrywglf6419-code/FSendDesktop/releases/latest) 下载 `FSendDesktop_1.3.1.0_x64.msix`，将自签名证书导入 `Cert:\LocalMachine\TrustedPeople` 后通过 `Add-AppxPackage`（或 `tools/install-elevated.ps1`）完成安装。
