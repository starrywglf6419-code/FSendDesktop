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
}
