using System.IO;
using H.NotifyIcon;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.AppLifecycle;
using FSendDesktop.Infrastructure;
using Windows.ApplicationModel.Activation;

namespace FSendDesktop;

public partial class App : Application
{
    /// <summary>所有活动窗口（多开设备时一窗一设备）。</summary>
    public static List<MainWindow> Windows { get; } = new();

    /// <summary>主窗口（第一个）。</summary>
    public static MainWindow? MainWindow => Windows.Count > 0 ? Windows[0] : null;

    private static TaskbarIcon? _tray;

    public static void AddWindow(MainWindow window)
    {
        lock (Windows) Windows.Add(window);
        window.Closed += (_, _) => { lock (Windows) Windows.Remove(window); };
    }

    public App()
    {
        // 全局异常统一结构化落盘与横幅联动
        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
        {
            var ex = e.ExceptionObject as Exception;
            var report = AppErrorService.CreateReport(AppErrorService.ModSys, "运行时未经处理异常", ex);
            UiQueue?.TryEnqueue(() => MainWindow?.ShowErrorReport(report));
        };
        TaskScheduler.UnobservedTaskException += (s, e) =>
        {
            var report = AppErrorService.CreateReport(AppErrorService.ModSys, "异步任务未观测异常", e.Exception);
            e.SetObserved();
            UiQueue?.TryEnqueue(() => MainWindow?.ShowErrorReport(report));
        };
        UnhandledException += (s, e) =>
        {
            var report = AppErrorService.CreateReport(AppErrorService.ModUI, "XAML界面未处理异常", e.Exception);
            e.Handled = true;
            UiQueue?.TryEnqueue(() => MainWindow?.ShowErrorReport(report));
        };

        InitializeComponent();
        UiQueue = DispatcherQueue.GetForCurrentThread();
        // 收集本次启动的分享/文件激活负载，供连接后使用
        AppState.CaptureActivation(AppInstance.GetCurrent().GetActivatedEventArgs());
    }

    /// <summary>UI 线程队列，供非 UI 上下文回投。</summary>
    public static DispatcherQueue? UiQueue { get; private set; }

    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        EnsureWindow();
        InitTray();
    }

    public void OnRedirected(AppActivationArguments args)
    {
        UiQueue?.TryEnqueue(() =>
        {
            AppState.CaptureActivation(args);
            EnsureWindow();
            MainWindow?.BringToFrontAndHandleActivation();
        });
    }

    private void EnsureWindow()
    {
        if (MainWindow is null)
        {
            var w = new MainWindow();
            AddWindow(w);
            w.Activate();
        }
    }

    // ---------- 托盘常驻 ----------

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern System.IntPtr LoadImage(System.IntPtr hInst, string name, uint type, int cx, int cy, uint fuLoad);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    private void InitTray()
    {
        try
        {
            _tray = new TaskbarIcon
            {
                ToolTipText = "文件闪传 · 桌面客户端",
                ContextFlyout = BuildTrayMenu()
            };
            // H.NotifyIcon 的 ImageSource→ICO 转换在 MSIX 下取不到包内文件（GetFileFromApplicationUriAsync
            // 只认被 PRI 索引的资源，本打包方式不索引 Assets）。改为 Win32 LoadImage 拿 HICON 直接喂底层。
            // 右键菜单：默认 PopupMenu 模式转换 Win32 菜单时对子菜单/图标项不兼容（右键无反应），改 SecondWindow 模式。
            _tray.ContextMenuMode = ContextMenuMode.SecondWindow;
            _tray.NoLeftClickDelay = true;   // 去掉单击延迟（默认为区分双击会等 ~400ms，观感像"点了没反应"）
            _tray.ForceCreate();
            SetTrayIconFromFile();

            // 单击托盘 = 呼出主窗口（回 UI 队列执行，句柄状态更稳）
            _tray.LeftClickCommand = new DelegateCommand(_ =>
            {
                UiQueue?.TryEnqueue(() =>
                {
                    var w = Windows.FirstOrDefault(x => x.Visible) ?? Windows.FirstOrDefault() ?? EnsureNewWindow();
                    w.Activate();
                    w.AppWindow.Show();
                });
            });

            Log.Write("Tray", "初始化完成（Win32 HICON 注入 + SecondWindow 菜单）");
        }
        catch (Exception ex)
        {
            Log.Write("Tray", "初始化失败: " + ex);
        }
    }

    /// <summary>把包内 PNG 现做成 ICO（PNG-in-ICO 容器）落到本地，再以系统小图标尺寸加载注入托盘。</summary>
    private static void SetTrayIconFromFile()
    {
        try
        {
            var dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FSendDesktop");
            Directory.CreateDirectory(dir);
            var dst = System.IO.Path.Combine(dir, "tray.ico");
            var src = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon256.png");
            if (!File.Exists(src))
                src = System.IO.Path.Combine(global::Windows.ApplicationModel.Package.Current.InstalledPath, "Assets", "AppIcon256.png");
            var png = File.ReadAllBytes(src);
            using var ms = new System.IO.MemoryStream();
            ms.Write(new byte[] { 0, 0, 1, 0, 1, 0 });                       // ICONDIR: 1 个图标
            ms.Write(new byte[] { 0, 0, 0, 0, 1, 0, 32, 0 });                // 目录项: 256×256, 32bpp
            ms.Write(BitConverter.GetBytes(png.Length));
            ms.Write(BitConverter.GetBytes(22));
            ms.Write(png);
            File.WriteAllBytes(dst, ms.ToArray());

            var small = GetSystemMetrics(49);   // SM_CXSMICON
            var hIcon = LoadImage(System.IntPtr.Zero, dst, 1, small, small, 0x10);   // IMAGE_ICON, LR_LOADFROMFILE
            if (hIcon == System.IntPtr.Zero)
            {
                Log.Write("Tray", "LoadImage 失败 err=" + System.Runtime.InteropServices.Marshal.GetLastWin32Error());
                return;
            }
            _tray!.TrayIcon.UpdateIcon(hIcon);
            Log.Write("Tray", $"图标已注入 {dst}");
        }
        catch (Exception ex)
        {
            Log.Write("Tray", "注入失败: " + ex.Message);
        }
    }

    /// <summary>托盘右键菜单：设备名(文件/消息/投影) + 设置 + 退出。每次显示前重建。</summary>
    private MenuFlyout BuildTrayMenu()
    {
        var menu = new MenuFlyout();
        var sessions = Windows.Where(w => w.Session is not null).ToList();
        if (sessions.Count == 0)
        {
            menu.Items.Add(new MenuFlyoutItem { Text = "未连接设备", IsEnabled = false });
        }
        foreach (var w in sessions)
        {
            var name = w.Session?.Info?.DeviceName ?? w.Session?.Device.Name ?? "设备";
            var sub = new MenuFlyoutSubItem { Text = name };
            foreach (var (label, tag) in new[] { ("文件", "files"), ("消息", "messages"), ("投影", "screen") })
            {
                var mi = new MenuFlyoutItem { Text = label };
                var ww = w;
                mi.Click += (_, _) =>
                {
                    ww.Activate();
                    ww.AppWindow.Show();
                    if (tag == "screen") Views.ScreenWindow.Launch(ww);
                    else ww.NavigateTo(tag);
                };
                sub.Items.Add(mi);
            }
            menu.Items.Add(sub);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        var settings = new MenuFlyoutItem { Text = "设置" };
        settings.Click += (_, _) =>
        {
            var w = MainWindow ?? EnsureNewWindow();
            w.Activate(); w.AppWindow.Show(); w.NavigateTo("settings");
        };
        menu.Items.Add(settings);
        var exit = new MenuFlyoutItem { Text = "退出" };
        exit.Click += (_, _) =>
        {
            foreach (var w in Windows.ToList()) w.AllowRealClose = true;
            foreach (var w in Windows.ToList()) w.Session?.Dispose();
            Environment.Exit(0);
        };
        menu.Items.Add(exit);
        return menu;
    }

    private MainWindow EnsureNewWindow()
    {
        if (MainWindow is null)
        {
            var w = new MainWindow();
            AddWindow(w);
            w.Activate();
        }
        return MainWindow!;
    }

    /// <summary>托盘菜单需要刷新时调用（设备连接/断开后）。
    /// 注意：H.NotifyIcon 全局监听 ContextFlyout 变更，赋 null 会在异步回调里抛
    /// ArgumentNullException('element') 并杀掉后续 async 流程 —— 只能原地换 Items。</summary>
    public static void RefreshTrayMenu()
    {
        if (_tray is { } tray)
        {
            try
            {
                var menu = ((App)Current).BuildTrayMenu();
                if (tray.ContextFlyout is MenuFlyout existing)
                {
                    existing.Items.Clear();
                    foreach (var item in menu.Items) existing.Items.Add(item);
                }
                else
                {
                    tray.ContextFlyout = menu;
                }
            }
            catch (Exception ex)
            {
                Log.Write("Tray", "刷新菜单失败: " + ex);
            }
        }
    }
}
