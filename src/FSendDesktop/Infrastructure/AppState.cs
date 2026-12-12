using Microsoft.Windows.AppLifecycle;
using Windows.ApplicationModel.Activation;
using Windows.ApplicationModel.DataTransfer;

namespace FSendDesktop.Infrastructure;

/// <summary>
/// 全局应用状态：当前连接的设备、待处理的分享/打开方式负载。
/// </summary>
public static class AppState
{
    public static string? PendingShareText { get; private set; }
    public static IReadOnlyList<string> PendingFiles { get; private set; } = Array.Empty<string>();
    public static bool HasSharePayload => PendingShareText is not null || PendingFiles.Count > 0;

    /// <summary>命令行启动参数（--connect url 深链）。</summary>
    public static string? StartupConnectUrl { get; private set; }

    public static void CaptureStartupArgs(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] is "--connect" or "/connect")
                StartupConnectUrl = args[i + 1];
        }
    }

    public static void CaptureActivation(AppActivationArguments? args)
    {
        if (args is null) return;
        try
        {
            switch (args.Kind)
            {
                case ExtendedActivationKind.ShareTarget when args.Data is ShareTargetActivatedEventArgs share:
                    if (share.ShareOperation?.Data is { } data)
                    {
                        PendingFiles = data.Contains(StandardDataFormats.StorageItems)
                            ? data.GetStorageItemsAsync().AsTask().GetAwaiter().GetResult()
                                .Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)).ToList()
                            : Array.Empty<string>();
                        if (data.Contains(StandardDataFormats.Text))
                            PendingShareText = data.GetTextAsync().AsTask().GetAwaiter().GetResult();
                    }
                    break;

                case ExtendedActivationKind.File when args.Data is FileActivatedEventArgs file:
                    PendingFiles = file.Files
                        .Select(f => f.Path)
                        .Where(p => !string.IsNullOrEmpty(p))
                        .ToList();
                    break;
            }
        }
        catch
        {
            // 激活负载解析失败不阻塞启动
        }
    }

    public static void ConsumePayload()
    {
        PendingShareText = null;
        PendingFiles = Array.Empty<string>();
        StartupConnectUrl = null;
    }

    // ---------- 轻量页面状态记忆（仅存路径、筛选条件、滚动偏移等纯数据，绝不缓存 UI 控件或 BitmapImage） ----------

    public static FilesPageState FilesState { get; } = new();
    public static SearchPageState SearchState { get; } = new();
    public static GalleryPageState GalleryState { get; } = new();
    public static AlbumsPageState AlbumsState { get; } = new();
    public static MessagesPageState MessagesState { get; } = new();
    public static TransfersPageState TransfersState { get; } = new();

    private static string? _currentDeviceKey;

    /// <summary>切换设备时清空过期的设备路径与位置状态。</summary>
    public static void OnDeviceChanged(string? deviceKey)
    {
        if (string.Equals(_currentDeviceKey, deviceKey, StringComparison.OrdinalIgnoreCase))
            return;
        _currentDeviceKey = deviceKey;
        FilesState.Reset();
        SearchState.Reset();
        GalleryState.Reset();
        AlbumsState.Reset();
        MessagesState.Reset();
    }
}

public sealed class FilesPageState
{
    public string CurrentPath { get; set; } = "";
    public string RootTitle { get; set; } = "内部存储";
    public string? Category { get; set; }
    public string? SelectedLocationPath { get; set; }
    public bool GridView { get; set; } = true;
    public string SortBy { get; set; } = "name";
    public bool SortAsc { get; set; } = true;
    public double ScrollOffset { get; set; }
    public bool? IsSidePaneOpen { get; set; }

    public void Reset()
    {
        CurrentPath = "";
        RootTitle = "内部存储";
        Category = null;
        SelectedLocationPath = null;
        ScrollOffset = 0;
    }
}

public sealed class SearchPageState
{
    public string Query { get; set; } = "";
    public bool GridView { get; set; } = true;
    public string SortBy { get; set; } = "name";
    public bool SortAsc { get; set; } = true;
    public double ScrollOffset { get; set; }

    public void Reset()
    {
        Query = "";
        ScrollOffset = 0;
    }
}

public sealed class GalleryPageState
{
    public string Filter { get; set; } = "all";
    public string Granularity { get; set; } = "month";
    public bool CameraOnly { get; set; }
    public double ScrollOffset { get; set; }

    public void Reset()
    {
        Filter = "all";
        Granularity = "month";
        CameraOnly = false;
        ScrollOffset = 0;
    }
}

public sealed class AlbumsPageState
{
    public string? SelectedAlbumId { get; set; }
    public string? SelectedAlbumName { get; set; }
    public double ScrollOffset { get; set; }
    public string Granularity { get; set; } = "none";   // "none" | "year" | "month" | "day"
    public string SortBy { get; set; } = "time";        // "time" | "size"
    public bool SortAsc { get; set; } = false;

    public void Reset()
    {
        SelectedAlbumId = null;
        SelectedAlbumName = null;
        ScrollOffset = 0;
    }
}

public sealed class MessagesPageState
{
    public double ScrollOffset { get; set; }
    public string DraftText { get; set; } = "";

    public void Reset()
    {
        ScrollOffset = 0;
        DraftText = "";
    }
}

public sealed class TransfersPageState
{
    public string ActiveTab { get; set; } = "upload"; // "upload" | "download"
    public double ScrollOffset { get; set; }
}
