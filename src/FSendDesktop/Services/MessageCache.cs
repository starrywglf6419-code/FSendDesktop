using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FSendDesktop.Infrastructure;
using FSendDesktop.Models;

namespace FSendDesktop.Services;

/// <summary>
/// 消息页本地缓存：按设备稳定标识将最近最多 500 条消息持久化到 %LocalAppData%\FSendDesktop\cache\。
/// 采用原子写入防止异常中断损坏文件，所有读写均做异常兜底。
/// </summary>
public static class MessageCache
{
    public const int MaxCachedMessages = 500;

    private static readonly object _gate = new();
    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web);

    private static string CacheDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FSendDesktop",
        "cache");

    /// <summary>生成设备的稳定缓存键：优先 DeviceId，其次非 URL 设备名，最后回退 BaseUrl。</summary>
    public static string GetDeviceKey(DeviceSession session)
    {
        if (!string.IsNullOrWhiteSpace(session.Device.DeviceId))
            return $"id:{session.Device.DeviceId.Trim().ToLowerInvariant()}";

        var name = !string.IsNullOrWhiteSpace(session.Info?.DeviceName)
            ? session.Info.DeviceName
            : session.Device.Name;
        if (!string.IsNullOrWhiteSpace(name)
            && !name.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !name.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return $"name:{name.Trim().ToLowerInvariant()}";
        }

        var url = !string.IsNullOrWhiteSpace(session.Client.BaseUrl)
            ? session.Client.BaseUrl
            : session.Device.ConnectUrl;
        return $"url:{url.Trim().TrimEnd('/').ToLowerInvariant()}";
    }

    private static string GetCacheFilePath(string deviceKey)
    {
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(deviceKey));
        var hashHex = Convert.ToHexString(hashBytes)[..24].ToLowerInvariant();
        return Path.Combine(CacheDir, $"messages_{hashHex}.json");
    }

    /// <summary>同步读取缓存消息列表（失败或不存在时返回空列表）。</summary>
    public static List<MessageItem> Load(string deviceKey)
    {
        if (string.IsNullOrWhiteSpace(deviceKey)) return new();
        try
        {
            var path = GetCacheFilePath(deviceKey);
            lock (_gate)
            {
                if (!File.Exists(path)) return new();
                var json = File.ReadAllText(path, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(json)) return new();
                var list = JsonSerializer.Deserialize<List<MessageItem>>(json, _jsonOptions);
                return list is { Count: > 0 } ? TrimToMax(list) : new();
            }
        }
        catch (Exception ex)
        {
            Log.Write("MessageCache", $"Load failed: {ex.Message}");
            return new();
        }
    }

    /// <summary>原子写入缓存（仅保留最近最多 500 条）。</summary>
    public static void Save(string deviceKey, IReadOnlyList<MessageItem> messages)
    {
        if (string.IsNullOrWhiteSpace(deviceKey)) return;
        try
        {
            var toSave = TrimToMax(messages);
            var json = JsonSerializer.Serialize(toSave, _jsonOptions);
            var path = GetCacheFilePath(deviceKey);
            var dir = Path.GetDirectoryName(path)!;

            lock (_gate)
            {
                Directory.CreateDirectory(dir);
                var tmpPath = $"{path}.{Guid.NewGuid():N}.tmp";
                try
                {
                    File.WriteAllText(tmpPath, json, Encoding.UTF8);
                    File.Move(tmpPath, path, overwrite: true);
                }
                finally
                {
                    if (File.Exists(tmpPath))
                    {
                        try { File.Delete(tmpPath); } catch { }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Write("MessageCache", $"Save failed: {ex.Message}");
        }
    }

    /// <summary>后台异步写入缓存。</summary>
    public static Task SaveAsync(string deviceKey, IReadOnlyList<MessageItem> messages)
    {
        var snapshot = messages.ToList();
        return Task.Run(() => Save(deviceKey, snapshot));
    }

    /// <summary>清空指定设备的本地消息缓存。</summary>
    public static void Clear(string deviceKey)
    {
        if (string.IsNullOrWhiteSpace(deviceKey)) return;
        try
        {
            var path = GetCacheFilePath(deviceKey);
            lock (_gate)
            {
                if (File.Exists(path)) File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            Log.Write("MessageCache", $"Clear failed: {ex.Message}");
        }
    }

    private static List<MessageItem> TrimToMax(IReadOnlyList<MessageItem> messages)
    {
        if (messages.Count <= MaxCachedMessages)
            return messages is List<MessageItem> list ? new List<MessageItem>(list) : messages.ToList();

        return messages.Skip(messages.Count - MaxCachedMessages).ToList();
    }
}
