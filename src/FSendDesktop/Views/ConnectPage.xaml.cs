using System.Collections.ObjectModel;
using FSendDesktop.Infrastructure;
using FSendDesktop.Models;
using FSendDesktop.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace FSendDesktop.Views;

public sealed partial class ConnectPage : Page
{
    public ObservableCollection<DeviceCandidate> Devices { get; } = new();

    private bool _busy;
    private bool _connecting;

    private MainWindow? Owner => WindowHelper.FindOwnerWindow(this);

    public ConnectPage()
    {
        InitializeComponent();
        DeviceGrid.ItemsSource = Devices;
        Loaded += async (_, _) =>
        {
            UpdateConnectedCard();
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
            Devices.Clear();

            // 历史
            foreach (var h in AppSettings.LoadHistory())
                Devices.Add(new DeviceCandidate { Name = h.Name, ConnectUrl = h.ConnectUrl, Source = "history", DeviceId = h.DeviceId, AppVersion = h.AppVersion });

            // 云端（与官网同源）
            var cloud = await DeviceDiscoveryService.GetCloudDevicesAsync();
            foreach (var d in cloud) AddUnique(d);
            StatusText.Text = withLanScan ? "正在扫描局域网 2333 端口…" : $"已发现 {Devices.Count} 台设备";
            if (Devices.Count == 0 && !withLanScan)
                StatusText.Text = "云端没有在线设备，试试刷新扫描局域网或手动输入地址";

            if (withLanScan)
            {
                var lan = await DeviceDiscoveryService.ScanLanAsync(new Progress<int>(n =>
                    StatusText.Text = $"正在扫描局域网… {n}"));
                foreach (var d in lan) AddUnique(d);
            }

            StatusText.Text = Devices.Count switch
            {
                0 => "没找到设备 —— 确认手机已打开文件闪传且和电脑连同一个网络",
                1 => "发现 1 台设备，点击卡片即可连接",
                _ => $"发现 {Devices.Count} 台设备，点击卡片即可连接"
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

    private void AddUnique(DeviceCandidate d)
    {
        if (Devices.Any(x => x.ConnectUrl.Equals(d.ConnectUrl, StringComparison.OrdinalIgnoreCase))) return;
        var old = Devices.FirstOrDefault(x => x.ConnectUrl.Equals(d.ConnectUrl, StringComparison.OrdinalIgnoreCase));
        if (old is not null) Devices.Remove(old);
        Devices.Add(d);
    }

    private async void Rescan_Click(object sender, RoutedEventArgs e) => await RefreshAsync(withLanScan: true);

    private async void DeviceGrid_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is DeviceCandidate d) await ConnectAsync(d);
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
