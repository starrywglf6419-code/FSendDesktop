using System.Collections.ObjectModel;
using FSendDesktop.Infrastructure;
using FSendDesktop.Models;
using FSendDesktop.Services;
using FSendDesktop.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FSendDesktop.Views;

public sealed partial class ReceivedPage : Page
{
    public ObservableCollection<MessageItem> Items { get; } = new();

    private MainWindow? Owner => WindowHelper.FindOwnerWindow(this);
    private DeviceSession? Session => Owner?.Session;

    public ReceivedPage()
    {
        InitializeComponent();
        MsgView.ItemsSource = Items;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (Session is not { } s) return;
        s.MessageReceived += OnChanged;
        s.MessageUpdated += OnChanged;
        s.MessageDeleted += OnChanged;
        s.MessagesCleared += OnChanged;
        await ReloadAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (Session is not { } s) return;
        s.MessageReceived -= OnChanged;
        s.MessageUpdated -= OnChanged;
        s.MessageDeleted -= OnChanged;
        s.MessagesCleared -= OnChanged;
    }

    private void OnChanged(MessageItem m) => DispatcherQueue.TryEnqueue(Reload);
    private void OnChanged(long id) => DispatcherQueue.TryEnqueue(Reload);
    private void OnChanged() => DispatcherQueue.TryEnqueue(Reload);

    private async void Reload()
    {
        if (Session is not { } s) return;
        try
        {
            var list = await s.Client.GetMessageListAsync();
            Fill(list?.MessageList ?? new());
        }
        catch { }
    }

    private async Task ReloadAsync()
    {
        if (Session is not { } s) return;
        try
        {
            var list = await s.Client.GetMessageListAsync();
            Fill(list?.MessageList ?? new());
        }
        catch { }
    }

    private void Fill(List<MessageItem> all)
    {
        Items.Clear();
        foreach (var m in all.Where(m => m.Type == 1)) Items.Add(m);
        UpdateCommands();
    }

    private void UpdateCommands()
    {
        DeleteButton.IsEnabled = MsgView.SelectedItems.Count > 0;
        DownloadButton.IsEnabled = MsgView.SelectedItems.Count > 0;
    }

    private void MsgView_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateCommands();

    private async void DownloadSelected_Click(object sender, RoutedEventArgs e)
    {
        if (Session is not { } s) return;
        var sel = MsgView.SelectedItems.OfType<MessageItem>()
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
        System.IO.Directory.CreateDirectory(folder);
        int ok = 0;
        foreach (var m in sel)
        {
            try
            {
                var target = FilesPage.UniquePath(folder, m.FileName ?? "received_file");
                using var stream = await s.Client.DownloadFileStreamAsync(m.RemoteFilePath!);
                await using var fs = System.IO.File.Create(target);
                await stream.CopyToAsync(fs);
                ok++;
            }
            catch { /* 单个失败继续 */ }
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
        var ids = MsgView.SelectedItems.OfType<MessageItem>().Select(m => m.Id).ToList();
        if (ids.Count == 0) return;
        try
        {
            await s.Client.DeleteMessagesAsync(ids);
            await ReloadAsync();
        }
        catch (Exception ex)
        {
            await new ContentDialog { XamlRoot = XamlRoot, Title = "删除失败", Content = ex.Message, CloseButtonText = "好" }.ShowAsync();
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        // 手机端接收目录（官方默认），提示用户
        _ = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "接收目录",
            Content = "手机端接收目录通常是内部存储下的「文件闪传」文件夹。\n可在「文件」页 → 位置 → 文件闪传 打开。",
            CloseButtonText = "知道了"
        }.ShowAsync();
    }
}
