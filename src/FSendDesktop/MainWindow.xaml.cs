using System.IO;
using FSendDesktop.Infrastructure;
using FSendDesktop.Models;
using FSendDesktop.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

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

    /// <summary>当前横幅承载的错误诊断报告（供一键复制详情）</summary>
    private AppErrorService.ErrorReport? _currentErrorReport;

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
        WindowHelper.AttachMinSize(this, minWidthDip: 760, minHeightDip: 560);
        ApplyTheme(AppSettings.ThemeMode);
        RootFrame.Navigated += RootFrame_Navigated;
        SetSession(session);
        RootFrame.Navigate(typeof(Views.ConnectPage));
        HookTrayClose();
        Activated += OnFirstActivated;

        // 跨页面返回快捷键：Alt+Left 与鼠标后退侧键 XButton1
        if (Content is UIElement rootEl)
        {
            var backAcc = new KeyboardAccelerator
            {
                Key = Windows.System.VirtualKey.Left,
                Modifiers = Windows.System.VirtualKeyModifiers.Menu
            };
            backAcc.Invoked += (_, args) =>
            {
                if (TryGoBack()) args.Handled = true;
            };
            rootEl.KeyboardAccelerators.Add(backAcc);
            rootEl.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(Root_PointerPressed), true);
        }

        // 窗口加载完成后尝试检查是否有系统分享/打开方式传来的待传文件
        if (Content is FrameworkElement root)
        {
            root.Loaded += async (_, _) => await HandlePendingPayloadAsync();
        }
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
        AppState.OnDeviceChanged(session?.Device.ConnectUrl);
        _disconnectTimer?.Stop();
        _reconnectBannerTimer?.Stop();
        System.Threading.Volatile.Write(ref _lastAutoCopiedMsgId, 0);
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
            if (TopBanner.IsOpen && TopBanner.Severity == InfoBarSeverity.Warning &&
                TopBanner.Message.Contains("连接断开", StringComparison.Ordinal))
            {
                TopBanner.IsOpen = false;
            }
        }
        App.RefreshTrayMenu();
    }

    /// <summary>状态点颜色：灰=未连接 / 绿=已连接 / 橙=连接过但已断开（5 分钟后转灰）。</summary>
    private DispatcherQueueTimer? _disconnectTimer;
    private DispatcherQueueTimer? _reconnectBannerTimer;

    private void OnSessionConnected(bool ok)
    {
        App.UiQueue?.TryEnqueue(() =>
        {
            if (ok)
            {
                _disconnectTimer?.Stop();
                _reconnectBannerTimer?.Stop();
                DeviceDot.Foreground = AppSuccessBrush();
                DeviceState.Text = "已连接";
                if (TopBanner.IsOpen && TopBanner.Severity == InfoBarSeverity.Warning &&
                    TopBanner.Message.Contains("连接断开", StringComparison.Ordinal))
                {
                    TopBanner.IsOpen = false;
                }
                return;
            }
            // 断开：先亮橙提示"曾经连过"，2.5s 内未重连再弹黄色横幅，5 分钟无重连再转灰
            DeviceDot.Foreground = AppAccentBrush();
            DeviceState.Text = "已断开";
            _reconnectBannerTimer?.Stop();
            _reconnectBannerTimer = DispatcherQueue.CreateTimer();
            _reconnectBannerTimer.Interval = TimeSpan.FromSeconds(2.5);
            _reconnectBannerTimer.Tick += (_, _) =>
            {
                _reconnectBannerTimer?.Stop();
                if (Session is { IsConnected: false })
                {
                    ShowTopBanner($"与 {Session.Info?.DeviceName ?? "设备"} 的连接断开，正在重连…", InfoBarSeverity.Warning);
                }
            };
            _reconnectBannerTimer.Start();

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
    private long _lastAutoCopiedMsgId;
    private long _clipboardSeq;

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

        TryAutoCopyPhoneText(m);
    }

    private void TryAutoCopyPhoneText(MessageItem m)
    {
        if (m.Type != 0 || string.Equals(m.From, "pc", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(m.Text))
            return;

        if (m.Id > 0)
        {
            var prev = System.Threading.Interlocked.Exchange(ref _lastAutoCopiedMsgId, m.Id);
            if (prev == m.Id) return;
        }

        var text = m.Text;
        var seq = System.Threading.Interlocked.Increment(ref _clipboardSeq);
        App.UiQueue?.TryEnqueue(async () =>
        {
            try
            {
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    if (System.Threading.Volatile.Read(ref _clipboardSeq) != seq) return;
                    try
                    {
                        var pkg = new Windows.ApplicationModel.DataTransfer.DataPackage();
                        pkg.SetText(text);
                        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
                        Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
                        return;
                    }
                    catch (System.Runtime.InteropServices.COMException) when (attempt < 4)
                    {
                        await Task.Delay(40);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Write("ClipboardSync", $"自动同步剪贴板失败: {ex.Message}");
            }
        });
    }

    private static Brush AppSuccessBrush() => Application.Current.Resources.TryGetValue("AppSuccessBrush", out var v) ? (Brush)v
        : new SolidColorBrush(new Windows.UI.Color { A = 255, R = 93, G = 122, B = 78 });
    private static Brush AppDangerBrush() => Application.Current.Resources.TryGetValue("AppDangerBrush", out var v2) ? (Brush)v2
        : new SolidColorBrush(new Windows.UI.Color { A = 255, R = 179, G = 69, B = 58 });
    private static Brush AppAccentBrush() => Application.Current.Resources.TryGetValue("AppAccentBrush", out var v4) ? (Brush)v4
        : new SolidColorBrush(new Windows.UI.Color { A = 255, R = 201, G = 100, B = 66 });
    private static Brush AppInkTertiary() => Application.Current.Resources.TryGetValue("AppInkTertiaryBrush", out var v3) ? (Brush)v3 : new SolidColorBrush(Microsoft.UI.Colors.Gray);

    /// <summary>顶部通知横幅（普通通知：成功 3 秒自动收起）。</summary>
    private DispatcherQueueTimer? _bannerTimer;
    public void ShowTopBanner(string message, InfoBarSeverity severity, bool autoHide = false, string? title = null)
    {
        _currentErrorReport = null;
        BannerActionBtn.Visibility = Visibility.Collapsed;
        TopBanner.Title = title ?? "";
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

    /// <summary>
    /// 显示统一规范的错误横幅：带错误代码、实质原因提示与「复制详情」操作按钮
    /// </summary>
    public void ShowError(string module, string context, Exception? ex, string? customMessage = null)
    {
        var report = AppErrorService.CreateReport(module, context, ex, customMessage);
        ShowErrorReport(report);
    }

    /// <summary>
    /// 展示结构化错误报告
    /// </summary>
    public void ShowErrorReport(AppErrorService.ErrorReport report)
    {
        _bannerTimer?.Stop();
        _currentErrorReport = report;

        TopBanner.Title = report.Title;
        TopBanner.Message = report.RefinedMessage;
        TopBanner.Severity = InfoBarSeverity.Error;
        TopBanner.IsClosable = true;

        BannerActionBtn.Content = "复制详情";
        BannerActionBtn.Visibility = Visibility.Visible;
        TopBanner.IsOpen = true;
    }

    private void BannerActionBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_currentErrorReport is { } report)
        {
            if (AppErrorService.CopyReportToClipboard(report))
            {
                BannerActionBtn.Content = "已复制详情 ✓";
            }
        }
    }

    private void Banner_Closed(InfoBar sender, object args)
    {
        _bannerTimer?.Stop();
        _currentErrorReport = null;
    }

    // ---------- 系统分享与直接传输 ----------

    /// <summary>
    /// 处理来自 Windows 系统分享（ShareTarget）或“打开方式”（FileActivated）的待发内容。
    /// 若当前已连接设备，则直接发起传输，无需用户手动再点到连接页选设备！
    /// </summary>
    public async Task HandlePendingPayloadAsync()
    {
        if (!AppState.HasSharePayload) return;

        var files = AppState.PendingFiles.ToList();
        var text = AppState.PendingShareText;

        // 情况 1：已有活动连接的会话
        if (Session is { IsConnected: true } session)
        {
            AppState.ConsumePayload();
            await DirectTransferToSessionAsync(session, files, text);
            return;
        }

        // 情况 2：未连接，但收藏或历史中有且仅有一台设备，尝试静默直连并直接传输
        var candidates = AppSettings.FavoriteUrls
            .Concat(AppSettings.LoadHistory().Select(h => h.ConnectUrl))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (candidates.Count == 1)
        {
            var targetUrl = candidates[0];
            try
            {
                ShowTopBanner($"检测到待分享文件，正在自动连接 {targetUrl}…", InfoBarSeverity.Informational);
                var device = new DeviceCandidate { Name = targetUrl, ConnectUrl = targetUrl, Source = "history" };
                var autoSession = await DeviceSession.ConnectAsync(device);
                SetSession(autoSession);
                AppState.ConsumePayload();
                await DirectTransferToSessionAsync(autoSession, files, text);
                return;
            }
            catch (Exception ex)
            {
                Log.Write("ShareDirect", $"自动直连唯一设备失败: {ex.Message}");
            }
        }

        // 情况 3：有多台设备或未配置，提示用户在连接页选择
        NavigateTo("connect");
        int count = files.Count + (string.IsNullOrEmpty(text) ? 0 : 1);
        ShowTopBanner($"请选择接收设备（共有 {count} 项系统分享内容待发送）", InfoBarSeverity.Informational);
    }

    private async Task DirectTransferToSessionAsync(DeviceSession session, List<string> files, string? text)
    {
        int count = files.Count + (string.IsNullOrEmpty(text) ? 0 : 1);
        var targetName = session.Info?.DeviceName ?? session.Device.Name;
        ShowTopBanner($"正在向「{targetName}」直接传输 {count} 项分享内容…", InfoBarSeverity.Informational);

        // 导航到传输页查看进度
        NavigateTo("transfers");

        _ = Task.Run(async () =>
        {
            var task = TransferManager.Register("上传", $"{count} 项分享内容 → {targetName}", 0);
            try
            {
                for (int i = 0; i < files.Count; i++)
                {
                    var file = files[i];
                    if (!File.Exists(file)) continue;
                    var fi = new FileInfo(file);
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var prog = new Progress<(long done, long total)>(x =>
                    {
                        TransferManager.Update(task, x.done, sw.Elapsed.TotalSeconds, TransferState.Running, fi.Name);
                    });
                    await session.Client.SendFileMessageAsync(file, prog);
                }

                if (!string.IsNullOrEmpty(text))
                {
                    await session.SendTextAsync(text);
                }

                TransferManager.Update(task, 0, 0, TransferState.Done);
                App.UiQueue?.TryEnqueue(() =>
                {
                    ShowTopBanner($"已成功向「{targetName}」传输 {count} 项内容", InfoBarSeverity.Success, autoHide: true);
                });
            }
            catch (Exception ex)
            {
                TransferManager.Update(task, 0, 0, TransferState.Failed, ex.Message);
                App.UiQueue?.TryEnqueue(() =>
                {
                    ShowError("FILE", "系统分享直传", ex, $"直接传输到「{targetName}」失败");
                });
            }
        });

        await Task.CompletedTask;
    }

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
        AppWindow.Show();
        Activate();
        _ = HandlePendingPayloadAsync();
    }

    private object? _pendingNavParam;
    private bool _syncingNavSelection;

    public void NavigateTo(string tag, object? parameter = null)
    {
        // 兼容旧的 "received" 跳转：统一落到合并后的「传输 -> 下载」栏
        if (string.Equals(tag, "received", StringComparison.OrdinalIgnoreCase))
        {
            tag = "transfers";
            parameter ??= "download";
        }
        if (string.Equals(tag, "screen", StringComparison.OrdinalIgnoreCase))
        {
            Views.ScreenWindow.Launch(this);
            return;
        }

        var item = Nav.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => (string?)i.Tag == tag);
        if (item is not null)
        {
            _pendingNavParam = parameter;
            if (ReferenceEquals(Nav.SelectedItem, item) && parameter is not null)
            {
                NavigateByTag(tag, parameter);
                _pendingNavParam = null;
            }
            else
            {
                Nav.SelectedItem = item;
            }
        }
    }

    public bool TryGoBack()
    {
        if (!RootFrame.CanGoBack) return false;
        RootFrame.GoBack();
        return true;
    }

    private void Root_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.GetCurrentPoint(sender as UIElement).Properties.IsXButton1Pressed)
        {
            if (TryGoBack()) e.Handled = true;
        }
    }

    private void Nav_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if ((args.InvokedItemContainer as NavigationViewItem)?.Tag as string == "screen")
        {
            // 投影是独立窗口动作（SelectsOnInvoked=False），延后到 Low 优先级等待本次点击/焦点收尾后再拉起 ScreenWindow
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => Views.ScreenWindow.Launch(this));
        }
    }

    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_syncingNavSelection) return;
        if (args.SelectedItem is not NavigationViewItem item) return;
        var tag = item.Tag as string;
        if (string.IsNullOrEmpty(tag) || tag == "screen") return;

        var param = _pendingNavParam;
        _pendingNavParam = null;
        NavigateByTag(tag, param);
    }

    private void NavigateByTag(string tag, object? param = null)
    {
        var pageType = tag switch
        {
            "connect" => typeof(Views.ConnectPage),
            "files" => typeof(Views.FilesPage),
            "gallery" => typeof(Views.GalleryPage),
            "albums" => typeof(Views.AlbumsPage),
            "search" => typeof(Views.SearchPage),
            "transfers" => typeof(Views.TransfersPage),
            "messages" => typeof(Views.MessagesPage),
            "settings" => typeof(Views.SettingsPage),
            _ => null
        };
        if (pageType is null) return;
        if (RootFrame.CurrentSourcePageType == pageType && param is null) return;
        RootFrame.Navigate(pageType, param);
    }

    private void RootFrame_Navigated(object sender, NavigationEventArgs e)
    {
        var tag = e.SourcePageType.Name switch
        {
            nameof(Views.ConnectPage) => "connect",
            nameof(Views.FilesPage) => "files",
            nameof(Views.GalleryPage) => "gallery",
            nameof(Views.AlbumsPage) => "albums",
            nameof(Views.SearchPage) => "search",
            nameof(Views.TransfersPage) => "transfers",
            nameof(Views.MessagesPage) => "messages",
            nameof(Views.SettingsPage) => "settings",
            _ => null
        };
        if (tag is null) return;

        var item = Nav.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => (string?)i.Tag == tag);
        if (item is not null && !ReferenceEquals(Nav.SelectedItem, item))
        {
            _syncingNavSelection = true;
            try
            {
                Nav.SelectedItem = item;
            }
            finally
            {
                _syncingNavSelection = false;
            }
        }
    }
}
