using System.Collections.Immutable;
using FSendDesktop.Infrastructure;
using FSendDesktop.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage;
using Windows.System;

namespace FSendDesktop.Views;

/// <summary>传输页：任务列表 + 点击打开已完成文件（被删则灰化）+ 打开下载文件夹。
/// 打开文件/文件夹统一走 Windows.System.Launcher（WinRT 平台 API，无 shell 拼接）。</summary>
public sealed partial class TransfersPage : Page
{
    /// <summary>可直接执行的扩展名——这类文件只定位不运行，防止手机端恶意文件名触发代码执行。</summary>
    private static readonly ImmutableHashSet<string> DangerousExtensions = ImmutableHashSet.Create(
        StringComparer.OrdinalIgnoreCase,
        ".exe", ".bat", ".cmd", ".com", ".scr", ".pif", ".msi", ".msp", ".ps1", ".vbs",
        ".vbe", ".js", ".jse", ".wsf", ".wsh", ".jar", ".hta", ".lnk", ".apk", ".msix", ".appx");

    public TransfersPage()
    {
        InitializeComponent();
        TaskList.ItemsSource = TransferManager.Tasks;
        Loaded += (_, _) => TransferManager.Changed += Refresh;
        Unloaded += (_, _) => TransferManager.Changed -= Refresh;
    }

    private void Refresh()
    {
        // 进度字段 OneWay 绑定 + 重建 ItemsSource 触发整行刷新
        TaskList.ItemsSource = null;
        TaskList.ItemsSource = TransferManager.Tasks;
    }

    /// <summary>点击任务：已完成的用系统默认程序打开（危险类型只定位到所在文件夹）。</summary>
    private async void TaskList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not TransferTask t) return;
        if (t.State != TransferState.Done || string.IsNullOrEmpty(t.TargetPath)) return;
        if (!File.Exists(t.TargetPath)) { Refresh(); return; }

        var ext = Path.GetExtension(t.TargetPath);
        if (DangerousExtensions.Contains(ext))
        {
            await LocateInExplorerAsync(t.TargetPath);
            return;
        }
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(t.TargetPath);
            _ = await Windows.System.Launcher.LaunchFileAsync(file);
        }
        catch { /* 打开失败静默 */ }
    }

    /// <summary>在资源管理器中定位文件（FolderLauncherOptions.ItemsToSelect）。</summary>
    private static async Task LocateInExplorerAsync(string path)
    {
        try
        {
            var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(path)!);
            var file = await StorageFile.GetFileFromPathAsync(path);
            var options = new Windows.System.FolderLauncherOptions();
            options.ItemsToSelect.Add(file);
            _ = await Windows.System.Launcher.LaunchFolderAsync(folder, options);
        }
        catch { /* 定位失败静默 */ }
    }

    private async void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var folder = await StorageFolder.GetFolderFromPathAsync(AppSettings.DownloadFolder);
            _ = await Windows.System.Launcher.LaunchFolderAsync(folder);
        }
        catch (Exception ex)
        {
            Log.Write("Transfers", "打开下载文件夹失败: " + ex.Message);
        }
    }
}
