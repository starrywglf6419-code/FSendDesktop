using FSendDesktop.Infrastructure;
using FSendDesktop.Models;
using FSendDesktop.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Media.Core;
using Windows.Storage;

namespace FSendDesktop.Views;

/// <summary>媒体查看器（独立窗口）：图片适应窗口/滚轮缩放、视频音乐流式播放、底部虚拟化预览横条。</summary>
public sealed partial class MediaViewerWindow : Window
{
    private readonly DeviceSession _session;
    private readonly List<FileEntry> _items;
    private int _index;
    private readonly SemaphoreSlim _stripGate = new(3);
    private bool _sliderSyncing;

    public MediaViewerWindow(DeviceSession session, List<FileEntry> items, FileEntry current)
    {
        InitializeComponent();
        _session = session;
        _items = items;
        _index = Math.Max(0, items.FindIndex(i => i.AbsolutePath == current.AbsolutePath));
        Title = "媒体查看 · 文件闪传";
        AppWindow.SetIcon("Assets/AppIcon.ico");
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1480, 1020));   // 固定大尺寸，别再玩动态计算

        // 无 win32 额头：顶栏兼任标题栏拖拽区，右侧留系统按钮
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TopBar);
        AppWindow.TitleBar.ButtonForegroundColor = Microsoft.UI.ColorHelper.FromArgb(255, 243, 241, 234);
        AppWindow.TitleBar.ButtonBackgroundColor = Microsoft.UI.ColorHelper.FromArgb(255, 28, 27, 25);
        AppWindow.TitleBar.ButtonHoverBackgroundColor = Microsoft.UI.ColorHelper.FromArgb(255, 60, 58, 54);
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Microsoft.UI.ColorHelper.FromArgb(255, 28, 27, 25);

        // 照片默认适应窗口：把 Image 尺寸钉到外层容器（ScrollViewer 会给内容无限空间）
        MediaHost.SizeChanged += (_, _) => FitImageDeferred();
        // 滚轮缩放：ScrollViewer 会把滚轮标记为已处理，必须 AddHandler(handledEventsToo) 才收得到
        MediaHost.AddHandler(Microsoft.UI.Xaml.UIElement.PointerWheelChangedEvent,
            new Microsoft.UI.Xaml.Input.PointerEventHandler(ImageHost_PointerWheelChanged), true);
        // 键盘 ←/→ 切图
        foreach (var (key, delta) in new[] { (Windows.System.VirtualKey.Left, -1), (Windows.System.VirtualKey.Right, 1) })
        {
            var acc = new Microsoft.UI.Xaml.Input.KeyboardAccelerator { Key = key };
            acc.Invoked += (_, _) => _ = StepAsync(delta);
            MediaHost.KeyboardAccelerators.Add(acc);
        }

        Strip.ItemsSource = _items;
        Activated += (_, _) => FitImageDeferred();   // 激活时补一次
        ShowCurrent();
    }

    /// <summary>把图片显示区钉到外层容器大小（zoom 从这里起算），实现默认适应窗口。</summary>
    private int _fitRetries;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _fitTimer;

    private void FitImageToHost()
    {
        // 首选容器实际尺寸；若布局树未就绪（读出 0），用窗口物理尺寸按 DPI 换算兜底
        double w = MediaHost.ActualWidth, h = MediaHost.ActualHeight;
        if (w <= 0 || h <= 0)
        {
            var scale = Content.XamlRoot?.RasterizationScale ?? 1.0;
            if (scale <= 0) scale = 1.0;
            w = AppWindow.Size.Width / scale;
            h = AppWindow.Size.Height / scale
                - (TopBar.ActualHeight > 0 ? TopBar.ActualHeight : 42)
                - (StripHost.ActualHeight > 0 ? StripHost.ActualHeight : 130);
        }
        if (w <= 50 || h <= 50)
        {
            // 仍未就绪：50ms 定时重试（连发队列会在同一布局帧内耗尽，必须留间隔）
            if (_fitRetries++ < 40)
            {
                _fitTimer?.Stop();
                _fitTimer = DispatcherQueue.CreateTimer();
                _fitTimer.Interval = TimeSpan.FromMilliseconds(50);
                _fitTimer.IsRepeating = false;
                _fitTimer.Tick += (_, _) => FitImageToHost();
                _fitTimer.Start();
            }
            return;
        }
        _fitRetries = 0;
        if (Math.Abs(ImageCtrl.Width - w) > 1 || Math.Abs(ImageCtrl.Height - h) > 1)
        {
            ImageCtrl.Width = w;
            ImageCtrl.Height = h;
            Infrastructure.Log.Write("Viewer.Fit", $"钉尺寸 {w:0}x{h:0}");
        }
    }

    /// <summary>延迟到当前布局完成后执行（构造期 ActualWidth 尚未就绪）。普通优先级——低优先级会被后台缩略图加载饿死。</summary>
    private void FitImageDeferred()
        => DispatcherQueue.TryEnqueue(FitImageToHost);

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
            Player.Source = MediaSource.CreateFromUri(new Uri(StreamUrl(e)));
        }
        else
        {
            ImageHost.Visibility = Visibility.Visible;
            FitImageToHost();
            FitImageDeferred();   // 布局完成后再强制钉一次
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
                FitImageDeferred();   // 图片就位后再钉一次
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

    // ---------- 缩放（滚轮 / 滑条 / 按钮，以指针或中心为锚点） ----------

    private void ImageHost_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var delta = e.GetCurrentPoint(ImageHost).Properties.MouseWheelDelta;
        if (delta == 0) { e.Handled = true; return; }
        var pos = e.GetCurrentPoint(ImageCtrl).Position;
        ZoomAt(delta > 0 ? 1.2 : 1 / 1.2, pos.X, pos.Y);
        e.Handled = true;
    }

    /// <summary>围绕指定点缩放：先把锚点内容坐标平移回视野中心，再设置新 zoom。</summary>
    private void ZoomAt(double factor, double anchorX, double anchorY)
    {
        var old = ImageHost.ZoomFactor;
        var zoom = Math.Clamp(old * factor, ImageHost.MinZoomFactor, ImageHost.MaxZoomFactor);
        if (Math.Abs(zoom - old) < 0.001) return;
        // 锚点相对当前视野中心的偏移（内容坐标）
        var cx = ImageHost.ActualWidth / 2 - anchorX;   // <0 表示锚点在中心右侧
        var cy = ImageHost.ActualHeight / 2 - anchorY;
        var offsetX = (cx + ImageHost.HorizontalOffset) * zoom / old - cx;
        var offsetY = (cy + ImageHost.VerticalOffset) * zoom / old - cy;
        ImageHost.ChangeView(offsetX, offsetY, (float)zoom, true);
    }

    private void ZoomSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_sliderSyncing) return;
        ImageHost.ChangeView(null, null, (float)e.NewValue, false);
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e)
        => ImageHost.ChangeView(null, null, Math.Min(8, ImageHost.ZoomFactor * 1.25f), false);
    private void ZoomOut_Click(object sender, RoutedEventArgs e)
        => ImageHost.ChangeView(null, null, Math.Max(1, ImageHost.ZoomFactor / 1.25f), false);

    private void FitWindow_Click(object sender, RoutedEventArgs e)
    {
        FitImageToHost();
        ImageHost.ChangeView(0, 0, 1, false);
    }



    private void SyncZoomSlider()
    {
        if (ZoomSlider is null) return;
        _sliderSyncing = true;
        ZoomSlider.Value = ImageHost.ZoomFactor;
        _sliderSyncing = false;
    }

    // ---------- 删除 / 复制 / 下载 ----------

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_items.Count == 0) return;
        var entry = _items[_index];
        var confirm = new ContentDialog
        {
            XamlRoot = Content.XamlRoot!,
            Title = "确认删除",
            Content = $"将删除手机上的「{entry.Name}」，删除后无法恢复。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            await _session.Client.DeleteAsync(new List<string> { entry.AbsolutePath });
            _items.RemoveAt(_index);
            if (_items.Count == 0) { Close(); return; }
            ShowCurrent();
        }
        catch (Exception ex)
        {
            var err = new ContentDialog { XamlRoot = Content.XamlRoot!, Title = "删除失败", Content = ex.Message, CloseButtonText = "好" };
            await err.ShowAsync();
        }
    }

    private async void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (_items.Count == 0) return;
        try
        {
            var entry = _items[_index];
            var tmp = Path.Combine(Path.GetTempPath(), "fsend_copy_" + entry.Name);
            using (var net = await _session.Client.DownloadFileStreamAsync(entry.AbsolutePath))
            using (var fs = File.Create(tmp))
                await net.CopyToAsync(fs);

            var pkg = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            var file = await StorageFile.GetFileFromPathAsync(tmp);
            pkg.SetStorageItems(new List<IStorageItem> { file });
            Clipboard.SetContent(pkg);
        }
        catch (Exception ex)
        {
            Log.Write("Viewer.Copy", ex.Message);
        }
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        if (_items.Count == 0) return;
        await TransferHelper.DownloadOneAsync(_session, _items[_index], Content.XamlRoot!);
    }

    // ---------- 预览条 ----------

    private void StripToggle_Click(object sender, RoutedEventArgs e)
    {
        StripHost.Visibility = StripHost.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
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
        SyncZoomSlider();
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
        try
        {
            Log.Write("Viewer", $"创建查看器：{items.Count} 项，当前 {current.Name}");
            var w = new MediaViewerWindow(session, items, current);
            w.Activate();
            Log.Write("Viewer", "查看器已激活");
        }
        catch (Exception ex)
        {
            Log.Write("Viewer", $"创建失败: hr=0x{ex.HResult:x8} {ex.Message}");
            throw;
        }
        await Task.CompletedTask;
    }
}
