using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace FSendDesktop.Models;

/// <summary>所有接口响应的公共字段（官方协议：code 0=成功）。</summary>
public class ApiResult
{
    [JsonPropertyName("code")] public int Code { get; set; }
    [JsonPropertyName("message")] public string Message { get; set; } = "";
}

/// <summary>文件/目录条目。注意：官方字段拼写就是 absoultePath。</summary>
public class FileEntry
{
    [JsonPropertyName("absoultePath")] public string AbsolutePath { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("isFolder")] public bool IsFolder { get; set; }
    [JsonPropertyName("isApplication")] public bool IsApplication { get; set; }
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("fileCount")] public int FileCount { get; set; }
    [JsonPropertyName("children")] public List<FileEntry> Children { get; set; } = new();
    [JsonPropertyName("updateTimestamp")] public long UpdateTimestamp { get; set; }
}

public class PathResult : ApiResult
{
    [JsonPropertyName("absoultePath")] public string AbsolutePath { get; set; } = "";
    [JsonPropertyName("children")] public List<FileEntry> Children { get; set; } = new();
}

public class DeviceInfoResult : ApiResult
{
    [JsonPropertyName("apiVersion")] public int ApiVersion { get; set; }
    [JsonPropertyName("appVersion")] public string AppVersion { get; set; } = "";
    [JsonPropertyName("deviceName")] public string DeviceName { get; set; } = "";
    [JsonPropertyName("system")] public string System { get; set; } = "";
}

public class CategoryListResult : ApiResult
{
    [JsonPropertyName("categoryList")] public List<string> CategoryList { get; set; } = new();
}

public class LocationItem
{
    [JsonPropertyName("albumId")] public string? AlbumId { get; set; }
    [JsonPropertyName("canRemove")] public bool CanRemove { get; set; }
    [JsonPropertyName("isAlbum")] public bool IsAlbum { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("remarkName")] public string? RemarkName { get; set; }
}

public class CustomLocationResult : ApiResult
{
    [JsonPropertyName("customLocationList")] public List<LocationItem> CustomLocationList { get; set; } = new();
    [JsonPropertyName("rootLocation")] public LocationItem? RootLocation { get; set; }
    [JsonPropertyName("sdCardLocationList")] public List<LocationItem> SdCardLocationList { get; set; } = new();
}

public class MusicEntry : FileEntry
{
    [JsonPropertyName("id")] public long MusicId { get; set; }
    [JsonPropertyName("artist")] public string? Artist { get; set; }
    [JsonPropertyName("duration")] public long DurationMs { get; set; }
    [JsonPropertyName("dateAdded")] public string? DateAdded { get; set; }
    [JsonPropertyName("addTimestamp")] public long? AddTimestamp { get; set; }
}

public class MessageItem
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("from")] public string From { get; set; } = "";
    [JsonPropertyName("type")] public int Type { get; set; }          // 0=文本 1=文件
    [JsonPropertyName("text")] public string? Text { get; set; }
    [JsonPropertyName("fileName")] public string? FileName { get; set; }
    [JsonPropertyName("fileSize")] public long FileSize { get; set; }
    [JsonPropertyName("duration")] public long Duration { get; set; }
    [JsonPropertyName("isFolder")] public bool IsFolder { get; set; }
    [JsonPropertyName("timestamp")] public long Timestamp { get; set; }
    [JsonPropertyName("formattedDate")] public string? FormattedDate { get; set; }
    [JsonPropertyName("uploadFinished")] public bool? UploadFinished { get; set; }
    [JsonPropertyName("remotePath")] public string? RemotePath { get; set; }
    [JsonPropertyName("path")] public string? RemoteFilePath { get; set; }   // 服务器端文件实际位置

    // XAML 绑定辅助
    [System.Text.Json.Serialization.JsonIgnore]
    public string SizeText => FSendDesktop.Infrastructure.Format.FormatSize(FileSize);
    [System.Text.Json.Serialization.JsonIgnore]
    public string UploadStateText => UploadFinished == false ? "传输中" : "已完成";
}

public class MessageListResult : ApiResult
{
    [JsonPropertyName("messageList")] public List<MessageItem> MessageList { get; set; } = new();
}

public class AddFileMessageResult : ApiResult
{
    [JsonPropertyName("msgId")] public long MsgId { get; set; }
    [JsonPropertyName("uploadFolder")] public string UploadFolder { get; set; } = "";
    [JsonPropertyName("fileName")] public string FileName { get; set; } = "";
}

public class DownloadTaskResult : ApiResult
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
}

public class RenameResult : ApiResult
{
    [JsonPropertyName("newName")] public string? NewName { get; set; }
    [JsonPropertyName("newFilePath")] public string? NewFilePath { get; set; }
}

public class CopyMoveResult : ApiResult
{
    [JsonPropertyName("destFileName")] public string? DestFileName { get; set; }
    [JsonPropertyName("destFilePath")] public string? DestFilePath { get; set; }
}

// ---- fsend.cn 云端 ----

public class CloudConnectionAddress
{
    [JsonPropertyName("connectUrl")] public string ConnectUrl { get; set; } = "";
    [JsonPropertyName("pingUrl")] public string? PingUrl { get; set; }
}

public class CloudDevice
{
    [JsonPropertyName("deviceId")] public string DeviceId { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("deviceType")] public string DeviceType { get; set; } = "";
    [JsonPropertyName("appVersion")] public string? AppVersion { get; set; }
    [JsonPropertyName("connectionAddress")] public List<CloudConnectionAddress> ConnectionAddress { get; set; } = new();
}

public class CloudDeviceListResult
{
    [JsonPropertyName("code")] public int Code { get; set; }
    [JsonPropertyName("deviceList")] public List<CloudDevice> DeviceList { get; set; } = new();
}

/// <summary>设备候选（云端/局域网扫描/手动输入）。</summary>
public class DeviceCandidate
{
    public string Name { get; set; } = "";
    /// <summary>形如 http://ip:port 的直连地址（已通过 UrlGuard 校验）。</summary>
    public string ConnectUrl { get; set; } = "";
    public string Source { get; set; } = "cloud";   // cloud | lan | manual | history
    public string? DeviceId { get; set; }
    public string? AppVersion { get; set; }

    public string DisplaySource => Source switch
    {
        "cloud" => "云端发现",
        "lan" => "局域网扫描",
        "manual" => "手动输入",
        "history" => "历史连接",
        _ => Source
    };
}

/// <summary>收藏设备记录（优先按 DeviceId 识别，退化按设备名/历史 URL 识别，支持跨 IP 自动更新）。</summary>
public class FavoriteDevice
{
    public string? DeviceId { get; set; }
    public string Name { get; set; } = "";
    public string ConnectUrl { get; set; } = "";
}

/// <summary>相册条目（/album/list）。lastModified 为秒。</summary>
public class AlbumEntry : ObservableObject
{
    [JsonPropertyName("albumId")] public string AlbumId { get; set; } = "";
    [JsonPropertyName("displayName")] public string DisplayName { get; set; } = "";
    [JsonPropertyName("count")] public int Count { get; set; }
    [JsonPropertyName("isFolder")] public bool IsFolder { get; set; }
    [JsonPropertyName("isSmartAlbum")] public bool IsSmartAlbum { get; set; }
    [JsonPropertyName("lastModified")] public long LastModifiedSec { get; set; }
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("parentId")] public string? ParentId { get; set; }
    [JsonPropertyName("children")] public List<AlbumEntry> Children { get; set; } = new();
    [JsonPropertyName("coverPath")] public string? CoverPath { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string KindText => IsSmartAlbum ? " · 智能" : (IsFolder ? " · 文件夹" : "");
}

public class AlbumListResult : ApiResult
{
    [JsonPropertyName("albumId")] public string AlbumId { get; set; } = "";
    [JsonPropertyName("children")] public List<AlbumEntry> Children { get; set; } = new();
}

/// <summary>高级搜索条件（对应官方 /search 全参数）。</summary>
public class SearchQuery
{
    public string Keyword { get; set; } = "";
    public List<string> FileTypes { get; set; } = new();          // photo/video/music/document/rar/apk/app
    public string? FileExtension { get; set; }
    public string? DateModified { get; set; }                     // today/yesterday/last_7_days/last_30_days/custom
    public string? DateCondition { get; set; }
    public string? DateStart { get; set; }
    public string? DateEnd { get; set; }
    public string? FileSize { get; set; }
    public string? FileSizeCondition { get; set; }                // greater_than/less_than/between
    public string? FileSizeUnit { get; set; }                     // gb/mb/kb
    public string? FileSizeStart { get; set; }
    public string? FileSizeEnd { get; set; }
    public bool InGallery { get; set; }
    public string? DirectoryPath { get; set; }

    public string ToQueryString()
    {
        var p = new Dictionary<string, string>();
        if (!string.IsNullOrWhiteSpace(Keyword)) p["keyword"] = Keyword;
        if (FileTypes.Count > 0) p["fileType"] = string.Join(",", FileTypes);
        if (!string.IsNullOrEmpty(FileExtension)) p["fileExtension"] = FileExtension;
        if (!string.IsNullOrEmpty(DateModified)) p["dateModified"] = DateModified;
        if (!string.IsNullOrEmpty(DateCondition)) p["dateCondition"] = DateCondition;
        if (!string.IsNullOrEmpty(DateStart)) p["dateStart"] = DateStart;
        if (!string.IsNullOrEmpty(DateEnd)) p["dateEnd"] = DateEnd;
        if (!string.IsNullOrEmpty(FileSize)) p["fileSize"] = FileSize;
        if (!string.IsNullOrEmpty(FileSizeCondition)) p["fileSizeCondition"] = FileSizeCondition;
        if (!string.IsNullOrEmpty(FileSizeUnit)) p["fileSizeUnit"] = FileSizeUnit;
        if (!string.IsNullOrEmpty(FileSizeStart)) p["fileSizeStart"] = FileSizeStart;
        if (!string.IsNullOrEmpty(FileSizeEnd)) p["fileSizeEnd"] = FileSizeEnd;
        if (InGallery) p["inGallery"] = "true";
        if (!string.IsNullOrEmpty(DirectoryPath)) p["directoryPath"] = DirectoryPath;
        return string.Join("&", p.Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value)}"));
    }
}
