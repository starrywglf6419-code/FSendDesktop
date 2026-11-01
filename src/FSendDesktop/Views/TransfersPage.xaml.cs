using System.Diagnostics;
using FSendDesktop.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FSendDesktop.Views;

/// <summary>传输页：任务列表 + 点击打开已完成文件（被删则灰化）+ 打开下载文件夹。</summary>
public sealed partial class TransfersPage : Page
{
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

    /// <summary>点击任务：已完成的直接打开文件（默认程序）。</summary>
    private void TaskList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not TransferTask t) return;
        if (t.State != TransferState.Done || string.IsNullOrEmpty(t.TargetPath)) return;
        if (!File.Exists(t.TargetPath)) { Refresh(); return; }
        try
        {
            Process.Start(new ProcessStartInfo { FileName = t.TargetPath, UseShellExecute = true });
        }
        catch { /* 打开失败静默 */ }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var folder = AppSettings.DownloadFolder;
        Directory.CreateDirectory(folder);
        Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{folder}\"", UseShellExecute = true });
    }
}
