using System.Collections.ObjectModel;
using FSendDesktop.Infrastructure;
using FSendDesktop.Models;
using FSendDesktop.Services;
using FSendDesktop.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace FSendDesktop.Views;

public sealed partial class ConnectPage : Page
{
    public ObservableCollection<DeviceCardVM> Devices { get; } = new();
    public ObservableCollection<DeviceCardVM> Favorites { get; } = new();

    private bool _busy;
    private bool _connecting;
    private bool _autoConnected;

    private MainWindow? Owner => WindowHelper.FindOwnerWindow(this);

    public ConnectPage()
    {
        InitializeComponent();
        DeviceGrid.ItemsSource = Devices;
        FavoriteGrid.ItemsSource = Favorites;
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

    private async Task RefreshAsync(bool withLanScan)
    {
        if (_busy) return;
        _busy = true;
        RescanButton.IsEnabled = false;
        ScanRing.IsActive = withLanScan;
        StatusText.Text = "正在查询云端设备列表…";
        try
        {
            var candidates = new List<DeviceCandidate>();

            // 历史
            foreach (var h in AppSettings.LoadHistory())
                candidates.Add(new DeviceCandidate { Name = h.Name, ConnectUrl = h.ConnectUrl, Source = "history", DeviceId = h.DeviceId, AppVersion = h.AppVersion });

            // 云端（与官网同源）
            candidates.AddRange(await DeviceDiscoveryService.GetCloudDevicesAsync());
            StatusText.Text = withLanScan ? "正在扫描局域网 2333 端口…" : $"已发现 {candidates.Count} 台设备";

            if (withLanScan)
            {
                var lan = await DeviceDiscoveryService.ScanLanAsync(new Progress<int>(n =>
                    StatusText.Text = $"正在扫描局域网… {n}"));
                candidates.AddRange(lan);
            }

            // 去重 + 过滤忽略
            var dedup = candidates
                .Where(d => UrlGuard.IsAllowedDeviceUrl(d.ConnectUrl, out _))
                .GroupBy(d => d.ConnectUrl, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .Where(d => !AppSettings.IsIgnored(d.ConnectUrl))
                .ToList();

            // 先探测实时状态再填充 UI（x:Bind 一次性绑定初值即最终值）
            StatusText.Text = $"正在检测 {dedup.Count} 台设备的连接状态…";
            var cards = dedup.Select(d => new DeviceCardVM(d) { IsFavorite = AppSettings.IsFavorite(d.ConnectUrl) }).ToList();
            using var gate = new System.Threading.SemaphoreSlim(12);
            await Task.WhenAll(cards.Select(async card =>
            {
                await gate.WaitAsync();
                try
                {
                    var info = await DeviceDiscoveryService.ProbeAsync(card.Device.ConnectUrl);
                    card.Online = info is not null;
                }
                finally { gate.Release(); }
            }));

            Devices.Clear();
            Favorites.Clear();
            foreach (var card in cards.Where(c => c.IsFavorite).OrderBy(c => c.Online ? 0 : 1)) Favorites.Add(card);
            foreach (var card in cards.Where(c => !c.IsFavorite)) Devices.Add(card);
            FavoriteHost.Visibility = Favorites.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            StatusText.Text = cards.Count switch
            {
                0 => "没找到设备 —— 确认手机已打开文件闪传且和电脑连同一个网络",
                1 => "发现 1 台设备，点击卡片即可连接",
                _ => $"发现 {cards.Count} 台设备，点击卡片即可连接（绿点 = 在线）"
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





    private async void Rescan_Click(object sender, RoutedEventArgs e) => await RefreshAsync(withLanScan: true);

    private async void DeviceGrid_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is DeviceCardVM c) await ConnectAsync(c.Device);
    }

    /// <summary>卡片右键：收藏 / 取消收藏 / 忽略。</summary>
    private void DeviceGrid_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        var card = EntryCardFrom(e.OriginalSource);
        if (card is null) return;
        var menu = new MenuFlyout();
        var favText = AppSettings.IsFavorite(card.Device.ConnectUrl) ? "取消收藏" : "收藏";
        var fav = new MenuFlyoutItem
        {
            Text = favText,
            Icon = new FontIcon { Glyph = AppSettings.IsFavorite(card.Device.ConnectUrl) ? "\uE735" : "\uE734" }
        };
        fav.Click += (_, _) => { AppSettings.ToggleFavorite(card.Device.ConnectUrl); _ = RefreshAsync(withLanScan: false); };
        menu.Items.Add(fav);
        var ignore = new MenuFlyoutItem
        {
            Text = "忽略此设备",
            Icon = new FontIcon { Glyph = "\uE74D" }
        };
        ignore.Click += (_, _) => { AppSettings.Ignore(card.Device.ConnectUrl); _ = RefreshAsync(withLanScan: false); };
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
        if (_connecting) return;
        _connecting = true;
        RescanButton.IsEnabled = false;
        StatusText.Text = $"正在连接 {device.ConnectUrl} …";
        try
        {
            var session = await DeviceSession.ConnectAsync(device);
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
