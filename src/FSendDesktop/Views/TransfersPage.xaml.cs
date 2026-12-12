using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Diagnostics;
using FSendDesktop.Infrastructure;
using FSendDesktop.Models;
using FSendDesktop.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Windows.Storage;

namespace FSendDesktop.Views;

/// <summary>合并后的传输页：分「上传」与「下载」两栏。
/// 上传栏展示发送到手机的上传任务；下载栏融合下载任务进度与手机已接收文件列表。</summary>
public sealed partial class TransfersPage : Page
{
    /// <summary>可直接执行的扩展名——这类文件只定位不运行，防止手机端恶意文件名触发代码执行。</summary>
    private static readonly ImmutableHashSet<string> DangerousExtensions = ImmutableHashSet.Create(
        StringComparer.OrdinalIgnoreCase,
        ".exe", ".bat", ".cmd", ".com", ".scr", ".pif", ".msi", ".msp", ".ps1", ".vbs",
        ".vbe", ".js", ".jse", ".wsf", ".wsh", ".jar", ".hta", ".lnk", ".apk", ".msix", ".appx");

    private readonly ObservableCollection<TransferTask> _uploadTasks = new();
    private readonly ObservableCollection<TransferTask> _downloadTasks = new();
    private readonly ObservableCollection<MessageItem> _receivedItems = new();

    private MainWindow? Owner => WindowHelper.FindOwnerWindow(this);
    private DeviceSession? Session => Owner?.Session;
    private DeviceSession? _hookedSession;
    private int _syncPending;

    public TransfersPage()
    {
        InitializeComponent();
        UploadTaskList.ItemsSource = _uploadTasks;
        DownloadTaskList.ItemsSource = _downloadTasks;
        ReceivedList.ItemsSource = _receivedItems;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is string tab && (tab == "upload" || tab == "download"))
        {
            AppState.TransfersState.ActiveTab = tab;
        }
        ApplyTab(AppState.TransfersState.ActiveTab);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        TransferManager.Changed += OnTasksChanged;
        SyncTaskBuckets();

        if (Session is { } s)
        {
            _hookedSession = s;
            s.MessageReceived += OnMessageChanged;
            s.MessageUpdated += OnMessageChanged;
            s.MessageDeleted += OnMessageChanged;
            s.MessagesCleared += OnMessageChanged;
            await ReloadReceivedAsync();
        }
        else
        {
            _receivedItems.Clear();
            ReceivedEmptyText.Text = "连接设备后可查看手机已接收文件";
            ReceivedEmptyText.Visibility = Visibility.Visible;
            UpdateReceivedCommands();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        TransferManager.Changed -= OnTasksChanged;
        if (_hookedSession is { } s)
        {
            s.MessageReceived -= OnMessageChanged;
            s.MessageUpdated -= OnMessageChanged;
            s.MessageDeleted -= OnMessageChanged;
            s.MessagesCleared -= OnMessageChanged;
            _hookedSession = null;
        }
    }

    private void OnTasksChanged()
    {
        if (Interlocked.CompareExchange(ref _syncPending, 1, 0) != 0) return;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            Interlocked.Exchange(ref _syncPending, 0);
            SyncTaskBuckets();
        }))
        {
            Interlocked.Exchange(ref _syncPending, 0);
        }
    }
    private void OnMessageChanged(MessageItem msg) => DispatcherQueue.TryEnqueue(ReloadReceivedSafe);
    private void OnMessageChanged(long id) => DispatcherQueue.TryEnqueue(ReloadReceivedSafe);
    private void OnMessageChanged() => DispatcherQueue.TryEnqueue(ReloadReceivedSafe);
    private async void ReloadReceivedSafe() => await ReloadReceivedAsync();

    private void SyncTaskBuckets()
    {
        var all = TransferManager.Tasks.ToList();
        var uploads = all.Where(t => string.Equals(t.Kind, "上传", StringComparison.Ordinal)).ToList();
        var downloads = all.Where(t => !string.Equals(t.Kind, "上传", StringComparison.Ordinal)).ToList();

        SyncCollection(_uploadTasks, uploads);
        SyncCollection(_downloadTasks, downloads);

        UploadEmptyText.Visibility = _uploadTasks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DownloadTasksSection.Visibility = _downloadTasks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void SyncCollection(ObservableCollection<TransferTask> target, List<TransferTask> source)
    {
        if (target.Count == source.Count && target.SequenceEqual(source)) return;

        var sourceSet = new HashSet<TransferTask>(source);
        for (int i = target.Count - 1; i >= 0; i--)
        {
            if (!sourceSet.Contains(target[i]))
                target.RemoveAt(i);
        }

        for (int i = 0; i < source.Count; i++)
        {
            var desired = source[i];
            if (i < target.Count && ReferenceEquals(target[i], desired))
                continue;

            int existingIndex = -1;
            for (int j = i + 1; j < target.Count; j++)
            {
                if (ReferenceEquals(target[j], desired))
                {
                    existingIndex = j;
                    break;
                }
            }

            if (existingIndex >= 0)
                target.Move(existingIndex, i);
            else
                target.Insert(i, desired);
        }
    }

    private void ApplyTab(string tab)
    {
        bool isDownload = string.Equals(tab, "download", StringComparison.OrdinalIgnoreCase);
        AppState.TransfersState.ActiveTab = isDownload ? "download" : "upload";

        UploadTabBtn.IsChecked = !isDownload;
        DownloadTabBtn.IsChecked = isDownload;
        UploadPanel.Visibility = isDownload ? Visibility.Collapsed : Visibility.Visible;
        DownloadPanel.Visibility = isDownload ? Visibility.Visible : Visibility.Collapsed;
        DownloadToolbar.Visibility = isDownload ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UploadTab_Click(object sender, RoutedEventArgs e) => ApplyTab("upload");
    private void DownloadTab_Click(object sender, RoutedEventArgs e) => ApplyTab("download");

    private void ClearCompleted_Click(object sender, RoutedEventArgs e)
    {
        var isDownload = string.Equals(AppState.TransfersState.ActiveTab, "download", StringComparison.Ordinal);
        var toRemove = TransferManager.Tasks
            .Where(t => t.State != TransferState.Running &&
                        (isDownload ? !string.Equals(t.Kind, "上传", StringComparison.Ordinal)
                                    : string.Equals(t.Kind, "上传", StringComparison.Ordinal)))
            .ToList();
        foreach (var t in toRemove) TransferManager.Tasks.Remove(t);
        SyncTaskBuckets();
    }

    // ---------- 任务点击打开 / 定位 ----------

    private async void TaskList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not TransferTask t) return;
        if (t.State != TransferState.Done || string.IsNullOrEmpty(t.TargetPath)) return;
        if (!File.Exists(t.TargetPath)) { t.NotifyFileMissing(); return; }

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

    private async void LocateTaskFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: TransferTask t } && !string.IsNullOrEmpty(t.TargetPath))
        {
            if (File.Exists(t.TargetPath))
                await LocateInExplorerAsync(t.TargetPath);
            else
                t.NotifyFileMissing();
        }
    }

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
            Directory.CreateDirectory(AppSettings.DownloadFolder);
            var folder = await StorageFolder.GetFolderFromPathAsync(AppSettings.DownloadFolder);
            _ = await Windows.System.Launcher.LaunchFolderAsync(folder);
        }
        catch (Exception ex)
        {
            Log.Write("Transfers", "打开下载文件夹失败: " + ex.Message);
        }
    }

    // ---------- 手机已接收文件列表 ----------

    private async Task ReloadReceivedAsync()
    {
        if (Session is not { } s) return;
        try
        {
            var list = await s.Client.GetMessageListAsync();
            _receivedItems.Clear();
            foreach (var m in (list?.MessageList ?? new()).Where(m => m.Type == 1))
                _receivedItems.Add(m);

            ReceivedEmptyText.Text = "暂无已接收文件";
            ReceivedEmptyText.Visibility = _receivedItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateReceivedCommands();
        }
        catch { }
    }

    private void UpdateReceivedCommands()
    {
        var count = ReceivedList.SelectedItems.Count;
        DownloadSelectedBtn.IsEnabled = count > 0;
        DeleteSelectedBtn.IsEnabled = count > 0;
    }

    private void ReceivedList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateReceivedCommands();

    private async void RefreshReceived_Click(object sender, RoutedEventArgs e) => await ReloadReceivedAsync();

    private async void DownloadSelected_Click(object sender, RoutedEventArgs e)
    {
        if (Session is not { } s) return;
        var sel = ReceivedList.SelectedItems.OfType<MessageItem>()
            .Where(m => !string.IsNullOrEmpty(m.RemoteFilePath)).ToList();
        if (sel.Count == 0)
        {
            await new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "无法下载",
                Content = "所选消息没有可用的手机端路径（可能是文本消息或传输中的文件）。",
                CloseButtonText = "好"
            }.ShowAsync();
            return;
        }
        var folder = AppSettings.DownloadFolder;
        Directory.CreateDirectory(folder);
        int ok = 0;
        foreach (var m in sel)
        {
            var name = m.FileName ?? "received_file";
            var task = TransferManager.Register("下载", name, m.FileSize);
            var sw = Stopwatch.StartNew();
            long lastDone = 0;
            try
            {
                var target = TransferHelper.UniquePath(folder, name);
                await using var stream = await s.Client.DownloadFileStreamAsync(m.RemoteFilePath!);
                lastDone = await TransferHelper.SaveStreamWithTempAsync(stream, target, (done, elapsed) =>
                {
                    lastDone = done;
                    TransferManager.Update(task, done, elapsed, TransferState.Running);
                });
                task.TargetPath = target;
                TransferManager.Update(task, m.FileSize > 0 ? m.FileSize : lastDone, sw.Elapsed.TotalSeconds, TransferState.Done);
                ok++;
            }
            catch (Exception ex)
            {
                TransferManager.Update(task, lastDone, sw.Elapsed.TotalSeconds, TransferState.Failed, ex.Message);
            }
        }
        await new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "下载完成",
            Content = $"成功 {ok}/{sel.Count} 个，保存到 {folder}",
            CloseButtonText = "好"
        }.ShowAsync();
    }

    private async void DeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        if (Session is not { } s) return;
        var ids = ReceivedList.SelectedItems.OfType<MessageItem>().Select(m => m.Id).ToList();
        if (ids.Count == 0) return;
        try
        {
            await s.Client.DeleteMessagesAsync(ids);
            await ReloadReceivedAsync();
        }
        catch (Exception ex)
        {
            await new ContentDialog { XamlRoot = XamlRoot, Title = "删除失败", Content = ex.Message, CloseButtonText = "好" }.ShowAsync();
        }
    }

    private void OpenPhoneFolderTip_Click(object sender, RoutedEventArgs e)
    {
        _ = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "接收目录",
            Content = "手机端接收目录通常是内部存储下的「文件闪传」文件夹。\n可在「文件」页 → 位置 → 文件闪传 打开。",
            CloseButtonText = "知道了"
        }.ShowAsync();
    }
}
