using System.IO;
using System.Net.Http;
using Windows.Storage.Streams;

namespace FSendDesktop.Services;

/// <summary>
/// 图片缩略图加载：/file?path=..&download=true → 内存位图，带 LRU 缓存。
/// </summary>
public sealed class ThumbLoader : IDisposable
{
    private static readonly Lazy<ThumbLoader> _inst = new(() => new ThumbLoader());
    public static ThumbLoader Instance => _inst.Value;

    private sealed class Entry
    {
        public IRandomAccessStream? Stream;
        public long Timestamp;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _cache = new();
    private readonly Queue<string> _order = new();
    private const int MaxEntries = 240;

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>取缩略图流（缓存命中或下载）；失败返回 null。返回的流已在 Begin/End 状态。</summary>
    public async Task<IRandomAccessStream?> GetAsync(string baseUrl, string path, long timestamp, CancellationToken ct)
    {
        var key = $"{baseUrl}|{path}|{timestamp}";
        lock (_gate)
        {
            if (_cache.TryGetValue(key, out var hit) && hit.Stream is not null)
            {
                hit.Stream.Seek(0);
                return hit.Stream.CloneStream();
            }
        }

        try
        {
            if (!UrlGuard.IsAllowedDeviceUrl(baseUrl, out var baseUri)) return null;
            var url = new Uri(baseUri, $"file?path={Uri.EscapeDataString(path)}&download=true");
            using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode) return null;

            var ms = new MemoryStream();
            await (await resp.Content.ReadAsStreamAsync(ct)).CopyToAsync(ms, ct);
            ms.Position = 0;
            var ras = ms.AsRandomAccessStream();

            lock (_gate)
            {
                if (_cache.Count >= MaxEntries && _order.TryDequeue(out var oldest))
                {
                    if (_cache.Remove(oldest, out var old)) old.Stream?.Dispose();
                }
                _cache[key] = new Entry { Stream = ras, Timestamp = timestamp };
                _order.Enqueue(key);
            }
            ras.Seek(0);
            return ras.CloneStream();
        }
        catch
        {
            return null;
        }
    }

    public void Dispose() => _http.Dispose();
}
