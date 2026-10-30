using System.IO;
using System.Net;
using FSendDesktop.Models;

namespace FSendDesktop.Services;

/// <summary>连接会话：当前设备 + 客户端 + WS 生命周期与消息事件。</summary>
public sealed class DeviceSession : IDisposable
{
    private CancellationTokenSource? _wsCts;

    public static DeviceSession? Current { get; private set; }

    public DeviceCandidate Device { get; }
    public DeviceInfoResult? Info { get; private set; }
    public FSendClient Client { get; }

    public event Action<bool>? ConnectedChanged;
    public event Action<MessageItem>? MessageReceived;
    public event Action<MessageItem>? MessageUpdated;
    public event Action<long>? MessageDeleted;
    public event Action? MessagesCleared;

    /// <summary>全局连接状态广播（供主窗口 InfoBar）：消息 + 是否已连接。</summary>
    public static event Action<string, bool>? GlobalStatusChanged;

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
        Current?.Dispose();
        Current = session;
        GlobalStatusChanged?.Invoke($"已连接 {info.DeviceName}", true);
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
                    if (!ok) GlobalStatusChanged?.Invoke($"与 {Info?.DeviceName ?? Device.Name} 的连接断开，正在重连…", false);
                },
                cts.Token);
        });
    }

    public Task SendTextAsync(string text, CancellationToken ct = default) => Client.SendTextAsync(text, ct);

    public void Dispose()
    {
        try { _wsCts?.Cancel(); } catch { }
        Client.Dispose();
        if (Current == this) Current = null;
    }
}

/// <summary>设备发现：云端注册表 + 局域网扫描 + 手动探测。</summary>
public static class DeviceDiscoveryService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };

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

    /// <summary>探测单台设备是否为文件闪传服务。</summary>
    public static async Task<DeviceInfoResult?> ProbeAsync(string baseUrl, CancellationToken ct = default)
    {
        try
        {
            if (!UrlGuard.IsAllowedDeviceUrl(baseUrl, out _)) return null;
            using var probe = new FSendClient(baseUrl);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(1500));
            var info = await probe.GetDeviceInfoAsync(timeout.Token);
            return info is { Code: 0 } ? info : null;
        }
        catch { return null; }
    }

    /// <summary>扫描本机所在 IPv4 网段的 2333 端口（/24，最多 254 个地址）。</summary>
    public static async Task<List<DeviceCandidate>> ScanLanAsync(
        IProgress<int>? progress, CancellationToken ct = default)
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
        using var gate = new SemaphoreSlim(64);
        var tasks = targets.Select(async t =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var info = await ProbeAsync(t, ct);
                if (info is not null)
                {
                    lock (result)
                        result.Add(new DeviceCandidate
                        {
                            Name = string.IsNullOrEmpty(info.DeviceName) ? t : info.DeviceName,
                            ConnectUrl = t,
                            Source = "lan",
                            AppVersion = info.AppVersion
                        });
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

    private static List<System.Net.IPAddress> GetLocalIPv4s()
    {
        var list = new List<System.Net.IPAddress>();
        try
        {
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
                foreach (var addr in nic.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                        list.Add(addr.Address);
                }
            }
        }
        catch { }
        return list;
    }
}
