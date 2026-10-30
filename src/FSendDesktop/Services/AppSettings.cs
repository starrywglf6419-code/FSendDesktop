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

    private static string DefaultDownloadFolder()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    public static string ThemeMode
    {
        get => Get("themeMode") as string ?? "system";   // light | dark | system
        set => Set("themeMode", value);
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
