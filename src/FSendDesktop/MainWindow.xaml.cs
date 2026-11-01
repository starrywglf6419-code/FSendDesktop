using FSendDesktop.Infrastructure;
using FSendDesktop.Models;
using FSendDesktop.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FSendDesktop;

public sealed partial class MainWindow : Window
{
    /// <summary>本窗口绑定的设备会话（null=未连接）。</summary>
    public DeviceSession? Session { get; private set; }

    /// <summary>窗口级文件剪贴簿（复制/剪切）。</summary>
    public List<Models.FileEntry> ClipFiles { get; set; } = new();
    public bool ClipIsMove { get; set; }

    /// <summary>托盘退出时置 true，允许真正关闭。</summary>
    public bool AllowRealClose { get; set; }

    private bool _trayHooked;

    /// <summary>关闭窗口 → 隐藏到托盘常驻（托盘“退出”才真关闭）。</summary>
    private void HookTrayClose()
    {
        if (_trayHooked) return;
        _trayHooked = true;
        AppWindow.Closing += (s, e) =>
        {
            if (AllowRealClose) return;
            e.Cancel = true;
            App.UiQueue?.TryEnqueue(() => AppWindow.Hide());
        };
    }

    public MainWindow(DeviceSession? session = null)
    {
        InitializeComponent();
        SystemBackdrop = new MicaBackdrop() { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt };
        ExtendsContentIntoTitleBar = true;
        AppWindow.SetIcon("Assets/AppIcon.ico");
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1360, 880));   // 占位，首次激活后按屏幕比例重设
        ApplyTheme(AppSettings.ThemeMode);
        Nav.SelectionChanged += Nav_SelectionChanged;
        SetSession(session);
        RootFrame.Navigate(typeof(Views.ConnectPage));
        HookTrayClose();
        Activated += OnFirstActivated;
    }

    private bool _sizedByScreen;
    private void OnFirstActivated(object sender, WindowActivatedEventArgs args)
    {
        if (_sizedByScreen) return;
        _sizedByScreen = true;
        Activated -= OnFirstActivated;
        var size = DefaultWindowSize();
        AppWindow.Resize(size);
        Log.Write("MainWindow", $"默认尺寸应用: {size.Width}x{size.Height}，实际 {AppWindow.Size.Width}x{AppWindow.Size.Height}");
    }

    /// <summary>默认窗口尺寸：屏宽 2/3 × 屏高 3/5（随显示器自适应，小屏不低于 1360×860）。</summary>
    private static Windows.Graphics.SizeInt32 DefaultWindowSize()
    {
        try
        {
            var wa = Microsoft.UI.Windowing.DisplayArea.Primary.WorkArea;
            var w = Math.Min(wa.Width * 2 / 3, wa.Width - 40);
            var h = Math.Min(wa.Height * 3 / 5, wa.Height - 40);
            return new Windows.Graphics.SizeInt32(Math.Max(w, 1360), Math.Max(h, 860));
        }
        catch (Exception ex)
        {
            Infrastructure.Log.Write("MainWindow", "计算屏幕尺寸失败: " + ex.Message);
            return new Windows.Graphics.SizeInt32(1360, 880);
        }
    }

    /// <summary>绑定/更换会话，更新底部设备状态卡。</summary>
    public void SetSession(DeviceSession? session)
    {
        if (Session is { } old)
        {
            old.ConnectedChanged -= OnSessionConnected;
            old.MessageReceived -= OnAnyEvent;
        }
        Session = session;
        _disconnectTimer?.Stop();
        if (session is { } s)
        {
            s.ConnectedChanged += OnSessionConnected;
            s.MessageReceived += OnAnyEvent;
            DeviceText.Text = s.Info?.DeviceName ?? s.Device.Name;
            DeviceDot.Foreground = AppSuccessBrush();
            DeviceState.Text = "已连接";
            ShowTopBanner($"{s.Info?.DeviceName ?? "设备"} 已连接", InfoBarSeverity.Success, autoHide: true);
        }
        else
        {
            DeviceText.Text = "未连接设备";
            DeviceDot.Foreground = AppInkTertiary();
            DeviceState.Text = "未连接";
        }
        App.RefreshTrayMenu();
    }

    /// <summary>状态点颜色：灰=未连接 / 绿=已连接 / 橙=连接过但已断开（5 分钟后转灰）。</summary>
    private DispatcherQueueTimer? _disconnectTimer;

    private void OnSessionConnected(bool ok)
    {
        App.UiQueue?.TryEnqueue(() =>
        {
            if (ok)
            {
                _disconnectTimer?.Stop();
                DeviceDot.Foreground = AppSuccessBrush();
                DeviceState.Text = "已连接";
                return;
            }
            // 断开：先亮橙提示"曾经连过"，5 分钟无重连再转灰
            DeviceDot.Foreground = AppAccentBrush();
            DeviceState.Text = "已断开";
            ShowTopBanner($"与 {Session?.Info?.DeviceName ?? "设备"} 的连接断开，正在重连…", InfoBarSeverity.Warning);
            _disconnectTimer?.Stop();
            _disconnectTimer = DispatcherQueue.CreateTimer();
            _disconnectTimer.Interval = TimeSpan.FromMinutes(5);
            _disconnectTimer.Tick += (_, _) =>
            {
                _disconnectTimer?.Stop();
                if (Session is null || !Session.IsConnected) DeviceDot.Foreground = AppInkTertiary();
            };
            _disconnectTimer.Start();
        });
    }

    private int _activityPulse;
    private void OnAnyEvent(MessageItem m)
    {
        // 收到消息时轻闪底部圆点（跨页感知）
        App.UiQueue?.TryEnqueue(() =>
        {
            DeviceDot.Opacity = 0.4;
            var n = System.Threading.Interlocked.Increment(ref _activityPulse);
            var t = DispatcherQueue.CreateTimer();
            t.Interval = TimeSpan.FromMilliseconds(450);
            t.Tick += (_, _) => { if (System.Threading.Volatile.Read(ref _activityPulse) == n) DeviceDot.Opacity = 1; };
            t.Start();
        });
    }

    private static Brush AppSuccessBrush() => Application.Current.Resources.TryGetValue("AppSuccessBrush", out var v) ? (Brush)v
        : new SolidColorBrush(new Windows.UI.Color { A = 255, R = 93, G = 122, B = 78 });
    private static Brush AppDangerBrush() => Application.Current.Resources.TryGetValue("AppDangerBrush", out var v2) ? (Brush)v2
        : new SolidColorBrush(new Windows.UI.Color { A = 255, R = 179, G = 69, B = 58 });
    private static Brush AppAccentBrush() => Application.Current.Resources.TryGetValue("AppAccentBrush", out var v4) ? (Brush)v4
        : new SolidColorBrush(new Windows.UI.Color { A = 255, R = 201, G = 100, B = 66 });
    private static Brush AppInkTertiary() => Application.Current.Resources.TryGetValue("AppInkTertiaryBrush", out var v3) ? (Brush)v3 : new SolidColorBrush(Microsoft.UI.Colors.Gray);

    /// <summary>顶部横幅（成功 3 秒自动收起）。</summary>
    private DispatcherQueueTimer? _bannerTimer;
    private void ShowTopBanner(string message, InfoBarSeverity severity, bool autoHide = false)
    {
        TopBanner.Message = message;
        TopBanner.Severity = severity;
        TopBanner.IsClosable = !autoHide;
        TopBanner.IsOpen = true;
        _bannerTimer?.Stop();
        if (autoHide)
        {
            _bannerTimer = DispatcherQueue.CreateTimer();
            _bannerTimer.Interval = TimeSpan.FromSeconds(3);
            _bannerTimer.Tick += (_, _) =>
            {
                if (TopBanner.Severity == InfoBarSeverity.Success) TopBanner.IsOpen = false;
                _bannerTimer?.Stop();
            };
            _bannerTimer.Start();
        }
    }

    private void Banner_Closed(InfoBar sender, object args) => _bannerTimer?.Stop();

    /// <summary>应用主题（light/dark/system）。</summary>
    public static void ApplyTheme(string mode)
    {
        foreach (var w in App.Windows.ToList())
        {
            if (w.Content is FrameworkElement root)
                root.RequestedTheme = mode switch
                {
                    "light" => ElementTheme.Light,
                    "dark" => ElementTheme.Dark,
                    _ => ElementTheme.Default
                };
        }
    }

    public void BringToFrontAndHandleActivation()
    {
        Activate();
        AppWindow.Show();
    }

    public void NavigateTo(string tag)
    {
        var item = Nav.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => (string?)i.Tag == tag);
        if (item is not null)
        {
            Nav.SelectedItem = item;
        }
    }

    private string? _lastPageTag;

    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is not NavigationViewItem item) return;
        var tag = item.Tag as string;

        // 投影是动作不是页面：开窗口后恢复到之前的页面，不跳动
        if (tag == "screen")
        {
            Views.ScreenWindow.Launch(this);
            var restore = _lastPageTag is { Length: > 0 } ? _lastPageTag : "connect";
            var restoreItem = Nav.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => (string?)i.Tag == restore);
            if (restoreItem is not null) Nav.SelectedItem = restoreItem;
            return;
        }
        _lastPageTag = tag;

        switch (tag)
        {
            case "connect":
                RootFrame.Navigate(typeof(Views.ConnectPage));
                break;
            case "files":
                RootFrame.Navigate(typeof(Views.FilesPage));
                break;
            case "gallery":
                RootFrame.Navigate(typeof(Views.GalleryPage));
                break;
            case "albums":
                RootFrame.Navigate(typeof(Views.AlbumsPage));
                break;
            case "search":
                RootFrame.Navigate(typeof(Views.SearchPage));
                break;
            case "transfers":
                RootFrame.Navigate(typeof(Views.TransfersPage));
                break;
            case "messages":
                RootFrame.Navigate(typeof(Views.MessagesPage));
                break;
            case "received":
                RootFrame.Navigate(typeof(Views.ReceivedPage));
                break;
            case "settings":
                RootFrame.Navigate(typeof(Views.SettingsPage));
                break;
        }
    }
}
