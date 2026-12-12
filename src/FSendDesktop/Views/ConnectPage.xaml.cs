using System.Collections.ObjectModel;
using FSendDesktop.Infrastructure;
using FSendDesktop.Models;
using FSendDesktop.Services;
using FSendDesktop.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;

namespace FSendDesktop.Views;

public sealed partial class ConnectPage : Page
{
    public ObservableCollection<DeviceCardVM> Devices { get; } = new();
    public ObservableCollection<DeviceCardVM> Favorites { get; } = new();
    public ObservableCollection<DeviceCardVM> HistoryItems { get; } = new();

    private bool _busy;
    private bool _connecting;
    private bool _autoConnected;
    private bool _hasEverLoaded;

    private MainWindow? Owner => WindowHelper.FindOwnerWindow(this);

    public ConnectPage()
    {
        InitializeComponent();
        DeviceGrid.ItemsSource = Devices;
        FavoriteGrid.ItemsSource = Favorites;
        HistoryGrid.ItemsSource = HistoryItems;
        HistoryGrid.ItemTemplate = DeviceGrid.ItemTemplate;   // 复用模板，避免第三个 x:Bind 模板
        HistoryGrid.ContainerContentChanging += DeviceGrid_ContainerContentChanging;

        Loaded += async (_, _) =>
        {
            UpdateConnectedCard();

            if (_hasEverLoaded)
            {
                // 已有缓存数据，更新连接标记即可，避免重复扫描刷屏
                UpdateCardsConnectionState();
                return;
            }
            _hasEverLoaded = true;

            // 自动连接收藏设备（开启且本窗口未连接时：并行探测历史/云端/局域网，支持跨 IP 自动识别并连接）
            if (AppSettings.AutoConnectFavorite && Owner?.Session is null && !_autoConnected)
            {
                await RefreshAsync(withLanScan: true, autoConnectFavorite: true);
                return;
            }
            // --connect 深链：立即连接，不等扫描
            var deepLink = AppState.StartupConnectUrl;
            if (deepLink is not null)
            {
                AppState.ConsumePayload();
                _ = ConnectAsync(new DeviceCandidate { Name = deepLink, ConnectUrl = deepLink, Source = "manual" });
                await RefreshAsync(withLanScan: false);
                return;
            }
            await RefreshAsync(withLanScan: true);
        };
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        UpdateConnectedCard();
        UpdateCardsConnectionState();
    }

    private void UpdateConnectedCard()
    {
        var s = Owner?.Session;
        if (s is not null && s.Info is { } info)
        {
            ConnectedText.Text = $"当前连接：{info.DeviceName}（{s.Device.ConnectUrl}）";
            ConnectedCard.Visibility = Visibility.Visible;
            SpeedTestButton.IsEnabled = true;
            if (SpeedText.Text == "测速需先连接设备")
                SpeedText.Text = $"已连接 {info.DeviceName}，点击开始测速";
        }
        else
        {
            ConnectedCard.Visibility = Visibility.Collapsed;
            SpeedTestButton.IsEnabled = false;
            SpeedText.Text = "测速需先连接设备";
        }
        UpdateCardsConnectionState();
    }

    /// <summary>同步所有设备卡片的已连接高亮状态</summary>
    private void UpdateCardsConnectionState()
    {
        var connectedUrl = Owner?.Session?.Device?.ConnectUrl;
        var all = Favorites.Concat(Devices).Concat(HistoryItems).ToList();
        foreach (var card in all)
        {
            card.IsConnected = connectedUrl is not null &&
                               card.Device.ConnectUrl.Equals(connectedUrl, StringComparison.OrdinalIgnoreCase);
        }
    }

    private void EnterFiles_Click(object sender, RoutedEventArgs e)
    {
        Owner?.NavigateTo("files");
    }

    private void Disconnect_Click(object sender, RoutedEventArgs e)
    {
        Owner?.SetSession(null);
        UpdateConnectedCard();
        StatusText.Text = "已断开连接，选择设备重新连接";
    }

    // ---------- 发现流程：缓存立即上屏 → 并发探测/云端/局域网即时增量刷新 ----------

    private async Task RefreshAsync(bool withLanScan, bool autoConnectFavorite = false)
    {
        if (_busy) return;
        _busy = true;
        RescanButton.IsEnabled = false;
        ScanRing.IsActive = true;
        try
        {
            // 阶段一：历史 + 收藏立即上屏，不等待云端请求
            var candidates = new List<DeviceCandidate>();
            foreach (var h in AppSettings.LoadHistory())
                candidates.Add(new DeviceCandidate { Name = h.Name, ConnectUrl = h.ConnectUrl, Source = "history", DeviceId = h.DeviceId, AppVersion = h.AppVersion });
            foreach (var f in AppSettings.LoadFavorites())
            {
                if (!candidates.Any(c => AppSettings.IsSameDevice(f, c)))
                {
                    candidates.Add(new DeviceCandidate
                    {
                        Name = string.IsNullOrWhiteSpace(f.Name) ? f.ConnectUrl : f.Name,
                        ConnectUrl = f.ConnectUrl,
                        Source = "history",
                        DeviceId = f.DeviceId
                    });
                }
            }

            var initial = new List<DeviceCardVM>();
            foreach (var d in candidates)
            {
                if (!UrlGuard.IsAllowedDeviceUrl(d.ConnectUrl, out _)) continue;
                if (AppSettings.IsIgnored(d.ConnectUrl)) continue;
                if (initial.Any(c => AppSettings.IsSameDevice(c.Device, d))) continue;
                initial.Add(NewCard(d));
            }

            Favorites.Clear();
            Devices.Clear();
            HistoryItems.Clear();

            foreach (var card in initial) AddToSection(card);
            UpdateHostsVisibility();
            StatusText.Text = withLanScan ? "正在并发探测与扫描局域网设备…" : "正在检测设备状态…";

            // 阶段二：并发执行（历史探测 + 云端查询 + 局域网快速扫描），发现即上屏
            var probeInitialTask = ProbeCardsAsync(initial, autoConnectFavorite);

            var cloudTask = Task.Run(async () => await DeviceDiscoveryService.GetCloudDevicesAsync())
                .ContinueWith(t =>
                {
                    if (t.Status != TaskStatus.RanToCompletion) return Task.CompletedTask;
                    var tcs = new TaskCompletionSource();
                    DispatcherQueue.TryEnqueue(async () =>
                    {
                        try
                        {
                            var toProbe = new List<DeviceCardVM>();
                            foreach (var d in t.Result)
                            {
                                if (MergeDiscoveredDevice(d, autoConnectFavorite, alreadyProbedOnline: false) is { } addedOrUpdated)
                                    toProbe.Add(addedOrUpdated);
                            }
                            if (toProbe.Count > 0)
                                await ProbeCardsAsync(toProbe, autoConnectFavorite);
                        }
                        finally { tcs.TrySetResult(); }
                    });
                    return tcs.Task;
                }).Unwrap();

            var lanTask = withLanScan
                ? DeviceDiscoveryService.ScanLanAsync(
                    new Progress<int>(n => DispatcherQueue.TryEnqueue(() => StatusText.Text = $"正在扫描局域网… {n}")),
                    onFound: d => DispatcherQueue.TryEnqueue(() => _ = MergeDiscoveredDevice(d, autoConnectFavorite, alreadyProbedOnline: true)))
                : Task.FromResult(new List<DeviceCandidate>());

            await Task.WhenAll(probeInitialTask, cloudTask, lanTask);

            var all = Favorites.Concat(Devices).Concat(HistoryItems).ToList();
            var online = all.Count(c => c.Online);
            StatusText.Text = all.Count switch
            {
                0 => "没找到设备 —— 确认手机已打开文件闪传且和电脑连同一个网络",
                _ when online == 0 => $"发现 {all.Count} 台设备（均离线，已放入历史连接）",
                _ => $"发现 {all.Count} 台设备，{online} 台在线，点击卡片即可连接"
            };
        }
        catch (Exception ex)
        {
            StatusText.Text = "发现设备失败：" + ex.Message;
        }
        finally
        {
            ScanRing.IsActive = false;
            RescanButton.IsEnabled = true;
            _busy = false;
        }
    }

    private DeviceCardVM? MergeDiscoveredDevice(DeviceCandidate d, bool autoConnectFavorite, bool alreadyProbedOnline)
    {
        if (!UrlGuard.IsAllowedDeviceUrl(d.ConnectUrl, out _)) return null;
        if (AppSettings.IsIgnored(d.ConnectUrl)) return null;

        bool isFav = AppSettings.SyncDiscoveredDevice(d);
        var existing = Favorites.Concat(Devices).Concat(HistoryItems)
            .FirstOrDefault(c => AppSettings.IsSameDevice(c.Device, d));

        if (existing is not null)
        {
            bool urlChanged = !existing.Device.ConnectUrl.Equals(d.ConnectUrl, StringComparison.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(d.DeviceId)) existing.Device.DeviceId = d.DeviceId;
            if (!string.IsNullOrWhiteSpace(d.Name) && !d.Name.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                existing.Device.Name = d.Name;
            if (!string.IsNullOrWhiteSpace(d.AppVersion)) existing.Device.AppVersion = d.AppVersion;
            if (isFav) existing.IsFavorite = true;

            if (alreadyProbedOnline)
            {
                if (urlChanged) existing.Device.ConnectUrl = d.ConnectUrl;
                existing.SetProbeResult(true);
                Place(existing);
                TryAutoConnectIfFavorite(existing, autoConnectFavorite);
                return null;
            }
            if (urlChanged && !existing.Online)
            {
                existing.Device.ConnectUrl = d.ConnectUrl;
                existing.IsChecking = true;
                return existing;
            }
            return null;
        }

        var card = NewCard(d);
        if (alreadyProbedOnline)
        {
            card.SetProbeResult(true);
            AppSettings.MarkOnline(d.ConnectUrl, true);
        }
        AddToSection(card);
        UpdateHostsVisibility();
        if (alreadyProbedOnline)
        {
            TryAutoConnectIfFavorite(card, autoConnectFavorite);
            return null;
        }
        return card;
    }

    private void TryAutoConnectIfFavorite(DeviceCardVM card, bool autoConnectFavorite)
    {
        if (!autoConnectFavorite || !card.Online || !card.IsFavorite) return;
        if (Owner?.Session is not null || _autoConnected || _connecting) return;
        _autoConnected = true;
        _ = ConnectAsync(card.Device);
    }

    private DeviceCardVM NewCard(DeviceCandidate d)
    {
        var connectedUrl = Owner?.Session?.Device?.ConnectUrl;
        return new DeviceCardVM(d)
        {
            IsFavorite = AppSettings.IsFavorite(d),
            Online = AppSettings.WasOnline(d.ConnectUrl),   // 缓存状态先行显示
            IsConnected = connectedUrl is not null && d.ConnectUrl.Equals(connectedUrl, StringComparison.OrdinalIgnoreCase),
            IsChecking = true
        };
    }

    private void AddToSection(DeviceCardVM c)
    {
        if (c.IsConnected)
        {
            if (c.IsFavorite) Favorites.Add(c);
            else Devices.Add(c);
        }
        else if (c.IsFavorite && (!c.Probed || c.Online)) Favorites.Add(c);
        else if (!c.Probed || c.Online) Devices.Add(c);
        else HistoryItems.Add(c);
    }

    /// <summary>探测后重新归位（掉线 → 历史连接），并落盘最近在线状态。</summary>
    private void Place(DeviceCardVM c)
    {
        Favorites.Remove(c); Devices.Remove(c); HistoryItems.Remove(c);
        AppSettings.MarkOnline(c.Device.ConnectUrl, c.Online);
        AddToSection(c);
        UpdateHostsVisibility();
    }

    private void UpdateHostsVisibility()
    {
        FavoriteHost.Visibility = Favorites.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        OnlineHost.Visibility = Devices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        HistoryHost.Visibility = HistoryItems.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task ProbeCardsAsync(List<DeviceCardVM> cards, bool autoConnectFavorite = false)
    {
        if (cards.Count == 0) return;
        using var gate = new System.Threading.SemaphoreSlim(16);
        await Task.WhenAll(cards.Select(async card =>
        {
            await gate.WaitAsync();
            try
            {
                var info = await DeviceDiscoveryService.ProbeAsync(card.Device.ConnectUrl);
                if (info is not null)
                {
                    if (!string.IsNullOrWhiteSpace(info.DeviceName)) card.Device.Name = info.DeviceName;
                    if (!string.IsNullOrWhiteSpace(info.AppVersion)) card.Device.AppVersion = info.AppVersion;
                    if (AppSettings.SyncDiscoveredDevice(card.Device))
                        card.IsFavorite = true;
                }
                card.SetProbeResult(info is not null);
                Place(card);
                TryAutoConnectIfFavorite(card, autoConnectFavorite);
            }
            finally { gate.Release(); }
        }));
    }

    private async void Rescan_Click(object sender, RoutedEventArgs e) => await RefreshAsync(withLanScan: true);

    private async void DeviceGrid_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is DeviceCardVM c)
        {
            if (c.IsConnected)
            {
                Owner?.NavigateTo("files");
                return;
            }
            await ConnectAsync(c.Device);
        }
    }

    /// <summary>卡片右键：连接 / 断开 / 收藏 / 忽略。</summary>
    private void DeviceGrid_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        var card = EntryCardFrom(e.OriginalSource);
        if (card is null) return;
        var url = card.Device.ConnectUrl;
        var connectedHere = Owner?.Session?.Device.ConnectUrl.Equals(url, StringComparison.OrdinalIgnoreCase) == true;
        var connectedWindow = App.Windows.FirstOrDefault(w =>
            w.Session?.Device.ConnectUrl.Equals(url, StringComparison.OrdinalIgnoreCase) == true);

        var menu = new MenuFlyout();

        if (connectedHere)
        {
            var openFiles = new MenuFlyoutItem { Text = "进入文件管理", Icon = new FontIcon { Glyph = "\uE8B7" } };
            openFiles.Click += (_, _) => Owner?.NavigateTo("files");
            menu.Items.Add(openFiles);
        }

        var connect = new MenuFlyoutItem { Text = "连接", IsEnabled = connectedWindow is null };
        connect.Click += async (_, _) => await ConnectAsync(card.Device);
        menu.Items.Add(connect);

        var disconnect = new MenuFlyoutItem { Text = "断开", IsEnabled = connectedWindow is not null };
        disconnect.Click += (_, _) =>
        {
            connectedWindow?.SetSession(null);
            if (connectedHere) UpdateConnectedCard();
        };
        menu.Items.Add(disconnect);

        var fav = new MenuFlyoutItem
        {
            Text = AppSettings.IsFavorite(card.Device) ? "取消收藏" : "收藏",
            Icon = new FontIcon { Glyph = AppSettings.IsFavorite(card.Device) ? "\uE735" : "\uE734" }
        };
        fav.Click += (_, _) =>
        {
            AppSettings.ToggleFavorite(card.Device);
            card.IsFavorite = AppSettings.IsFavorite(card.Device);
            Place(card);
        };
        menu.Items.Add(fav);

        var ignore = new MenuFlyoutItem { Text = "忽略此设备", Icon = new FontIcon { Glyph = "\uE74D" } };
        ignore.Click += (_, _) =>
        {
            AppSettings.Ignore(card.Device);
            Favorites.Remove(card); Devices.Remove(card); HistoryItems.Remove(card);
            UpdateHostsVisibility();
        };
        menu.Items.Add(ignore);

        menu.ShowAt((FrameworkElement)sender, e.GetPosition((FrameworkElement)sender));
    }

    private DeviceCardVM? EntryCardFrom(object? originalSource)
    {
        var fe = originalSource as FrameworkElement;
        while (fe is not null && fe.DataContext is not DeviceCardVM)
            fe = fe.Parent as FrameworkElement ?? (fe as ContentPresenter)?.Content as FrameworkElement;
        return fe?.DataContext as DeviceCardVM;
    }

    // ---------- 卡片状态渲染 ----------

    private void DeviceGrid_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is not DeviceCardVM vm) return;
        var root = args.ItemContainer;
        if (FindByName<Border>(root, "CardBorder") is { } cardBorder)
        {
            cardBorder.BorderBrush = vm.BorderBrush;
            cardBorder.BorderThickness = vm.BorderThickness;
            cardBorder.Background = vm.CardBackground;
        }
        if (FindByName<Ellipse>(root, "StatusDot") is { } dot) dot.Fill = vm.OnlineBrush;
        if (FindByName<TextBlock>(root, "StatusTextBlk") is { } txt) txt.Text = vm.StatusText;
        if (FindByName<ProgressRing>(root, "CheckRing") is { } ring) ring.IsActive = vm.IsChecking;
    }

    private static T? FindByName<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        var count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T fe && fe.Name == name) return fe;
            var deep = FindByName<T>(child, name);
            if (deep is not null) return deep;
        }
        return null;
    }

    private async void ManualInput_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter) await ManualConnect_ClickedAsync();
    }

    private async void ManualConnect_Click(object sender, RoutedEventArgs e) => await ManualConnect_ClickedAsync();

    private async Task ManualConnect_ClickedAsync()
    {
        var input = ManualInput.Text.Trim();
        if (input.Length == 0) return;
        if (!input.Contains("://")) input = "http://" + input;
        if (Uri.TryCreate(input, UriKind.Absolute, out var uri) && uri.Port == -1)
            input += ":2333";
        await ConnectAsync(new DeviceCandidate { Name = input, ConnectUrl = input, Source = "manual" });
    }

    private async Task ConnectAsync(DeviceCandidate device)
    {
        Log.Write("Connect", $"点击连接 {device.ConnectUrl}（_connecting={_connecting}）");
        if (_connecting) return;
        _connecting = true;
        RescanButton.IsEnabled = false;
        StatusText.Text = $"正在连接 {device.ConnectUrl} …";
        try
        {
            var session = await DeviceSession.ConnectAsync(device);
            Log.Write("Connect", $"会话建立 {session.Info?.DeviceName}");
            var resolved = new DeviceCandidate
            {
                Name = session.Info?.DeviceName ?? device.Name,
                ConnectUrl = device.ConnectUrl,
                Source = "history",
                DeviceId = device.DeviceId,
                AppVersion = session.Info?.AppVersion
            };
            AppSettings.SyncDiscoveredDevice(resolved);
            AppSettings.AddHistory(resolved);
            StatusText.Text = $"已连接 {session.Info?.DeviceName}";

            var owner = Owner;
            if (owner is null) return;

            if (owner.Session is { } existing && !existing.Device.ConnectUrl.Equals(device.ConnectUrl, StringComparison.OrdinalIgnoreCase))
            {
                // 本窗口已连接另一台设备：开新窗口（多设备多开）
                var w = new MainWindow(session);
                App.AddWindow(w);
                w.Activate();
                StatusText.Text = $"已在新窗口连接 {session.Info?.DeviceName}（支持多设备同时传输）";
                return;
            }

            owner.SetSession(session);
            UpdateConnectedCard();

            // 分享/打开方式负载：连接后立即发送
            if (AppState.HasSharePayload)
            {
                await SendPendingPayloadAsync(session);
            }
            else
            {
                owner.NavigateTo("files");
            }
        }
        catch (Exception ex)
        {
            Log.Write("Connect", ex.ToString());
            StatusText.Text = "连接失败：" + ex.Message;
            Owner?.ShowError(AppErrorService.ModNet, "设备连接", ex, $"连接到 {device.ConnectUrl} 失败");
        }
        finally
        {
            RescanButton.IsEnabled = true;
            _connecting = false;
        }
    }

    private async Task SendPendingPayloadAsync(DeviceSession session)
    {
        try
        {
            var files = AppState.PendingFiles.ToList();
            var text = AppState.PendingShareText;
            int total = files.Count + (string.IsNullOrEmpty(text) ? 0 : 1);
            StatusText.Text = $"正在发送 {total} 项…";

            foreach (var f in files)
            {
                if (!System.IO.File.Exists(f)) continue;
                await session.Client.SendFileMessageAsync(f, null);
            }
            if (!string.IsNullOrEmpty(text))
            {
                await session.SendTextAsync(text);
            }
            AppState.ConsumePayload();

            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "发送完成",
                Content = $"已把 {total} 项内容发送到 {session.Info?.DeviceName}",
                CloseButtonText = "好"
            };
            await dialog.ShowAsync();
            Owner?.NavigateTo("received");
        }
        catch (Exception ex)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "发送失败",
                Content = ex.Message,
                CloseButtonText = "好"
            };
            await dialog.ShowAsync();
        }
    }

    // ---------- 传输速度测试（官方 /test 协议） ----------

    private async void SpeedTest_Click(object sender, RoutedEventArgs e)
    {
        var session = Owner?.Session;
        if (session is null)
        {
            SpeedText.Text = "测速需先连接设备";
            return;
        }
        SpeedTestButton.IsEnabled = false;
        SpeedRing.IsActive = true;
        SpeedText.Text = "正在测量上传速度…";
        try
        {
            var mbps = await session.Client.UploadSpeedTestAsync(3);
            SpeedText.Text = mbps > 0 ? $"局域网速度：约 {mbps:0.1} MB/s" : "测速完成（未测得有效速度）";
        }
        catch (Exception ex)
        {
            SpeedText.Text = "测速失败: " + ex.Message;
        }
        finally
        {
            SpeedRing.IsActive = false;
            SpeedTestButton.IsEnabled = true;
        }
    }
}
