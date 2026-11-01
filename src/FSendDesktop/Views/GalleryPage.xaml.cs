using System.Collections.ObjectModel;
using FSendDesktop.Infrastructure;
using FSendDesktop.Models;
using FSendDesktop.Services;
using FSendDesktop.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;

namespace FSendDesktop.Views;

/// <summary>图库页：官方时间线视图 —— 全部/图片/影片 × 年/月/日分组，右侧时间轴（年份数字刻度 + 短线刻度，位置按照片数量分布）。</summary>
public sealed partial class GalleryPage : Page
{
    public ObservableCollection<FileEntry> AllMedia { get; } = new();
    public CollectionViewSource GroupedPhotos { get; } = new() { IsSourceGrouped = true };

    private string _filter = "all";      // all | photo | video
    private string _granularity = "month";
    private List<FileEntry> _flat = new();
    private List<PhotoGroupVM> _groups = new();
    private readonly SemaphoreSlim _thumbGate = new(8);

    private MainWindow? Owner => WindowHelper.FindOwnerWindow(this);
    private DeviceSession? Session => Owner?.Session;

    public GalleryPage()
    {
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            HookRailScrollSync();
            if (_flat.Count == 0) await LoadAllAsync();
        };
        RailRoot.SizeChanged += (_, _) => RebuildRail();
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
        var filtered = _flat.Where(c => _filter switch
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

    // ---------- 右侧时间轴：刻度位置 = 累计照片占比，年份画数字、月/日画短线 ----------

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

        double h = RailHeight;
        int cum = 0;
        int lastYear = int.MinValue;
        foreach (var g in _groups)
        {
            double y = cum / (double)total * h;
            var first = g.Count > 0 ? g[0] : null;
            int year = first is null ? lastYear
                : DateTimeOffset.FromUnixTimeMilliseconds(first.UpdateTimestamp).LocalDateTime.Year;

            bool isYearBoundary = year != lastYear;
            lastYear = year;

            if (isYearBoundary)
            {
                // 年份数字 + 长刻度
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

                RailTicks.Children.Add(new Border
                {
                    Width = 14, Height = 2,
                    Background = (Brush)Application.Current.Resources["AppInkSecondaryBrush"],
                    VerticalAlignment = VerticalAlignment.Top
                });
                var tick = RailTicks.Children[^1];
                Canvas.SetTop(tick, Math.Max(0, y - 1));
            }
            else
            {
                // 月/日短线刻度
                RailTicks.Children.Add(new Border
                {
                    Width = 7, Height = 1,
                    Background = (Brush)Application.Current.Resources["AppStrokeStrongBrush"],
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top
                });
                var tick = RailTicks.Children[^1];
                Canvas.SetTop(tick, Math.Max(0, y));
            }
            cum += g.Count;
        }

        // 缩略图滚动后同步滑块位置
        UpdateRailFromScroll();
    }

    private void HookRailScrollSync()
    {
        if (_gridSV is not null) return;
        _gridSV = FindDescendant<ScrollViewer>(PhotoGrid);
        if (_gridSV is not null)
            _gridSV.ViewChanged += (_, _) => { if (!_railDragging) UpdateRailFromScroll(); };
        else
        {
            // 内容尚未挂载好，稍后再试一次
            DispatcherQueue.TryEnqueue(async () => { await Task.Delay(400); HookRailScrollSync(); RebuildRail(); });
        }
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
        RailTipText.Text = label;
        RailTip.Visibility = _railDragging || _groups.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RailTip.Margin = new Thickness(0, Math.Clamp(frac * h - 30, 0, Math.Max(0, h - 26)), 0, 0);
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
        if (e.ClickedItem is not FileEntry entry || Session is null) return;
        var mediaList = _flat.Where(c => FileIcons.IsMedia(c.Name)).ToList();
        await MediaViewerWindow.LaunchAsync(Session, mediaList, entry);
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
            var bmp = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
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
