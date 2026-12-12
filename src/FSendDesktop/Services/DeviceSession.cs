using System.IO;
using System.Net;
using FSendDesktop.Models;

namespace FSendDesktop.Services;

/// <summary>连接会话：一台设备的客户端 + WS 生命周期与消息事件（一窗一会话）。</summary>
public sealed class DeviceSession : IDisposable
{
    private CancellationTokenSource? _wsCts;

    public DeviceCandidate Device { get; }
    public DeviceInfoResult? Info { get; private set; }
    public FSendClient Client { get; }

    public event Action<bool>? ConnectedChanged;
    public event Action<MessageItem>? MessageReceived;
    public event Action<MessageItem>? MessageUpdated;
    public event Action<long>? MessageDeleted;
    public event Action? MessagesCleared;

    public bool IsConnected { get; private set; }

    private DeviceSession(DeviceCandidate device, DeviceInfoResult info)
    {
        Device = device;
        Info = info;
        Client = new FSendClient(device.ConnectUrl);
    }

    public static async Task<DeviceSession> ConnectAsync(DeviceCandidate device, CancellationToken ct = default)
    {
        var probe = new FSendClient(device.ConnectUrl);
        var info = await probe.GetDeviceInfoAsync(ct);
        if (info is null || info.Code != 0)
            throw new InvalidOperationException("设备没有响应 deviceInfo，确认手机上已打开文件闪传");
        var session = new DeviceSession(device, info);
        probe.Dispose();
        session.StartWebSocket();
        return session;
    }

    private void StartWebSocket()
    {
        _wsCts = new CancellationTokenSource();
        var cts = _wsCts;
        _ = Task.Run(async () =>
        {
            await Client.RunWebSocketAsync(
                m => MessageReceived?.Invoke(m),
                m => MessageUpdated?.Invoke(m),
                id => MessageDeleted?.Invoke(id),
                () => MessagesCleared?.Invoke(),
                _ => { },
                ok =>
                {
                    IsConnected = ok;
                    ConnectedChanged?.Invoke(ok);
                },
                cts.Token);
        });
    }

    public Task SendTextAsync(string text, CancellationToken ct = default) => Client.SendTextAsync(text, ct);

    public void Dispose()
    {
        try { _wsCts?.Cancel(); } catch { }
        Client.Dispose();
    }
}

/// <summary>设备发现：云端注册表 + 局域网扫描 + 手动探测。</summary>
public static class DeviceDiscoveryService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(4) };
    private static readonly HttpClient ProbeHttp = new() { Timeout = TimeSpan.FromMilliseconds(1200) };

    private static readonly string[] VirtualNicKeywords =
    [
        "vethernet", "hyper-v", "wsl", "vmware", "virtualbox", "virtual",
        "docker", "tap-", "tun", "wireguard", "tailscale", "zerotier",
        "clash", "npcap", "bluetooth", "loopback"
    ];

    /// <summary>fsend.cn 云端在线设备（与官方网页同源，匿名可用）。</summary>
    public static async Task<List<DeviceCandidate>> GetCloudDevicesAsync(CancellationToken ct = default)
    {
        var list = new List<DeviceCandidate>();
        try
        {
            var url = "https://fsend.cn/api/deviceList";
            if (!UrlGuard.IsSafeInternetUrl(url, out var uri)) return list;
            using var resp = await Http.GetAsync(uri, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            var data = System.Text.Json.JsonSerializer.Deserialize<CloudDeviceListResult>(body);
            if (data?.Code != 0) return list;
            foreach (var d in data.DeviceList)
            {
                foreach (var a in d.ConnectionAddress)
                {
                    if (UrlGuard.IsAllowedDeviceUrl(a.ConnectUrl, out _))
                    {
                        list.Add(new DeviceCandidate
                        {
                            Name = string.IsNullOrEmpty(d.Name) ? a.ConnectUrl : d.Name,
                            ConnectUrl = a.ConnectUrl.TrimEnd('/'),
                            Source = "cloud",
                            DeviceId = d.DeviceId,
                            AppVersion = d.AppVersion
                        });
                        break; // 每台设备取第一个可用地址
                    }
                }
            }
        }
        catch
        {
            // 云端不可达不阻塞（离线场景走局域网扫描/手动）
        }
        return list;
    }

    /// <summary>探测单台设备是否为文件闪传服务（先 450ms TCP 预检端口，再发 HTTP /deviceInfo）。</summary>
    public static async Task<DeviceInfoResult?> ProbeAsync(string baseUrl, CancellationToken ct = default)
    {
        try
        {
            if (!UrlGuard.IsAllowedDeviceUrl(baseUrl, out var uri)) return null;

            using (var tcp = new System.Net.Sockets.TcpClient())
            using (var tcpTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                tcpTimeout.CancelAfter(450);
                await tcp.ConnectAsync(uri.Host, uri.Port, tcpTimeout.Token);
            }

            using var httpTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            httpTimeout.CancelAfter(1200);
            var infoUri = new Uri(uri.GetLeftPart(UriPartial.Authority) + "/deviceInfo");
            using var resp = await ProbeHttp.GetAsync(infoUri, httpTimeout.Token);
            if (!resp.IsSuccessStatusCode) return null;
            var body = await resp.Content.ReadAsStringAsync(httpTimeout.Token);
            var info = System.Text.Json.JsonSerializer.Deserialize<DeviceInfoResult>(body,
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            return info is { Code: 0 } ? info : null;
        }
        catch { return null; }
    }

    /// <summary>扫描本机所在 IPv4 网段的 2333 端口（/24，最多 254 个地址），发现即回调上屏。</summary>
    public static async Task<List<DeviceCandidate>> ScanLanAsync(
        IProgress<int>? progress, CancellationToken ct = default, Action<DeviceCandidate>? onFound = null)
    {
        var result = new List<DeviceCandidate>();
        var myIps = GetLocalIPv4s();
        var targets = new List<string>();
        foreach (var ip in myIps)
        {
            var b = ip.GetAddressBytes();
            if (b[0] == 169 && b[1] == 254) continue;   // 链路本地跳过
            if (IPAddress.IsLoopback(ip)) continue;
            for (int i = 1; i <= 254; i++)
            {
                if (b[3] == (byte)i) continue;
                targets.Add($"http://{b[0]}.{b[1]}.{b[2]}.{i}:2333");
            }
        }

        int done = 0;
        using var gate = new SemaphoreSlim(128);
        var tasks = targets.Select(async t =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var info = await ProbeAsync(t, ct);
                if (info is not null)
                {
                    var cand = new DeviceCandidate
                    {
                        Name = string.IsNullOrEmpty(info.DeviceName) ? t : info.DeviceName,
                        ConnectUrl = t,
                        Source = "lan",
                        AppVersion = info.AppVersion
                    };
                    lock (result) result.Add(cand);
                    onFound?.Invoke(cand);
                }
            }
            finally
            {
                gate.Release();
                progress?.Report(Interlocked.Increment(ref done));
            }
        }).ToList();

        await Task.WhenAll(tasks);
        return result;
    }

    private static List<IPAddress> GetLocalIPv4s()
    {
        var preferred = new List<IPAddress>();
        var fallback = new List<IPAddress>();
        try
        {
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is System.Net.NetworkInformation.NetworkInterfaceType.Loopback
                    or System.Net.NetworkInformation.NetworkInterfaceType.Tunnel
                    or System.Net.NetworkInformation.NetworkInterfaceType.Ppp) continue;

                var label = $"{nic.Name} {nic.Description}";
                if (VirtualNicKeywords.Any(k => label.Contains(k, StringComparison.OrdinalIgnoreCase))) continue;

                var props = nic.GetIPProperties();
                bool hasGateway = props.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                    !IPAddress.Any.Equals(g.Address));

                foreach (var addr in props.UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                    var b = addr.Address.GetAddressBytes();
                    if (b[0] == 169 && b[1] == 254) continue;
                    if (IPAddress.IsLoopback(addr.Address)) continue;

                    if (hasGateway) preferred.Add(addr.Address);
                    else fallback.Add(addr.Address);
                }
            }
        }
        catch { }
        return preferred.Count > 0 ? preferred : fallback;
    }
}
