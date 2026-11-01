using System.Text.Json;
using FSendDesktop.Models;

namespace FSendDesktop.Services;

/// <summary>本地设置：有包身份用 LocalSettings，否则退回 %LOCALAPPDATA% JSON。</summary>
public static class AppSettings
{
    private static readonly Lazy<Dictionary<string, object?>> _store = new(LoadStore);
    private static readonly string _storePath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FSendDesktop", "settings.json");

    private static Dictionary<string, object?> LoadStore()
    {
        try
        {
            if (File.Exists(_storePath))
                return JsonSerializer.Deserialize<Dictionary<string, object?>>(File.ReadAllText(_storePath)) ?? new();
        }
        catch { }
        return new();
    }

    private static void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_storePath)!);
            File.WriteAllText(_storePath, JsonSerializer.Serialize(_store.Value));
        }
        catch { }
    }

    private static object? Get(string key) => _store.Value.TryGetValue(key, out var v) ? v : null;
    private static void Set(string key, object? v) { _store.Value[key] = v; Save(); }

    public static string DownloadFolder
    {
        get => Get("downloadFolder") as string is { Length: > 0 } v ? v : DefaultDownloadFolder();
        set => Set("downloadFolder", value);
    }

    /// <summary>默认下载到 Downloads\文件闪传（独立目录便于点击打开/删除检测）。</summary>
    private static string DefaultDownloadFolder()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "文件闪传");
        try { Directory.CreateDirectory(dir); } catch { }
        return dir;
    }

    public static string ThemeMode
    {
        get => Get("themeMode") as string ?? "system";   // light | dark | system
        set => Set("themeMode", value);
    }

    // ---------- 设备收藏 / 忽略 / 自动连接 ----------

    public static List<string> FavoriteUrls
    {
        get
        {
            try
            {
                if (Get("favoriteUrls") is string json && json.Length > 0)
                    return JsonSerializer.Deserialize<List<string>>(json) ?? new();
            }
            catch { }
            return new();
        }
        set => Set("favoriteUrls", JsonSerializer.Serialize(value));
    }

    public static List<string> IgnoredUrls
    {
        get
        {
            try
            {
                if (Get("ignoredUrls") is string json && json.Length > 0)
                    return JsonSerializer.Deserialize<List<string>>(json) ?? new();
            }
            catch { }
            return new();
        }
        set => Set("ignoredUrls", JsonSerializer.Serialize(value));
    }

    public static bool AutoConnectFavorite
    {
        get => Get("autoConnectFavorite") as bool? ?? false;
        set => Set("autoConnectFavorite", value);
    }

    public static bool IsFavorite(string url) => FavoriteUrls.Any(u => u.Equals(url, StringComparison.OrdinalIgnoreCase));
    public static bool IsIgnored(string url) => IgnoredUrls.Any(u => u.Equals(url, StringComparison.OrdinalIgnoreCase));

    public static void ToggleFavorite(string url)
    {
        var list = FavoriteUrls;
        if (list.RemoveAll(u => u.Equals(url, StringComparison.OrdinalIgnoreCase)) == 0) list.Add(url);
        FavoriteUrls = list;
    }

    public static void Ignore(string url)
    {
        var list = FavoriteUrls;
        list.RemoveAll(u => u.Equals(url, StringComparison.OrdinalIgnoreCase));
        FavoriteUrls = list;
        var ign = IgnoredUrls;
        if (!ign.Any(u => u.Equals(url, StringComparison.OrdinalIgnoreCase))) ign.Add(url);
        IgnoredUrls = ign;
    }

    // ---------- 最近在线记录（连接页缓存先行显示用） ----------

    public static List<string> LastOnlineUrls
    {
        get
        {
            try
            {
                if (Get("lastOnlineUrls") is string json && json.Length > 0)
                    return JsonSerializer.Deserialize<List<string>>(json) ?? new();
            }
            catch { }
            return new();
        }
        set => Set("lastOnlineUrls", JsonSerializer.Serialize(value));
    }

    public static bool WasOnline(string url) =>
        LastOnlineUrls.Any(u => u.Equals(url, StringComparison.OrdinalIgnoreCase));

    public static void MarkOnline(string url, bool online)
    {
        var list = LastOnlineUrls;
        bool existed = list.RemoveAll(u => u.Equals(url, StringComparison.OrdinalIgnoreCase)) > 0;
        if (online)
        {
            list.Insert(0, url);
            if (list.Count > 24) list = list.Take(24).ToList();
        }
        if (existed || online) LastOnlineUrls = list;
    }

    public static List<DeviceCandidate> LoadHistory()
    {
        try
        {
            if (Get("deviceHistory") is string json && json.Length > 0)
                return JsonSerializer.Deserialize<List<DeviceCandidate>>(json) ?? new();
        }
        catch { }
        return new();
    }

    public static void AddHistory(DeviceCandidate device)
    {
        var list = LoadHistory();
        list.RemoveAll(d => d.ConnectUrl.Equals(device.ConnectUrl, StringComparison.OrdinalIgnoreCase));
        list.Insert(0, device);
        if (list.Count > 12) list = list.Take(12).ToList();
        Set("deviceHistory", JsonSerializer.Serialize(list));
    }

    public static void ClearHistory() => Set("deviceHistory", null);
}
