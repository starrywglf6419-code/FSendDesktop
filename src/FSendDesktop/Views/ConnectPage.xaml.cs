using System.Collections.ObjectModel;
using FSendDesktop.Infrastructure;
using FSendDesktop.Models;
using FSendDesktop.Services;
using FSendDesktop.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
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

    private MainWindow? Owner => WindowHelper.FindOwnerWindow(this);

    public ConnectPage()
    {
        InitializeComponent();
        DeviceGrid.ItemsSource = Devices;
        FavoriteGrid.ItemsSource = Favorites;
        HistoryGrid.ItemsSource = HistoryItems;
        HistoryGrid.ItemTemplate = DeviceGrid.ItemTemplate;   // 复用模板，避免第三个 x:Bind 模板
        Loaded += async (_, _) =>
        {
            UpdateConnectedCard();
            // 自动连接收藏设备（开启且本窗口未连接时）
            if (AppSettings.AutoConnectFavorite && Owner?.Session is null && !_autoConnected)
            {
                _autoConnected = true;
                var fav = AppSettings.FavoriteUrls.FirstOrDefault();
                if (fav is not null)
                {
                    _ = ConnectAsync(new DeviceCandidate { Name = fav, ConnectUrl = fav, Source = "history" });
                    await RefreshAsync(withLanScan: false);
                    return;
                }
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

    private void UpdateConnectedCard()
    {
        var s = Owner?.Session;
        if (s is not null && s.Info is { } info)
        {
            ConnectedText.Text = $"当前连接：{info.DeviceName}（{s.Device.ConnectUrl}）";
            ConnectedCard.Visibility = Visibility.Visible;
        }
        else
        {
            ConnectedCard.Visibility = Visibility.Collapsed;
        }
    }

    private void Disconnect_Click(object sender, RoutedEventArgs e)
    {
        Owner?.SetSession(null);
        ConnectedCard.Visibility = Visibility.Collapsed;
        StatusText.Text = "已断开连接，选择设备重新连接";
    }

    // ---------- 发现流程：缓存先行上屏 → 后台探测逐卡刷新 → 局域网补漏 ----------

    private async Task RefreshAsync(bool withLanScan)
    {
        if (_busy) return;
        _busy = true;
        RescanButton.IsEnabled = false;
        try
        {
            // 阶段一：历史 + 云端立即上屏（用上次在线状态排位），不等探测
            StatusText.Text = "正在查询云端设备列表…";
            var candidates = new List<DeviceCandidate>();
            foreach (var h in AppSettings.LoadHistory())
                candidates.Add(new DeviceCandidate { Name = h.Name, ConnectUrl = h.ConnectUrl, Source = "history", DeviceId = h.DeviceId, AppVersion = h.AppVersion });
            candidates.AddRange(await DeviceDiscoveryService.GetCloudDevicesAsync());

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var initial = candidates
                .Where(d => UrlGuard.IsAllowedDeviceUrl(d.ConnectUrl, out _))
                .Where(d => !AppSettings.IsIgnored(d.ConnectUrl))
                .Where(d => seen.Add(d.ConnectUrl))
                .Select(NewCard)
                .ToList();

            foreach (var card in initial) AddToSection(card);
            UpdateHostsVisibility();
            StatusText.Text = "正在检测设备状态…";

            // 阶段二：并行探测，逐卡刷新（探测完在线留设备区，掉线挪历史连接）
            await ProbeCardsAsync(initial);

            // 阶段三：局域网扫描（仅手动刷新），补漏新设备
            if (withLanScan)
            {
                StatusText.Text = "正在扫描局域网…";
                var lan = await DeviceDiscoveryService.ScanLanAsync(new Progress<int>(n =>
                    StatusText.Text = $"正在扫描局域网… {n}"));
                var fresh = new List<DeviceCardVM>();
                foreach (var d in lan)
                {
                    if (!UrlGuard.IsAllowedDeviceUrl(d.ConnectUrl, out _)) continue;
                    if (AppSettings.IsIgnored(d.ConnectUrl)) continue;
                    if (seen.Add(d.ConnectUrl) is false && initial.Any(c => c.Device.ConnectUrl.Equals(d.ConnectUrl, StringComparison.OrdinalIgnoreCase))) continue;
                    var card = NewCard(d);
                    fresh.Add(card);
                    AddToSection(card);
                }
                UpdateHostsVisibility();
                if (fresh.Count > 0)
                {
                    StatusText.Text = "正在检测新发现设备…";
                    await ProbeCardsAsync(fresh);
                }
            }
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

    private static DeviceCardVM NewCard(DeviceCandidate d) => new(d)
    {
        IsFavorite = AppSettings.IsFavorite(d.ConnectUrl),
        Online = AppSettings.WasOnline(d.ConnectUrl),   // 缓存状态先行显示
        IsChecking = true
    };

    private void AddToSection(DeviceCardVM c)
    {
        if (c.IsFavorite && (!c.Probed || c.Online)) Favorites.Add(c);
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

    private async Task ProbeCardsAsync(List<DeviceCardVM> cards)
    {
        using var gate = new System.Threading.SemaphoreSlim(12);
        await Task.WhenAll(cards.Select(async card =>
        {
            await gate.WaitAsync();
            try
            {
                var info = await DeviceDiscoveryService.ProbeAsync(card.Device.ConnectUrl);
                card.SetProbeResult(info is not null);
                Place(card);
            }
            finally { gate.Release(); }
        }));
        var all = Favorites.Concat(Devices).Concat(HistoryItems).ToList();
        var online = all.Count(c => c.Online);
        StatusText.Text = all.Count switch
        {
            0 => "没找到设备 —— 确认手机已打开文件闪传且和电脑连同一个网络",
            _ when online == 0 => $"发现 {all.Count} 台设备（均离线，已放入历史连接）",
            _ => $"发现 {all.Count} 台设备，{online} 台在线，点击卡片即可连接"
        };
    }

    private async void Rescan_Click(object sender, RoutedEventArgs e) => await RefreshAsync(withLanScan: true);

    private async void DeviceGrid_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is DeviceCardVM c) await ConnectAsync(c.Device);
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
            Text = AppSettings.IsFavorite(url) ? "取消收藏" : "收藏",
            Icon = new FontIcon { Glyph = AppSettings.IsFavorite(url) ? "\uE735" : "\uE734" }
        };
        fav.Click += (_, _) =>
        {
            AppSettings.ToggleFavorite(url);
            card.IsFavorite = AppSettings.IsFavorite(url);
            Place(card);
        };
        menu.Items.Add(fav);

        var ignore = new MenuFlyoutItem { Text = "忽略此设备", Icon = new FontIcon { Glyph = "\uE74D" } };
        ignore.Click += (_, _) =>
        {
            AppSettings.Ignore(url);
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
    // 状态点/状态字/探测转圈用 ContainerContentChanging 驱动：同模板内
    // OnlineBrush + StatusText 两个联动 INPC 绑定会触发 XamlCompiler codegen 崩溃（WMC9999）。

    private void DeviceGrid_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is not DeviceCardVM vm) return;
        var root = args.ItemContainer;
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
            AppSettings.AddHistory(new DeviceCandidate
            {
                Name = session.Info?.DeviceName ?? device.Name,
                ConnectUrl = device.ConnectUrl,
                Source = "history",
                AppVersion = session.Info?.AppVersion
            });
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
            var files = AppState.PendingFiles;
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

    // ---------- 测速（官方 /test 协议） ----------

    private async void SpeedTest_Click(object sender, RoutedEventArgs e)
    {
        if (Owner?.Session is not { } s)
        {
            SpeedText.Text = "请先连接设备";
            return;
        }
        SpeedTestButton.IsEnabled = false;
        SpeedRing.IsActive = true;
        SpeedText.Text = "测试中…";
        try
        {
            var ping = await s.Client.PingTestAsync();
            SpeedText.Text = $"延迟 {ping:0}ms · 下载测速中…";
            var down = await s.Client.DownloadSpeedTestAsync(3);
            SpeedText.Text = $"延迟 {ping:0}ms · 下载 {down:0.#} MB/s · 上传测速中…";
            var up = await s.Client.UploadSpeedTestAsync(3);
            SpeedText.Text = $"延迟 {ping:0}ms · 下载 {down:0.#} MB/s · 上传 {up:0.#} MB/s";
        }
        catch (Exception ex)
        {
            SpeedText.Text = "测速失败：" + ex.Message;
        }
        finally
        {
            SpeedTestButton.IsEnabled = true;
            SpeedRing.IsActive = false;
        }
    }
}
