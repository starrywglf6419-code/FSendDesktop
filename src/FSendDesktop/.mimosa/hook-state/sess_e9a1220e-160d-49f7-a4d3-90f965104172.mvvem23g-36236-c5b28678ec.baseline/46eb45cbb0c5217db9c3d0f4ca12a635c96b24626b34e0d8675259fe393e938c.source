using System.Net;

namespace FSendDesktop.Services;

/// <summary>
/// 出站 URL 安全校验。
/// - 互联网 URL（云端 API）：仅 http/https，拒绝 localhost、环回、私网与保留地址。
/// - 设备直连 URL：本应用的核心用途就是连接用户自己手机所在的局域网地址，
///   因此允许私网网段（10/172.16-31/192.168），但始终拒绝环回与链路本地元数据端点。
/// </summary>
public static class UrlGuard
{
    public static bool TryParseHttpUrl(string? input, out Uri uri)
    {
        uri = new Uri("http://invalid.invalid");
        if (string.IsNullOrWhiteSpace(input)) return false;
        if (!Uri.TryCreate(input.Trim(), UriKind.Absolute, out var u)) return false;
        if (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps) return false;
        uri = u;
        return true;
    }

    private static bool IsLoopbackHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || IPAddress.TryParse(host, out var ip) && (IPAddress.IsLoopback(ip) || IsMetadataEndpoint(ip));

    private static bool IsMetadataEndpoint(IPAddress ip) =>
        // 云元数据服务保留地址（169.254.169.254 等）
        ip.Equals(IPAddress.Parse("169.254.169.254")) || ip.Equals(IPAddress.Parse("169.254.169.253"));

    private static bool IsPrivateLan(IPAddress ip)
    {
        if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] == 10
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168);
    }

    /// <summary>互联网目标：拒绝环回/私网/保留。</summary>
    public static bool IsSafeInternetUrl(string? input, out Uri uri)
    {
        if (!TryParseHttpUrl(input, out uri)) return false;
        var host = uri.IdnHost;
        if (IsLoopbackHost(host)) return false;
        if (IPAddress.TryParse(host, out var ip))
        {
            if (IPAddress.IsLoopback(ip) || IsMetadataEndpoint(ip)) return false;
            if (IsPrivateLan(ip)) return false;
        }
        return true;
    }

    /// <summary>
    /// 设备直连目标：允许局域网私网地址（10/172.16-31/192.168）；
    /// 主机名（如 WSA 的 mDNS 名）放行，环回与元数据端点始终拒绝。
    /// </summary>
    public static bool IsAllowedDeviceUrl(string? input, out Uri uri)
    {
        if (!TryParseHttpUrl(input, out uri)) return false;
        var host = uri.IdnHost;
        if (IsLoopbackHost(host)) return false;
        if (IPAddress.TryParse(host, out var ip) && IsMetadataEndpoint(ip)) return false;
        return true;
    }
}
