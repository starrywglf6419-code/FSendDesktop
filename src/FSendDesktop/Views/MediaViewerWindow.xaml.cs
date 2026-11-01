using FSendDesktop.Infrastructure;
using FSendDesktop.Models;
using FSendDesktop.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Media.Core;
using Windows.System;

namespace FSendDesktop.Views;

/// <summary>媒体查看器（独立窗口）：图片缩放/切换、视频音乐流式播放、底部预览横条。</summary>
public sealed partial class MediaViewerWindow : Window
{
    private readonly DeviceSession _session;
    private readonly List<FileEntry> _items;
    private int _index;
    private readonly SemaphoreSlim _stripGate = new(3);

    public MediaViewerWindow(DeviceSession session, List<FileEntry> items, FileEntry current)
    {
        InitializeComponent();
        _session = session;
        _items = items;
        _index = Math.Max(0, items.FindIndex(i => i.AbsolutePath == current.AbsolutePath));
        Title = "媒体查看 · 文件闪传";
        var size = new Windows.Graphics.SizeInt32(1100, 800);
        AppWindow.Resize(size);
        AppWindow.SetIcon("Assets/AppIcon.ico");

        // 无 win32 额头：顶栏兼任标题栏拖拽区，右侧留系统按钮
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TopBar);
        AppWindow.TitleBar.ButtonForegroundColor = Microsoft.UI.ColorHelper.FromArgb(255, 243, 241, 234);
        AppWindow.TitleBar.ButtonBackgroundColor = Microsoft.UI.ColorHelper.FromArgb(255, 28, 27, 25);
        AppWindow.TitleBar.ButtonHoverBackgroundColor = Microsoft.UI.ColorHelper.FromArgb(255, 60, 58, 54);
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Microsoft.UI.ColorHelper.FromArgb(255, 28, 27, 25);

        // 照片默认适应窗口：把 Image 尺寸钉到视口（ScrollViewer 会给内容无限空间）
        ImageHost.SizeChanged += (_, _) => FitImageToHost();

        Strip.ItemsSource = _items;
        StripToggle.Toggled += StripToggle_Toggled;
        StripToggle.IsOn = true;   // 预览条默认展开（XAML 里设会触发解析期崩溃）
        Activated += (_, _) => ApplyCurrent();
        ShowCurrent();
    }

    /// <summary>把图片显示区钉到 ScrollViewer 视口大小（zoom 从这里起算），实现默认适应窗口。</summary>
    private void FitImageToHost()
    {
        var w = ImageHost.ViewportWidth;
        var h = ImageHost.ViewportHeight;
        if (w <= 0 || h <= 0) return;
        if (Math.Abs(ImageCtrl.Width - w) > 1 || Math.Abs(ImageCtrl.Height - h) > 1)
        {
            ImageCtrl.Width = w;
            ImageCtrl.Height = h;
        }
    }

    private static bool IsVideo(FileEntry e) =>
        Path.GetExtension(e.Name).ToLowerInvariant() is ".mp4" or ".mkv" or ".mov" or ".avi" or ".webm" or ".3gp" or ".m4v";
    private static bool IsAudio(FileEntry e) =>
        Path.GetExtension(e.Name).ToLowerInvariant() is ".mp3" or ".flac" or ".wav" or ".aac" or ".ogg" or ".m4a";

    private string StreamUrl(FileEntry e) =>
        $"{_session.Client.BaseUrl}/file?path={Uri.EscapeDataString(e.AbsolutePath)}&download=true";

    private void ShowCurrent()
    {
        if (_items.Count == 0) return;
        _index = Math.Clamp(_index, 0, _items.Count - 1);
        var e = _items[_index];
        TitleText.Text = e.Name;
        CountText.Text = $"{_index + 1}/{_items.Count}";

        Player.Visibility = Visibility.Collapsed;
        Player.MediaPlayer?.Pause();
        ImageHost.Visibility = Visibility.Collapsed;

        if (IsVideo(e) || IsAudio(e))
        {
            Player.Visibility = Visibility.Visible;
            Player.Source = Windows.Media.Core.MediaSource.CreateFromUri(new Uri(StreamUrl(e)));
        }
        else
        {
            ImageHost.Visibility = Visibility.Visible;
            LoadImageAsync(e);
        }

        HighlightStrip();
    }

    private async void LoadImageAsync(FileEntry e)
    {
        try
        {
            var stream = await ThumbLoader.Instance.GetAsync(_session.Client.BaseUrl, e.AbsolutePath, e.UpdateTimestamp, CancellationToken.None);
            if (stream is null) return;
            var bmp = new BitmapImage();
            await bmp.SetSourceAsync(stream);
            if (_items[_index].AbsolutePath == e.AbsolutePath)
            {
                ImageCtrl.Source = bmp;
                FitImageToHost();
            }
        }
        catch { }
    }

    private void ApplyCurrent() { }

    private async void Next_Click(object sender, RoutedEventArgs e) => await StepAsync(1);
    private async void Prev_Click(object sender, RoutedEventArgs e) => await StepAsync(-1);

    private async Task StepAsync(int delta)
    {
        if (_items.Count == 0) return;
        _index = (_index + delta + _items.Count) % _items.Count;
        ShowCurrent();
        await Task.CompletedTask;
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => ImageHost.ChangeView(null, null, Math.Min(8, ImageHost.ZoomFactor * 1.25f), false);
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => ImageHost.ChangeView(null, null, Math.Max(1, ImageHost.ZoomFactor / 1.25f), false);
    private void ZoomReset_Click(object sender, RoutedEventArgs e) => ImageHost.ChangeView(0, 0, 1, false);

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        if (_items.Count == 0) return;
        await TransferHelper.DownloadOneAsync(_session, _items[_index], Content.XamlRoot!);
    }

    private void StripToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (Strip is null) return;   // 解析期可能提前触发
        Strip.Visibility = StripToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
    }

    private void StripItem_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string path) return;
        var idx = _items.FindIndex(i => i.AbsolutePath == path);
        if (idx >= 0) { _index = idx; ShowCurrent(); }
    }

    private async void StripThumb_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is not Image img) return;
        if (args.NewValue is not FileEntry entry) return;
        var url = $"{_session.Client.BaseUrl}/file?path={Uri.EscapeDataString(entry.AbsolutePath)}&download=true";
        img.Tag = entry.AbsolutePath;
        try
        {
            await _stripGate.WaitAsync();
            if (img.Tag as string != entry.AbsolutePath) return;
            var stream = await ThumbLoader.Instance.GetAsync(_session.Client.BaseUrl, entry.AbsolutePath, entry.UpdateTimestamp, CancellationToken.None);
            if (stream is null || img.Tag as string != entry.AbsolutePath) return;
            var bmp = new BitmapImage();
            await bmp.SetSourceAsync(stream);
            if (img.Tag as string == entry.AbsolutePath) img.Source = bmp;
        }
        catch { }
        finally { _stripGate.Release(); }
    }

    private void HighlightStrip()
    {
        // 滚动虚拟化面板到当前项
        try
        {
            var sv = FindDescendant<ScrollViewer>(Strip);
            sv?.ChangeView(Math.Max(0, _index * 78 - 300), null, null, true);
        }
        catch { }
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T hit) return hit;
            var deep = FindDescendant<T>(child);
            if (deep is not null) return deep;
        }
        return null;
    }

    public static async Task LaunchAsync(DeviceSession session, List<FileEntry> items, FileEntry current)
    {
        var w = new MediaViewerWindow(session, items, current);
        w.Activate();
        await Task.CompletedTask;
    }
}
