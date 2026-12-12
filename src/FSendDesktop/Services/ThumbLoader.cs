using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Storage.Streams;

namespace FSendDesktop.Services;

/// <summary>
/// 图片缩略图加载：/file?path=..&download=true → 字节缓存 → InMemoryRandomAccessStream。
/// （MemoryStream.AsRandomAccessStream 不支持 CloneStream，所以缓存原始字节、每次新建流）
/// </summary>
public sealed class ThumbLoader : IDisposable
{
    private static readonly Lazy<ThumbLoader> _inst = new(() => new ThumbLoader());
    public static ThumbLoader Instance => _inst.Value;

    private readonly object _gate = new();
    private readonly Dictionary<string, byte[]> _cache = new();
    private readonly Queue<string> _order = new();
    private long _bytes;
    private const long MaxBytes = 96L * 1024 * 1024;   // 缓存上限 96MB

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(20) };

    /// <summary>取缩略图流（缓存命中或下载）；失败返回 null。每次返回全新的可读流。</summary>
    public async Task<IRandomAccessStream?> GetAsync(string baseUrl, string path, long timestamp, CancellationToken ct)
    {
        var key = $"{baseUrl}|{path}|{timestamp}";
        byte[]? data;
        lock (_gate)
        {
            _cache.TryGetValue(key, out data);
        }
        if (data is not null) return await StreamFromBytesAsync(data);

        try
        {
            if (!UrlGuard.IsAllowedDeviceUrl(baseUrl, out var baseUri)) return null;
            var url = new Uri(baseUri, $"file?path={Uri.EscapeDataString(path)}&download=true");
            using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode) return null;

            using var ms = new MemoryStream();
            await (await resp.Content.ReadAsStreamAsync(ct)).CopyToAsync(ms, ct);
            data = ms.ToArray();

            lock (_gate)
            {
                if (!_cache.ContainsKey(key))
                {
                    _cache[key] = data;
                    _order.Enqueue(key);
                    _bytes += data.Length;
                    while (_bytes > MaxBytes && _order.TryDequeue(out var oldest))
                    {
                        if (_cache.Remove(oldest, out var old)) _bytes -= old.Length;
                    }
                }
            }
            return await StreamFromBytesAsync(data);
        }
        catch (Exception ex)
        {
            FSendDesktop.Infrastructure.Log.Write("ThumbLoader", $"{path} !! {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>按路径移除缩略图缓存（删除或重命名后调用）。</summary>
    public void Invalidate(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        lock (_gate)
        {
            var toRemove = new List<string>();
            foreach (var k in _cache.Keys)
            {
                var first = k.IndexOf('|');
                var last = k.LastIndexOf('|');
                if (first >= 0 && last > first &&
                    k.AsSpan(first + 1, last - first - 1).Equals(path.AsSpan(), StringComparison.Ordinal))
                {
                    toRemove.Add(k);
                }
            }
            foreach (var k in toRemove)
            {
                if (_cache.Remove(k, out var old)) _bytes -= old.Length;
            }
        }
    }

    private static async Task<IRandomAccessStream> StreamFromBytesAsync(byte[] data)
    {
        var s = new InMemoryRandomAccessStream();
        await s.WriteAsync(data.AsBuffer());
        s.Seek(0);
        return s;
    }

    public void Dispose() => _http.Dispose();
}
