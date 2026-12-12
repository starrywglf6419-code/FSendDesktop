using System.Text.Json;
using FSendDesktop.Models;

namespace FSendDesktop.Services;

/// <summary>本地设置：有包身份用 LocalSettings，否则退回 %LOCALAPPDATA% JSON。</summary>
public static class AppSettings
{
    private static readonly object _gate = new();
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

    private static object? Get(string key) { lock (_gate) return _store.Value.TryGetValue(key, out var v) ? v : null; }
    private static void Set(string key, object? v) { lock (_gate) { _store.Value[key] = v; Save(); } }

    private static string? GetString(string key) => Get(key) switch
    {
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } el => el.GetString(),
        _ => null
    };

    private static bool GetBool(string key, bool fallback = false) => Get(key) switch
    {
        bool b => b,
        JsonElement { ValueKind: JsonValueKind.True } => true,
        JsonElement { ValueKind: JsonValueKind.False } => false,
        _ => fallback
    };

    public static string DownloadFolder
    {
        get => GetString("downloadFolder") is { Length: > 0 } v ? v : DefaultDownloadFolder();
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
        get => GetString("themeMode") ?? "system";   // light | dark | system
        set => Set("themeMode", value);
    }

    // ---------- 设备收藏 / 忽略 / 自动连接 ----------

    private static bool IsUrlLikeName(string? name) =>
        string.IsNullOrWhiteSpace(name) ||
        name.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 同一设备判定：
    /// 1) 双方都有 DeviceId 时严格按 DeviceId 匹配；
    /// 2) 否则若 ConnectUrl 相同则匹配；
    /// 3) 否则若双方都有非 URL 形态的设备名且一致，则判定为同一设备（支持动态 IP 变更后识别）。
    /// </summary>
    public static bool IsSameDevice(
        string? idA, string? nameA, string? urlA,
        string? idB, string? nameB, string? urlB)
    {
        if (!string.IsNullOrWhiteSpace(idA) && !string.IsNullOrWhiteSpace(idB))
            return idA.Trim().Equals(idB.Trim(), StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(urlA) && !string.IsNullOrWhiteSpace(urlB) &&
            urlA.Trim().Equals(urlB.Trim(), StringComparison.OrdinalIgnoreCase))
            return true;

        if (!IsUrlLikeName(nameA) && !IsUrlLikeName(nameB))
            return nameA!.Trim().Equals(nameB!.Trim(), StringComparison.OrdinalIgnoreCase);

        return false;
    }

    public static bool IsSameDevice(DeviceCandidate a, DeviceCandidate b) =>
        IsSameDevice(a.DeviceId, a.Name, a.ConnectUrl, b.DeviceId, b.Name, b.ConnectUrl);

    public static bool IsSameDevice(FavoriteDevice f, DeviceCandidate d) =>
        IsSameDevice(f.DeviceId, f.Name, f.ConnectUrl, d.DeviceId, d.Name, d.ConnectUrl);

    public static List<FavoriteDevice> LoadFavorites()
    {
        try
        {
            if (GetString("favoriteDevices") is { Length: > 0 } json)
            {
                var list = JsonSerializer.Deserialize<List<FavoriteDevice>>(json);
                if (list is { Count: > 0 }) return list;
            }
        }
        catch { }

        // 兼容迁移旧版仅存 URL 的 favoriteUrls
        var legacy = LegacyFavoriteUrls;
        if (legacy.Count > 0)
        {
            var history = LoadHistory();
            var migrated = legacy.Select(url =>
            {
                var h = history.FirstOrDefault(x => x.ConnectUrl.Equals(url, StringComparison.OrdinalIgnoreCase));
                return new FavoriteDevice
                {
                    DeviceId = h?.DeviceId,
                    Name = h is not null && !IsUrlLikeName(h.Name) ? h.Name : "",
                    ConnectUrl = url
                };
            }).ToList();
            SaveFavorites(migrated);
            return migrated;
        }
        return new();
    }

    public static void SaveFavorites(List<FavoriteDevice> list)
    {
        Set("favoriteDevices", JsonSerializer.Serialize(list));
        Set("favoriteUrls", JsonSerializer.Serialize(
            list.Select(f => f.ConnectUrl).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase).ToList()));
    }

    private static List<string> LegacyFavoriteUrls
    {
        get
        {
            try
            {
                if (GetString("favoriteUrls") is { Length: > 0 } json)
                    return JsonSerializer.Deserialize<List<string>>(json) ?? new();
            }
            catch { }
            return new();
        }
    }

    public static List<string> FavoriteUrls
    {
        get => LoadFavorites().Select(f => f.ConnectUrl).Where(u => !string.IsNullOrWhiteSpace(u)).ToList();
        set
        {
            var history = LoadHistory();
            var list = value.Select(url =>
            {
                var h = history.FirstOrDefault(x => x.ConnectUrl.Equals(url, StringComparison.OrdinalIgnoreCase));
                return new FavoriteDevice
                {
                    DeviceId = h?.DeviceId,
                    Name = h is not null && !IsUrlLikeName(h.Name) ? h.Name : "",
                    ConnectUrl = url
                };
            }).ToList();
            SaveFavorites(list);
        }
    }

    public static List<string> IgnoredUrls
    {
        get
        {
            try
            {
                if (GetString("ignoredUrls") is { Length: > 0 } json)
                    return JsonSerializer.Deserialize<List<string>>(json) ?? new();
            }
            catch { }
            return new();
        }
        set => Set("ignoredUrls", JsonSerializer.Serialize(value));
    }

    public static bool AutoConnectFavorite
    {
        get => GetBool("autoConnectFavorite");
        set => Set("autoConnectFavorite", value);
    }

    public static bool IsFavorite(string url) =>
        LoadFavorites().Any(f => f.ConnectUrl.Equals(url, StringComparison.OrdinalIgnoreCase));

    public static bool IsFavorite(DeviceCandidate device) =>
        LoadFavorites().Any(f => IsSameDevice(f, device));

    public static bool IsIgnored(string url) => IgnoredUrls.Any(u => u.Equals(url, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 同步新发现/已连接设备的信息到收藏与历史：
    /// 若命中收藏设备（按 DeviceId / URL / 设备名），自动刷新其最新 ConnectUrl 并补全 DeviceId/Name。
    /// </summary>
    public static bool SyncDiscoveredDevice(DeviceCandidate device)
    {
        var favs = LoadFavorites();
        bool matched = false;
        bool changed = false;
        foreach (var f in favs)
        {
            if (!IsSameDevice(f, device)) continue;
            matched = true;
            if (!string.IsNullOrWhiteSpace(device.ConnectUrl) &&
                !f.ConnectUrl.Equals(device.ConnectUrl, StringComparison.OrdinalIgnoreCase))
            {
                f.ConnectUrl = device.ConnectUrl;
                changed = true;
            }
            if (string.IsNullOrWhiteSpace(f.DeviceId) && !string.IsNullOrWhiteSpace(device.DeviceId))
            {
                f.DeviceId = device.DeviceId;
                changed = true;
            }
            if (IsUrlLikeName(f.Name) && !IsUrlLikeName(device.Name))
            {
                f.Name = device.Name.Trim();
                changed = true;
            }
            if (string.IsNullOrWhiteSpace(device.DeviceId) && !string.IsNullOrWhiteSpace(f.DeviceId))
            {
                device.DeviceId = f.DeviceId;
            }
        }
        if (changed) SaveFavorites(favs);
        return matched;
    }

    public static void ToggleFavorite(DeviceCandidate device)
    {
        var list = LoadFavorites();
        if (list.RemoveAll(f => IsSameDevice(f, device)) == 0)
        {
            list.Add(new FavoriteDevice
            {
                DeviceId = device.DeviceId,
                Name = IsUrlLikeName(device.Name) ? "" : device.Name.Trim(),
                ConnectUrl = device.ConnectUrl
            });
        }
        SaveFavorites(list);
    }

    public static void ToggleFavorite(string url)
    {
        var h = LoadHistory().FirstOrDefault(x => x.ConnectUrl.Equals(url, StringComparison.OrdinalIgnoreCase));
        ToggleFavorite(h ?? new DeviceCandidate { ConnectUrl = url, Name = url });
    }

    public static void Ignore(DeviceCandidate device)
    {
        var list = LoadFavorites();
        if (list.RemoveAll(f => IsSameDevice(f, device)) > 0)
            SaveFavorites(list);
        var ign = IgnoredUrls;
        if (!string.IsNullOrWhiteSpace(device.ConnectUrl) &&
            !ign.Any(u => u.Equals(device.ConnectUrl, StringComparison.OrdinalIgnoreCase)))
        {
            ign.Add(device.ConnectUrl);
            IgnoredUrls = ign;
        }
    }

    public static void Ignore(string url) => Ignore(new DeviceCandidate { ConnectUrl = url, Name = url });

    // ---------- 最近在线记录（连接页缓存先行显示用） ----------

    public static List<string> LastOnlineUrls
    {
        get
        {
            try
            {
                if (GetString("lastOnlineUrls") is { Length: > 0 } json)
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
            if (GetString("deviceHistory") is { Length: > 0 } json)
                return JsonSerializer.Deserialize<List<DeviceCandidate>>(json) ?? new();
        }
        catch { }
        return new();
    }

    public static void AddHistory(DeviceCandidate device)
    {
        var list = LoadHistory();
        var existingId = list.FirstOrDefault(d => IsSameDevice(d, device) && !string.IsNullOrWhiteSpace(d.DeviceId))?.DeviceId;
        if (string.IsNullOrWhiteSpace(device.DeviceId) && !string.IsNullOrWhiteSpace(existingId))
            device.DeviceId = existingId;

        list.RemoveAll(d => IsSameDevice(d, device));
        list.Insert(0, device);
        if (list.Count > 12) list = list.Take(12).ToList();
        Set("deviceHistory", JsonSerializer.Serialize(list));
    }

    public static void ClearHistory() => Set("deviceHistory", null);
}
