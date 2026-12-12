using System.Collections.ObjectModel;
using FSendDesktop.Infrastructure;
using FSendDesktop.Models;
using FSendDesktop.Services;
using FSendDesktop.ViewModels;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Core;

namespace FSendDesktop.Views;

/// <summary>图库页：官方时间线视图 —— 全部/图片/影片 × 年/月/日分组，右侧时间轴（年份数字刻度 + 短线刻度，位置按照片数量分布）。</summary>
public sealed partial class GalleryPage : Page
{
    public ObservableCollection<FileEntry> AllMedia { get; } = new();
    public CollectionViewSource GroupedPhotos { get; } = new() { IsSourceGrouped = true };

    private string _filter = "all";      // all | photo | video
    private string _granularity = "month";
    private bool _cameraOnly;
    private List<FileEntry> _flat = new();
    private List<FileEntry>? _cameraFlat;
    private List<PhotoGroupVM> _groups = new();
    private readonly SemaphoreSlim _thumbGate = new(8);
    private bool _isUnloaded;
    private double? _pendingRestoreScrollOffset;

    private MainWindow? Owner => WindowHelper.FindOwnerWindow(this);
    private DeviceSession? Session => Owner?.Session;

    public GalleryPage()
    {
        InitializeComponent();
        AddAccelerators();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        RailRoot.SizeChanged += OnRailRootSizeChanged;
    }

    private void AddAccelerators()
    {
        var selectAll = new KeyboardAccelerator { Key = VirtualKey.A, Modifiers = VirtualKeyModifiers.Control };
        selectAll.Invoked += (_, args) =>
        {
            if (FocusManager.GetFocusedElement(XamlRoot) is TextBox) return;
            args.Handled = true;
            if (PhotoGrid.SelectedItems.Count == TotalCount && TotalCount > 0)
                PhotoGrid.SelectedItems.Clear();
            else
                PhotoGrid.SelectAll();
        };
        KeyboardAccelerators.Add(selectAll);

        var clearSel = new KeyboardAccelerator { Key = VirtualKey.Escape };
        clearSel.Invoked += (_, args) =>
        {
            if (FocusManager.GetFocusedElement(XamlRoot) is TextBox) return;
            if (PhotoGrid.SelectedItems.Count == 0 && FMultiSelect.IsChecked != true) return;
            args.Handled = true;
            PhotoGrid.SelectedItems.Clear();
            if (FMultiSelect.IsChecked == true)
            {
                FMultiSelect.IsChecked = false;
                ApplyMultiSelectMode(false);
            }
            else
            {
                UpdateSelectionHint();
            }
        };
        KeyboardAccelerators.Add(clearSel);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isUnloaded = false;
        MediaViewerWindow.MediaDeleted -= OnMediaDeleted;
        MediaViewerWindow.MediaDeleted += OnMediaDeleted;

        var st = AppState.GalleryState;
        _filter = st.Filter;
        _granularity = st.Granularity;
        _cameraOnly = st.CameraOnly;
        _pendingRestoreScrollOffset = st.ScrollOffset > 0 ? st.ScrollOffset : null;
        FAll.IsChecked = _filter == "all";
        FPhoto.IsChecked = _filter == "photo";
        FVideo.IsChecked = _filter == "video";
        GYear.IsChecked = _granularity == "year";
        GMonth.IsChecked = _granularity == "month";
        GDay.IsChecked = _granularity == "day";
        FCamera.IsChecked = _cameraOnly;
        FMultiSelect.IsChecked = false;
        ApplyMultiSelectMode(false);

        HookRailScrollSync();
        if (_cameraOnly && _cameraFlat is null) await LoadCameraAlbumAsync();
        if (_flat.Count == 0) await LoadAllAsync();
        TryRestoreScrollOffset();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isUnloaded = true;
        AppState.GalleryState.Filter = _filter;
        AppState.GalleryState.Granularity = _granularity;
        AppState.GalleryState.CameraOnly = _cameraOnly;
        AppState.GalleryState.ScrollOffset = _gridSV?.VerticalOffset ?? 0;

        MediaViewerWindow.MediaDeleted -= OnMediaDeleted;
        RailRoot.SizeChanged -= OnRailRootSizeChanged;
        if (_gridSV is not null)
        {
            _gridSV.ViewChanged -= OnGridScrollViewChanged;
            _gridSV = null;
        }
        PhotoGrid.SelectedItems.Clear();
        GroupedPhotos.Source = null;
        _groups.Clear();
        _flat.Clear();
        _cameraFlat = null;
        RailTicks.Children.Clear();
        RailLabels.Children.Clear();
    }

    private void OnRailRootSizeChanged(object sender, SizeChangedEventArgs e) => RebuildRail();

    private void OnMediaDeleted(string path)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isUnloaded) return;
            bool removed = _flat.RemoveAll(c => string.Equals(c.AbsolutePath, path, StringComparison.OrdinalIgnoreCase)) > 0;
            if (_cameraFlat is not null)
                removed |= _cameraFlat.RemoveAll(c => string.Equals(c.AbsolutePath, path, StringComparison.OrdinalIgnoreCase)) > 0;
            if (!removed) return;
            double savedOffset = _gridSV?.VerticalOffset ?? 0;
            Regroup();
            if (savedOffset > 0 && _gridSV is not null)
            {
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    if (!_isUnloaded) _gridSV?.ChangeView(null, savedOffset, null, true);
                });
            }
        });
    }

    private static bool IsVideoName(string name) =>
        Path.GetExtension(name).ToLowerInvariant() is ".mp4" or ".mkv" or ".mov" or ".avi" or ".webm" or ".3gp" or ".m4v";

    private async Task LoadAllAsync()
    {
        if (Session is null) return;
        try
        {
            var r = await Session.Client.ListAllPhotosAsync();
            _flat = (r?.Children ?? new()).Where(c => !c.IsFolder)
                .OrderByDescending(c => c.UpdateTimestamp)
                .ToList();
            Regroup();
        }
        catch (Exception ex)
        {
            Log.Write("Gallery", ex.Message);
        }
    }

    /// <summary>按过滤与粒度重新分组（从新到旧）。</summary>
    private void Regroup()
    {
        IEnumerable<FileEntry> source = _cameraOnly
            ? (_cameraFlat ?? _flat.Where(IsCameraPath))
            : _flat;

        var filtered = source.Where(c => _filter switch
        {
            "photo" => !IsVideoName(c.Name) && FileIcons.IsImage(c.Name),
            "video" => IsVideoName(c.Name),
            _ => true
        }).ToList();

        _groups = filtered
            .GroupBy(c =>
            {
                var d = DateTimeOffset.FromUnixTimeMilliseconds(c.UpdateTimestamp).LocalDateTime;
                return _granularity switch
                {
                    "year" => $"{d:yyyy年}",
                    "day" => $"{d:yyyy年M月d日}",
                    _ => $"{d:yyyy年M月}"
                };
            })
            .OrderByDescending(g => g.First().UpdateTimestamp)
            .Select(g =>
            {
                var vm = new PhotoGroupVM { Label = g.Key };
                vm.AddRange(g);
                return vm;
            })
            .ToList();

        GroupedPhotos.Source = _groups;
        RebuildRail();
    }

    private void Filter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton tb) return;
        _filter = (string)tb.Tag;
        FAll.IsChecked = _filter == "all";
        FPhoto.IsChecked = _filter == "photo";
        FVideo.IsChecked = _filter == "video";
        Regroup();
    }

    private void Granularity_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton tb) return;
        _granularity = (string)tb.Tag;
        GYear.IsChecked = _granularity == "year";
        GMonth.IsChecked = _granularity == "month";
        GDay.IsChecked = _granularity == "day";
        Regroup();
    }

    private async void Camera_Click(object sender, RoutedEventArgs e)
    {
        _cameraOnly = FCamera.IsChecked == true;
        if (_cameraOnly && _cameraFlat is null)
            await LoadCameraAlbumAsync();
        Regroup();
    }

    private void MultiSelect_Click(object sender, RoutedEventArgs e)
        => ApplyMultiSelectMode(FMultiSelect.IsChecked == true);

    private void ApplyMultiSelectMode(bool multi)
    {
        PhotoGrid.SelectionMode = multi ? ListViewSelectionMode.Multiple : ListViewSelectionMode.Extended;
        PhotoGrid.IsItemClickEnabled = !multi;
        if (!multi) PhotoGrid.SelectedItems.Clear();
        UpdateSelectionHint();
    }

    private void PhotoGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => UpdateSelectionHint();

    private void UpdateSelectionHint()
    {
        int count = PhotoGrid.SelectedItems.Count;
        bool show = FMultiSelect.IsChecked == true || count > 1;
        SelectionHintText.Text = count > 0 ? $"已选 {count} 项" : "点击选择照片";
        SelectionHintText.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task RefreshAfterChangeAsync()
    {
        if (_isUnloaded || Session is null) return;
        double savedOffset = _gridSV?.VerticalOffset ?? 0;
        if (_cameraOnly)
            await LoadCameraAlbumAsync();
        else
            _cameraFlat = null;
        await LoadAllAsync();
        if (!_isUnloaded && savedOffset > 0 && _gridSV is not null)
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (!_isUnloaded) _gridSV?.ChangeView(null, savedOffset, null, true);
            });
        }
    }

    private async Task LoadCameraAlbumAsync()
    {
        if (Session is null) return;
        try
        {
            var albumsRes = await Session.Client.ListAlbumsAsync();
            var cameraAlbums = new List<AlbumEntry>();
            CollectCameraAlbums(albumsRes?.Children, cameraAlbums);
            if (cameraAlbums.Count == 0) return;

            var merged = new List<FileEntry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var album in cameraAlbums)
            {
                if (string.IsNullOrWhiteSpace(album.Path)) continue;
                var photos = await Session.Client.ListAlbumPhotosAsync(album.Path);
                foreach (var item in photos?.Children ?? new())
                {
                    if (!item.IsFolder && seen.Add(item.AbsolutePath))
                        merged.Add(item);
                }
            }

            _cameraFlat = merged.OrderByDescending(c => c.UpdateTimestamp).ToList();
        }
        catch (Exception ex)
        {
            Log.Write("Gallery.Camera", ex.Message);
        }
    }

    private static void CollectCameraAlbums(IEnumerable<AlbumEntry>? entries, List<AlbumEntry> result)
    {
        if (entries is null) return;
        foreach (var entry in entries)
        {
            if (entry.IsFolder)
                CollectCameraAlbums(entry.Children, result);
            else if (IsCameraAlbum(entry))
                result.Add(entry);
        }
    }

    private static bool IsCameraAlbum(AlbumEntry album)
    {
        if (album.DisplayName.Equals("Camera", StringComparison.OrdinalIgnoreCase)
            || album.DisplayName == "相机")
            return true;

        var norm = album.Path.Replace('\\', '/').TrimEnd('/');
        return norm.EndsWith("/dcim/camera", StringComparison.OrdinalIgnoreCase)
            || norm.EndsWith("/camera", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCameraPath(FileEntry entry)
    {
        var norm = entry.AbsolutePath.Replace('\\', '/');
        return norm.Contains("/dcim/camera/", StringComparison.OrdinalIgnoreCase);
    }

    // ---------- 右侧时间轴：年份画数字 + 每年 11 条月短线（含 1 月与年刻度重合），位置都按累计照片占比 ----------

    private bool _railDragging;
    private ScrollViewer? _gridSV;

    private int TotalCount => _groups.Sum(g => g.Count);

    private double RailHeight => Math.Max(1, RailRoot.ActualHeight);

    private void RebuildRail()
    {
        RailTicks.Children.Clear();
        RailLabels.Children.Clear();
        var total = TotalCount;
        if (total == 0) return;

        // 汇总刻度点：type 1=年（数字标签+长刻度） type 0=月（短线）
        var ticks = new List<(double frac, int type, int year, int month)>();
        int lastYear = int.MinValue, lastMonth = int.MinValue;
        int cum = 0;
        foreach (var g in _groups)
        {
            foreach (var p in g)
            {
                var d = DateTimeOffset.FromUnixTimeMilliseconds(p.UpdateTimestamp).LocalDateTime;
                if (d.Year != lastYear)
                {
                    ticks.Add((total > 0 ? (double)cum / total : 0, 1, d.Year, d.Month));
                    lastYear = d.Year;
                    lastMonth = int.MinValue;
                }
                if (d.Month != lastMonth)
                {
                    ticks.Add((total > 0 ? (double)cum / total : 0, 0, d.Year, d.Month));
                    lastMonth = d.Month;
                }
                cum++;
            }
        }

        double h = RailHeight;
        double lastLabelY = -100;
        foreach (var (frac, type, year, month) in ticks)
        {
            var y = Math.Clamp(frac * h, 0, h);
            if (type == 1)
            {
                // 年份数字 + 长刻度（底部防重叠：离上一标签太近就不画）
                if (y - lastLabelY >= 18)
                {
                    var label = new TextBlock
                    {
                        Text = year.ToString(),
                        FontSize = 12,
                        Foreground = (Brush)Application.Current.Resources["AppInkSecondaryBrush"],
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Margin = new Thickness(0, 0, 4, 0)
                    };
                    Canvas.SetTop(label, Math.Max(0, y - 9));
                    RailLabels.Children.Add(label);
                    lastLabelY = Math.Max(0, y - 9);
                }
                RailTicks.Children.Add(new Border
                {
                    Width = 14, Height = 2,
                    Background = (Brush)Application.Current.Resources["AppInkSecondaryBrush"],
                    VerticalAlignment = VerticalAlignment.Top
                });
                Canvas.SetTop(RailTicks.Children[^1], Math.Max(0, y - 1));
            }
            else
            {
                // 月短线（与年刻度重合的 1 月由上面 type=1 覆盖位置，这里画略短的线）
                RailTicks.Children.Add(new Border
                {
                    Width = 8, Height = 1,
                    Background = (Brush)Application.Current.Resources["AppStrokeStrongBrush"],
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top
                });
                Canvas.SetTop(RailTicks.Children[^1], Math.Max(0, y));
            }
        }

        UpdateRailFromScroll();
    }

    /// <summary>RailTip 短格式：26.9.30 / 26.9。</summary>
    private static string ShortLabel(string label)
    {
        // "2026年9月30日" / "2026年9月" / "2026年" → 26.9.30 / 26.9 / 26
        var m = System.Text.RegularExpressions.Regex.Match(label, @"^(\d{4})年(\d{1,2})月(\d{1,2})");
        if (m.Success) return $"{m.Groups[1].Value[2..]}.{m.Groups[2].Value}.{m.Groups[3].Value}";
        var m2 = System.Text.RegularExpressions.Regex.Match(label, @"^(\d{4})年(\d{1,2})月");
        if (m2.Success) return $"{m2.Groups[1].Value[2..]}.{m2.Groups[2].Value}";
        var m3 = System.Text.RegularExpressions.Regex.Match(label, @"^(\d{4})年");
        return m3.Success ? m3.Groups[1].Value[2..] : label;
    }

    private void HookRailScrollSync()
    {
        if (_isUnloaded || _gridSV is not null) return;
        _gridSV = FindDescendant<ScrollViewer>(PhotoGrid);
        if (_gridSV is not null)
        {
            _gridSV.ViewChanged += OnGridScrollViewChanged;
            TryRestoreScrollOffset();
        }
        else
        {
            // 内容尚未挂载好，稍后再试一次
            DispatcherQueue.TryEnqueue(async () =>
            {
                await Task.Delay(400);
                if (_isUnloaded) return;
                HookRailScrollSync();
                RebuildRail();
            });
        }
    }

    private void TryRestoreScrollOffset()
    {
        if (_isUnloaded || _pendingRestoreScrollOffset is not { } offset || _gridSV is null || _groups.Count == 0)
            return;
        _pendingRestoreScrollOffset = null;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!_isUnloaded) _gridSV?.ChangeView(null, offset, null, true);
        });
    }

    private void OnGridScrollViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (!_railDragging) UpdateRailFromScroll();
    }

    /// <summary>当前可视首项 → 时间轴滑块位置。</summary>
    private void UpdateRailFromScroll()
    {
        var total = TotalCount;
        if (total == 0) return;
        var panel = FindDescendant<ItemsWrapGrid>(PhotoGrid);
        if (panel is null) return;
        int first = Math.Clamp(panel.FirstVisibleIndex, 0, total - 1);
        double frac = first / (double)Math.Max(1, total - 1);
        SetRailPosition(frac, LabelForIndex(first));
    }

    private void SetRailPosition(double frac, string label)
    {
        double h = RailHeight;
        RailThumb.Margin = new Thickness(0, Math.Clamp(frac * h - 7, 0, Math.Max(0, h - 14)), 0, 0);
        RailTipText.Text = ShortLabel(label);
        RailTip.Visibility = _groups.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        // 标签跟随 thumb（标签在页面层，相对 rail 顶部偏移 + 页内 margin 基准 10）
        RailTip.Margin = new Thickness(0, Math.Clamp(10 + frac * h - 12, 4, Math.Max(4, h - 20)), 60, 0);
    }

    /// <summary>索引 → 所属分组标签。</summary>
    private string LabelForIndex(int index)
    {
        int cum = 0;
        foreach (var g in _groups)
        {
            cum += g.Count;
            if (index < cum) return g.Label;
        }
        return _groups.LastOrDefault()?.Label ?? "";
    }

    private void Rail_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _railDragging = true;
        RailRoot.CapturePointer(e.Pointer);
        RailSeek(e);
    }

    private void Rail_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_railDragging) return;
        RailSeek(e);
    }

    private void Rail_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_railDragging) return;
        _railDragging = false;
        RailRoot.ReleasePointerCapture(e.Pointer);
    }

    /// <summary>拖动时间轴 → 跳到对应照片位置。</summary>
    private void RailSeek(PointerRoutedEventArgs e)
    {
        var total = TotalCount;
        if (total == 0) return;
        var pos = e.GetCurrentPoint(RailRoot).Position.Y;
        double frac = Math.Clamp(pos / RailHeight, 0, 1);
        int index = Math.Clamp((int)Math.Round(frac * (total - 1)), 0, total - 1);
        SetRailPosition(frac, LabelForIndex(index));
        ScrollToIndex(index);
    }

    private void ScrollToIndex(int index)
    {
        try
        {
            if (PhotoGrid.ContainerFromIndex(index) is FrameworkElement fe)
            {
                fe.StartBringIntoView(new BringIntoViewOptions
                {
                    VerticalAlignmentRatio = 0.05,
                    AnimationDesired = false
                });
                return;
            }
        }
        catch { }
        // 虚拟化未挂载时退回按比例估算
        if (_gridSV is { ScrollableHeight: > 0 } sv)
        {
            var total = TotalCount;
            sv.ChangeView(null, index / (double)Math.Max(1, total) * sv.ScrollableHeight, null, true);
        }
    }

    private async void PhotoGrid_ItemClick(object sender, ItemClickEventArgs e)
    {
        var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
        var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
        if (ctrl.HasFlag(CoreVirtualKeyStates.Down) || shift.HasFlag(CoreVirtualKeyStates.Down))
            return;

        Log.Write("Gallery.Click", $"ItemClick 触发：{e.ClickedItem?.GetType().Name ?? "null"}");
        if (e.ClickedItem is not FileEntry entry || Session is null)
        {
            Log.Write("Gallery.Click", $"无有效 entry（Session null={Session is null}）");
            return;
        }
        var mediaList = _groups.SelectMany(g => g).Where(c => FileIcons.IsMedia(c.Name)).ToList();
        if (!mediaList.Any(m => m.AbsolutePath == entry.AbsolutePath))
            mediaList.Add(entry);
        Log.Write("Gallery.Click", $"开查看器：{entry.Name}（媒体 {mediaList.Count}）");
        await MediaViewerWindow.LaunchAsync(Session, mediaList, entry);
    }

    /// <summary>右键 = 文件页同款菜单（预览/下载/重命名/移动/复制/剪切/删除，支持单选或多选批量操作）。</summary>
    private void PhotoGrid_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (Session is null) return;
        var entry = EntryFrom(e.OriginalSource);
        if (entry is null) return;

        var selected = PhotoGrid.SelectedItems.OfType<FileEntry>().ToList();
        if (!selected.Any(s => string.Equals(s.AbsolutePath, entry.AbsolutePath, StringComparison.OrdinalIgnoreCase)))
        {
            PhotoGrid.SelectedItems.Clear();
            PhotoGrid.SelectedItems.Add(entry);
            selected = new List<FileEntry> { entry };
        }

        var menu = FileMenu.Build(
            entry,
            Session,
            this,
            onChanged: () => _ = RefreshAfterChangeAsync(),
            enableAlbumMove: true,
            currentAlbumPath: null,
            selectedEntries: selected);
        menu.ShowAt((FrameworkElement)sender, e.GetPosition((FrameworkElement)sender));
    }

    private FileEntry? EntryFrom(object? originalSource)
    {
        var fe = originalSource as FrameworkElement;
        while (fe is not null && fe.DataContext is not FileEntry)
            fe = fe.Parent as FrameworkElement ?? (fe as ContentPresenter)?.Content as FrameworkElement;
        return fe?.DataContext as FileEntry;
    }

    // ---------- 缩略图（ContainerContentChanging，视频走图标） ----------

    private void PhotoGrid_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is not FileEntry entry || Session is null) return;
        var root = FindDescendant<Grid>(args.ItemContainer);
        if (root is null) return;
        var img = FindDescendant<Image>(root);
        var badge = FindDescendant<FontIcon>(root);
        if (img is null) return;

        bool isVideo = IsVideoName(entry.Name);
        if (badge is not null) badge.Visibility = isVideo ? Visibility.Visible : Visibility.Collapsed;

        if (isVideo || !FileIcons.IsImage(entry.Name))
        {
            img.Tag = null;
            img.Source = null;
            return;
        }
        LoadThumbInto(img, entry);
    }

    private async void LoadThumbInto(Image img, FileEntry entry)
    {
        if (img.Tag as string == entry.AbsolutePath && img.Source is not null) return;
        var baseUrl = Session!.Client.BaseUrl;
        img.Tag = entry.AbsolutePath;
        img.Source = null;
        try
        {
            await _thumbGate.WaitAsync();
            if (img.Tag as string != entry.AbsolutePath) return;
            var stream = await ThumbLoader.Instance.GetAsync(baseUrl, entry.AbsolutePath, entry.UpdateTimestamp, CancellationToken.None);
            if (stream is null || img.Tag as string != entry.AbsolutePath) return;
            var bmp = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage { DecodePixelWidth = 256 };
            await bmp.SetSourceAsync(stream);
            if (img.Tag as string == entry.AbsolutePath) img.Source = bmp;
        }
        catch (Exception ex) { Log.Write("Gallery.Thumb", $"异常 {entry.Name}: {ex.Message}"); }
        finally { _thumbGate.Release(); }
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
}
