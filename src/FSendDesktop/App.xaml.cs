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
        // 全局异常落盘（packaged 崩溃仅报 CoreMessagingXP，需要这里抓真凶）
        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            Log.Write("FATAL", e.ExceptionObject?.ToString() ?? "unknown");
        TaskScheduler.UnobservedTaskException += (s, e) =>
        {
            Log.Write("TASK-FATAL", e.Exception.ToString());
            e.SetObserved();
        };
        UnhandledException += (s, e) =>
        {
            Log.Write("XAML-FATAL", e.Exception.ToString());
            e.Handled = true;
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

    private void InitTray()
    {
        try
        {
            _tray = new TaskbarIcon
            {
                ToolTipText = "文件闪传 · 桌面客户端",
                ContextFlyout = BuildTrayMenu()
            };
            // H.NotifyIcon 解包 ms-appx:/// URI 会抛 FileNotFoundException → 托盘空白且无响应。
            // 把 ICO 落成真实文件路径再交给它。
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FSendDesktop");
            Directory.CreateDirectory(dir);
            var src = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
            var dst = Path.Combine(dir, "tray.ico");
            File.Copy(src, dst, overwrite: true);
            _tray.IconSource = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(dst));

            // 单击托盘 = 呼出主窗口
            _tray.LeftClickCommand = new DelegateCommand(_ =>
            {
                var w = Windows.FirstOrDefault(x => x.Visible) ?? MainWindow ?? EnsureNewWindow();
                w.Activate();
                w.AppWindow.Show();
            });

            _tray.ForceCreate();
            Log.Write("Tray", $"初始化完成 icon={dst}");
        }
        catch (Exception ex)
        {
            Log.Write("Tray", "初始化失败: " + ex);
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

    /// <summary>托盘菜单需要刷新时调用（设备连接/断开后）。</summary>
    public static void RefreshTrayMenu()
    {
        if (_tray is { } tray)
        {
            tray.ContextFlyout = null;
            tray.ContextFlyout = ((App)Current).BuildTrayMenu();
        }
    }
}
