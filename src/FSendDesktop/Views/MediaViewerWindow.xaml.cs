using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using FSendDesktop.Infrastructure;
using FSendDesktop.Models;
using FSendDesktop.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Media.Core;
using Windows.Storage;
using Windows.System;
using WinRT.Interop;

namespace FSendDesktop.Views;

/// <summary>
/// 媒体查看器（独立窗口）：默认全图适应窗口、丝滑滚轮以鼠标锚点缩放、拖拽平移、双击放大/还原、底部预览条联动高亮。
/// </summary>
public sealed partial class MediaViewerWindow : Window
{
    /// <summary>媒体文件删除成功后触发，参数为被删文件的 AbsolutePath。</summary>
    public static event Action<string>? MediaDeleted;

    private readonly DeviceSession _session;
    private readonly ObservableCollection<FileEntry> _items;
    private int _index;
    private readonly SemaphoreSlim _stripGate = new(3);
    private bool _sliderSyncing;
    private bool _isDeleteDialogOpen;
    private bool _closed;
    private IntPtr _ownerHwnd;
    private long _launchGuardUntil;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    // 当前横幅承载的错误报告
    private AppErrorService.ErrorReport? _currentErrorReport;

    // 当前显示图片的真实物理像素尺寸
    private double _originalWidth;
    private double _originalHeight;

    // 鼠标拖拽平移状态
    private bool _isDragging;
    private Windows.Foundation.Point _dragStart;
    private double _startOffsetX;
    private double _startOffsetY;

    public MediaViewerWindow(DeviceSession session, List<FileEntry> items, FileEntry current)
    {
        InitializeComponent();
        _session = session;
        _items = new ObservableCollection<FileEntry>(items);
        _index = Math.Max(0, items.FindIndex(i => i.AbsolutePath == current.AbsolutePath));
        Title = "媒体查看 · 文件闪传";
        AppWindow.SetIcon("Assets/AppIcon.ico");
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1480, 1020));

        // 自定义标题栏（无系统传统白额头，系统控制按钮融入深色顶栏）
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TopBar);
        AppWindow.TitleBar.ButtonForegroundColor = Microsoft.UI.ColorHelper.FromArgb(255, 243, 241, 234);
        AppWindow.TitleBar.ButtonBackgroundColor = Microsoft.UI.ColorHelper.FromArgb(255, 23, 22, 21);
        AppWindow.TitleBar.ButtonHoverBackgroundColor = Microsoft.UI.ColorHelper.FromArgb(255, 55, 53, 50);
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Microsoft.UI.ColorHelper.FromArgb(255, 23, 22, 21);

        // 视口尺寸变化时重新计算适应窗口尺寸（保持当前比例）
        MediaHost.SizeChanged += (_, _) => FitImageToHost(resetZoom: false);

        // 滚轮缩放：在 MediaHost 上挂接原生 PointerWheelChanged
        MediaHost.AddHandler(UIElement.PointerWheelChangedEvent,
            new PointerEventHandler(ImageHost_PointerWheelChanged), true);

        // 快捷键系统
        SetupAccelerators();

        Strip.ItemsSource = _items;
        ZoomSlider.ValueChanged += ZoomSlider_ValueChanged;
        ImageHost.ViewChanged += ImageHost_ViewChanged;

        // 播放失败监听：生成规范错误代码并展示横幅，同时提供调用外部播放器选项
        Player.MediaPlayer.MediaFailed += (_, args) =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                uint hr = (uint)args.ExtendedErrorCode.HResult;
                var report = AppErrorService.CreateReport(
                    AppErrorService.ModMedia,
                    "视频播放 (MediaViewer)",
                    args.ExtendedErrorCode,
                    $"视频解码或播放失败 ({args.Error}: {args.ErrorMessage})，建议使用系统播放器打开",
                    hr);
                _currentErrorReport = report;
                ViewerErrorBar.Title = report.Title;
                ViewerErrorBar.Message = report.RefinedMessage;
                ViewerCopyBtn.Content = "复制详情";
                ViewerErrorBar.IsOpen = true;
            });
        };

        // 窗口关闭：在 AppWindow.Closing（窗口销毁前）安全暂停并解除流引用，绝不调用 Player.MediaPlayer.Dispose()！
        // MediaPlayerElement 内部托管 MediaPlayer 实例，手动 Dispose 会导致 0xc0000005 访问冲突与死锁闪退
        AppWindow.Closing += (sender, args) =>
        {
            try
            {
                if (Player.Source is IDisposable disp)
                {
                    try { disp.Dispose(); } catch { }
                }
                Player.Source = null;
                Player.MediaPlayer?.Pause();
                ImageCtrl.Source = null;
                Strip.ItemsSource = null;
                _items.Clear();
            }
            catch (Exception ex)
            {
                Log.Write("Viewer.Close", "安全关闭播放器异常: " + ex.Message);
            }
        };

        Activated += OnWindowActivated;
        Closed += OnWindowClosed;
        ShowCurrent();
    }

    private void SetupAccelerators()
    {
        void AddAcc(VirtualKey key, Action action, VirtualKeyModifiers mod = VirtualKeyModifiers.None)
        {
            var acc = new KeyboardAccelerator { Key = key, Modifiers = mod };
            acc.Invoked += (_, _) => action();
            MediaHost.KeyboardAccelerators.Add(acc);
        }

        // 左右切图
        AddAcc(VirtualKey.Left, () => _ = StepAsync(-1));
        AddAcc(VirtualKey.Right, () => _ = StepAsync(1));
        AddAcc(VirtualKey.A, () => _ = StepAsync(-1));
        AddAcc(VirtualKey.D, () => _ = StepAsync(1));
        AddAcc(VirtualKey.PageUp, () => _ = StepAsync(-1));
        AddAcc(VirtualKey.PageDown, () => _ = StepAsync(1));

        // 缩放操作
        AddAcc(VirtualKey.Number0, () => FitWindow_Click(null, null));
        AddAcc(VirtualKey.F, () => FitWindow_Click(null, null));
        AddAcc(VirtualKey.Space, () => FitWindow_Click(null, null));
        AddAcc(VirtualKey.Add, () => ZoomIn_Click(null, null));
        AddAcc(VirtualKey.Subtract, () => ZoomOut_Click(null, null));
        AddAcc(VirtualKey.T, () => StripToggle_Click(null, null));

        // 文件管理
        AddAcc(VirtualKey.Delete, () => Delete_Click(null, null));
        AddAcc(VirtualKey.C, () => Copy_Click(null, null), VirtualKeyModifiers.Control);
        AddAcc(VirtualKey.S, () => Download_Click(null, null), VirtualKeyModifiers.Control);
        AddAcc(VirtualKey.D, () => Download_Click(null, null), VirtualKeyModifiers.Control);

        // 退出
        AddAcc(VirtualKey.Escape, () => Close());
    }

    /// <summary>
    /// 精确计算让图片完整呈现在当前视口中的最佳宽高，并让其完美居中
    /// </summary>
    private void FitImageToHost(bool resetZoom = true)
    {
        double vw = MediaHost.ActualWidth;
        double vh = MediaHost.ActualHeight;
        if (vw <= 40 || vh <= 40) return;

        // 留出呼吸边距，防止图片紧贴窗口边框
        double availW = Math.Max(20, vw - 32);
        double availH = Math.Max(20, vh - 32);

        if (_originalWidth > 0 && _originalHeight > 0)
        {
            double scale = Math.Min(availW / _originalWidth, availH / _originalHeight);
            double fitW = Math.Max(10, Math.Round(_originalWidth * scale));
            double fitH = Math.Max(10, Math.Round(_originalHeight * scale));

            ImageWrapper.Width = fitW;
            ImageWrapper.Height = fitH;
            ImageCtrl.Width = fitW;
            ImageCtrl.Height = fitH;
        }
        else
        {
            ImageWrapper.Width = availW;
            ImageWrapper.Height = availH;
            ImageCtrl.Width = availW;
            ImageCtrl.Height = availH;
        }

        if (resetZoom)
        {
            ImageHost.ChangeView(0, 0, 1.0f, disableAnimation: true);
            UpdateZoomBadge(1.0f);
        }
    }

    private static bool IsVideo(FileEntry e) =>
        Path.GetExtension(e.Name).ToLowerInvariant() is ".mp4" or ".mkv" or ".mov" or ".avi" or ".webm" or ".3gp" or ".m4v";
    private static bool IsAudio(FileEntry e) =>
        Path.GetExtension(e.Name).ToLowerInvariant() is ".mp3" or ".flac" or ".wav" or ".aac" or ".ogg" or ".m4a";

    private string StreamUrl(FileEntry e) =>
        $"{_session.Client.BaseUrl}/file?path={Uri.EscapeDataString(e.AbsolutePath)}";

    private void ShowCurrent()
    {
        if (_items.Count == 0) return;
        _index = Math.Clamp(_index, 0, _items.Count - 1);
        var e = _items[_index];
        TitleText.Text = e.Name;
        ToolTipService.SetToolTip(TitleText, e.Name);
        CountText.Text = $"{_index + 1}/{_items.Count}";

        ViewerErrorBar.IsOpen = false;
        _currentErrorReport = null;

        Player.Visibility = Visibility.Collapsed;
        try { Player.MediaPlayer?.Pause(); } catch { }
        if (Player.Source is IDisposable oldSrc)
        {
            try { oldSrc.Dispose(); } catch { }
        }
        Player.Source = null;
        ImageHost.Visibility = Visibility.Collapsed;

        if (IsVideo(e) || IsAudio(e))
        {
            Player.Visibility = Visibility.Visible;
            try
            {
                Player.Source = MediaSource.CreateFromUri(new Uri(StreamUrl(e)));
            }
            catch (Exception ex)
            {
                var report = AppErrorService.CreateReport(
                    AppErrorService.ModMedia, "创建媒体源", ex, "无法加载媒体流");
                _currentErrorReport = report;
                ViewerErrorBar.Title = report.Title;
                ViewerErrorBar.Message = report.RefinedMessage;
                ViewerCopyBtn.Content = "复制详情";
                ViewerErrorBar.IsOpen = true;
            }
            ZoomBadgeBtn.Visibility = Visibility.Collapsed;
        }
        else
        {
            ImageHost.Visibility = Visibility.Visible;
            ZoomBadgeBtn.Visibility = Visibility.Visible;
            LoadImageAsync(e);
        }

        HighlightStrip();
    }

    private async void LoadImageAsync(FileEntry e)
    {
        // 先复位图片控件与尺寸
        _originalWidth = 0;
        _originalHeight = 0;
        ImageCtrl.Source = null;

        try
        {
            var stream = await ThumbLoader.Instance.GetAsync(_session.Client.BaseUrl, e.AbsolutePath, e.UpdateTimestamp, CancellationToken.None);
            if (stream is null) return;

            var bmp = new BitmapImage();
            bmp.ImageOpened += (_, _) =>
            {
                _originalWidth = bmp.PixelWidth;
                _originalHeight = bmp.PixelHeight;
                FitImageToHost(resetZoom: true);
            };

            await bmp.SetSourceAsync(stream);
            if (_items[_index].AbsolutePath == e.AbsolutePath)
            {
                _originalWidth = bmp.PixelWidth;
                _originalHeight = bmp.PixelHeight;
                ImageCtrl.Source = bmp;
                FitImageToHost(resetZoom: true);
            }
        }
        catch { }
    }

    private async void Next_Click(object sender, RoutedEventArgs e) => await StepAsync(1);
    private async void Prev_Click(object sender, RoutedEventArgs e) => await StepAsync(-1);

    private async Task StepAsync(int delta)
    {
        if (_items.Count == 0) return;
        _index = (_index + delta + _items.Count) % _items.Count;
        ShowCurrent();
        await Task.CompletedTask;
    }

    // ---------- 缩放交互（鼠标滚轮以指针为中心、滑动条、双击放大/还原、拖拽平移） ----------

    private void ImageHost_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var delta = e.GetCurrentPoint(MediaHost).Properties.MouseWheelDelta;
        if (delta == 0) return;
        e.Handled = true;

        var curZoom = ImageHost.ZoomFactor;
        float factor = delta > 0 ? 1.25f : 0.8f;
        float targetZoom = (float)Math.Clamp(curZoom * factor, 1.0f, 8.0f);
        if (Math.Abs(targetZoom - curZoom) < 0.005f) return;

        var ptrPos = e.GetCurrentPoint(MediaHost).Position;
        ZoomToPoint(targetZoom, ptrPos.X, ptrPos.Y);
    }

    private void ZoomToPoint(float targetZoom, double anchorX, double anchorY)
    {
        var curZoom = ImageHost.ZoomFactor;
        if (targetZoom <= 1.02f)
        {
            ImageHost.ChangeView(0, 0, 1.0f, false);
            UpdateZoomBadge(1.0f);
            return;
        }

        double factor = (double)targetZoom / curZoom;
        double newOffsetX = (ImageHost.HorizontalOffset + anchorX) * factor - anchorX;
        double newOffsetY = (ImageHost.VerticalOffset + anchorY) * factor - anchorY;

        ImageHost.ChangeView(Math.Max(0, newOffsetX), Math.Max(0, newOffsetY), targetZoom, false);
        UpdateZoomBadge(targetZoom);
    }

    private void ImageHost_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (ImageHost.ZoomFactor > 1.15f)
        {
            // 放大中 -> 双击快速还原为适应窗口
            ImageHost.ChangeView(0, 0, 1.0f, false);
            UpdateZoomBadge(1.0f);
        }
        else
        {
            // 适应窗口中 -> 双击以鼠标所在点放大到 2.5 倍
            var pos = e.GetPosition(MediaHost);
            ZoomToPoint(2.5f, pos.X, pos.Y);
        }
        e.Handled = true;
    }

    private void ImageHost_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(MediaHost);
        if (pt.Properties.IsLeftButtonPressed && ImageHost.ZoomFactor > 1.05f)
        {
            _isDragging = true;
            _dragStart = pt.Position;
            _startOffsetX = ImageHost.HorizontalOffset;
            _startOffsetY = ImageHost.VerticalOffset;
            ImageHost.CapturePointer(e.Pointer);
            e.Handled = true;
        }
    }

    private void ImageHost_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_isDragging)
        {
            var cur = e.GetCurrentPoint(MediaHost).Position;
            var dx = cur.X - _dragStart.X;
            var dy = cur.Y - _dragStart.Y;
            ImageHost.ChangeView(_startOffsetX - dx, _startOffsetY - dy, null, true);
            e.Handled = true;
        }
    }

    private void ImageHost_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_isDragging)
        {
            _isDragging = false;
            ImageHost.ReleasePointerCapture(e.Pointer);
            e.Handled = true;
        }
    }

    private void ImageHost_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _isDragging = false;
    }

    private void ImageHost_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        UpdateZoomBadge(ImageHost.ZoomFactor);
    }

    private void UpdateZoomBadge(float zoom)
    {
        ZoomPercentText.Text = $"{Math.Round(zoom * 100)}%";
        if (!_sliderSyncing && ZoomSlider is not null)
        {
            _sliderSyncing = true;
            ZoomSlider.Value = zoom;
            _sliderSyncing = false;
        }
    }

    private void ZoomSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_sliderSyncing) return;
        var centerPos = new Windows.Foundation.Point(MediaHost.ActualWidth / 2, MediaHost.ActualHeight / 2);
        ZoomToPoint((float)e.NewValue, centerPos.X, centerPos.Y);
    }

    private void ZoomIn_Click(object? sender, RoutedEventArgs? e)
    {
        var next = Math.Min(8.0f, ImageHost.ZoomFactor * 1.3f);
        ZoomToPoint(next, MediaHost.ActualWidth / 2, MediaHost.ActualHeight / 2);
    }

    private void ZoomOut_Click(object? sender, RoutedEventArgs? e)
    {
        var prev = Math.Max(1.0f, ImageHost.ZoomFactor / 1.3f);
        ZoomToPoint(prev, MediaHost.ActualWidth / 2, MediaHost.ActualHeight / 2);
    }

    private void FitWindow_Click(object? sender, RoutedEventArgs? e)
    {
        FitImageToHost(resetZoom: true);
    }

    // ---------- 文件管理与工具栏 ----------

    private async void Delete_Click(object? sender, RoutedEventArgs? e)
    {
        if (_items.Count == 0 || _isDeleteDialogOpen) return;
        var entry = _items[_index];
        _isDeleteDialogOpen = true;
        bool confirmedByDeleteKey = false;
        var confirm = new ContentDialog
        {
            XamlRoot = Content.XamlRoot!,
            Title = "确认删除",
            Content = $"将删除手机上的「{entry.Name}」，删除后无法恢复。",
            PrimaryButtonText = "取消",
            SecondaryButtonText = "删除",
            DefaultButton = ContentDialogButton.Secondary
        };
        void OnDialogPreviewKeyDown(object s, KeyRoutedEventArgs args)
        {
            if (args.Key == VirtualKey.Delete)
            {
                args.Handled = true;
                confirmedByDeleteKey = true;
                confirm.Hide();
            }
        }
        confirm.PreviewKeyDown += OnDialogPreviewKeyDown;
        ContentDialogResult result;
        try
        {
            result = await confirm.ShowAsync();
        }
        finally
        {
            confirm.PreviewKeyDown -= OnDialogPreviewKeyDown;
            _isDeleteDialogOpen = false;
        }
        if (result != ContentDialogResult.Secondary && !confirmedByDeleteKey) return;
        try
        {
            await _session.Client.DeleteAsync(new List<string> { entry.AbsolutePath });
            ThumbLoader.Instance.Invalidate(entry.AbsolutePath);
            _items.RemoveAt(_index);
            MediaDeleted?.Invoke(entry.AbsolutePath);
            if (_items.Count == 0) { Close(); return; }
            if (_index >= _items.Count) _index = _items.Count - 1;
            ShowCurrent();
        }
        catch (Exception ex)
        {
            var err = new ContentDialog { XamlRoot = Content.XamlRoot!, Title = "删除失败", Content = ex.Message, CloseButtonText = "好" };
            await err.ShowAsync();
        }
    }

    private async void Copy_Click(object? sender, RoutedEventArgs? e)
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

    private async void Download_Click(object? sender, RoutedEventArgs? e)
    {
        if (_items.Count == 0) return;
        await TransferHelper.DownloadOneAsync(_session, _items[_index], Content.XamlRoot!);
    }

    // ---------- 底部预览条与当前项高亮 ----------

    private void StripToggle_Click(object? sender, RoutedEventArgs? e)
    {
        StripHost.Visibility = StripHost.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }

    private int IndexOfPath(string path)
    {
        for (int i = 0; i < _items.Count; i++)
            if (_items[i].AbsolutePath == path) return i;
        return -1;
    }

    private void StripItem_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string path) return;
        var idx = IndexOfPath(path);
        if (idx >= 0) { _index = idx; ShowCurrent(); }
    }

    private async void StripThumb_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is not Image img) return;
        if (args.NewValue is not FileEntry entry) return;
        img.Tag = entry.AbsolutePath;
        if (img.Parent is Border border)
        {
            bool isCurrent = _items.Count > 0 && _index >= 0 && _index < _items.Count
                             && _items[_index].AbsolutePath == entry.AbsolutePath;
            UpdateStripBorder(border, isCurrent);
        }
        try
        {
            await _stripGate.WaitAsync();
            if (img.Tag as string != entry.AbsolutePath) return;
            var stream = await ThumbLoader.Instance.GetAsync(_session.Client.BaseUrl, entry.AbsolutePath, entry.UpdateTimestamp, CancellationToken.None);
            if (stream is null || img.Tag as string != entry.AbsolutePath) return;
            var bmp = new BitmapImage { DecodePixelWidth = 144 };
            await bmp.SetSourceAsync(stream);
            if (img.Tag as string == entry.AbsolutePath) img.Source = bmp;
        }
        catch { }
        finally { _stripGate.Release(); }
    }

    private static void UpdateStripBorder(Border b, bool isCurrent)
    {
        var accentBrush = Application.Current.Resources.TryGetValue("AppAccentBrush", out var ab)
            ? (Brush)ab : new SolidColorBrush(Microsoft.UI.Colors.Orange);
        b.BorderBrush = isCurrent ? accentBrush : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        b.BorderThickness = isCurrent ? new Thickness(2.5) : new Thickness(2);
    }

    private void HighlightStrip()
    {
        try
        {
            var sv = FindDescendant<ScrollViewer>(Strip);
            sv?.ChangeView(Math.Max(0, _index * 74 - 280), null, null, false);
        }
        catch { }

        // 延迟到容器就绪后高亮当前项的边框
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_items.Count == 0 || _index < 0 || _index >= _items.Count) return;
            var currentPath = _items[_index].AbsolutePath;

            for (int i = 0; i < _items.Count; i++)
            {
                if (Strip.ContainerFromIndex(i) is ListViewItem container)
                {
                    if (FindDescendantByName<Border>(container, "ThumbBorder") is { } b)
                    {
                        UpdateStripBorder(b, _items[i].AbsolutePath == currentPath);
                    }
                }
            }
        });
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T hit) return hit;
            var deep = FindDescendant<T>(child);
            if (deep is not null) return deep;
        }
        return null;
    }

    private static T? FindDescendantByName<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T fe && fe.Name == name) return fe;
            var deep = FindDescendantByName<T>(child, name);
            if (deep is not null) return deep;
        }
        return null;
    }

    private void ViewerCopyBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_currentErrorReport is { } report)
        {
            if (AppErrorService.CopyReportToClipboard(report))
            {
                ViewerCopyBtn.Content = "已复制详情 ✓";
            }
        }
    }

    private async void ViewerExternalBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_items.Count == 0) return;
        var entry = _items[_index];
        ViewerExternalBtn.IsEnabled = false;
        try
        {
            var tmp = Path.Combine(Path.GetTempPath(), "fsend_play_" + entry.Name);
            if (!File.Exists(tmp) || new FileInfo(tmp).Length != entry.Size)
            {
                using var net = await _session.Client.DownloadFileStreamAsync(entry.AbsolutePath);
                await using var fs = File.Create(tmp);
                await net.CopyToAsync(fs);
            }
            var storageFile = await StorageFile.GetFileFromPathAsync(tmp);
            await Windows.System.Launcher.LaunchFileAsync(storageFile);
        }
        catch (Exception ex)
        {
            Log.Write("Viewer.ExternalPlay", "调起外部播放器失败: " + ex.Message);
        }
        finally
        {
            ViewerExternalBtn.IsEnabled = true;
        }
    }

    private void ViewerErrorBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        _currentErrorReport = null;
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        FitImageToHost(resetZoom: false);
        if (_closed) return;
        if (args.WindowActivationState == WindowActivationState.Deactivated &&
            _ownerHwnd != IntPtr.Zero &&
            Environment.TickCount64 <= _launchGuardUntil &&
            GetForegroundWindow() == _ownerHwnd)
        {
            // 仅对抗这一次打开期主窗口误抢前台，随后立即结束保护，避免循环或干扰后续切窗
            _launchGuardUntil = 0;
            DispatcherQueue.TryEnqueue(BringSelfToFront);
        }
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _closed = true;
        _launchGuardUntil = 0;
        _ownerHwnd = IntPtr.Zero;
        Activated -= OnWindowActivated;
        Closed -= OnWindowClosed;
    }

    private void BringSelfToFront()
    {
        if (_closed) return;
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter p &&
            p.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized)
        {
            p.Restore();
        }
        AppWindow.Show();
        Activate();
        var hwnd = WindowNative.GetWindowHandle(this);
        if (hwnd != IntPtr.Zero)
        {
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
        }
    }

    private void BringToFrontForLaunch(IntPtr ownerHwnd)
    {
        _ownerHwnd = ownerHwnd;
        _launchGuardUntil = Environment.TickCount64 + 800;
        BringSelfToFront();

        foreach (var delayMs in new[] { 80, 260 })
        {
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(delayMs);
            timer.IsRepeating = false;
            timer.Tick += (_, _) =>
            {
                if (_closed || _ownerHwnd == IntPtr.Zero || Environment.TickCount64 > _launchGuardUntil) return;
                if (GetForegroundWindow() == _ownerHwnd)
                {
                    BringSelfToFront();
                }
            };
            timer.Start();
        }
    }

    public static async Task LaunchAsync(DeviceSession session, List<FileEntry> items, FileEntry current)
    {
        try
        {
            Log.Write("Viewer", $"创建查看器：{items.Count} 项，当前 {current.Name}");
            var ownerHwnd = App.MainWindow is { } mw ? WindowNative.GetWindowHandle(mw) : GetForegroundWindow();
            var w = new MediaViewerWindow(session, items, current);
            w.BringToFrontForLaunch(ownerHwnd);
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
