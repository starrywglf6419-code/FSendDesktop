using System.Collections.ObjectModel;
using FSendDesktop.Infrastructure;
using FSendDesktop.Models;
using FSendDesktop.Services;
using FSendDesktop.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;

namespace FSendDesktop.Views;

/// <summary>图库页：官方时间线视图 —— 全部/图片/影片 × 年/月/日分组，右侧时间轴拖动跳转。</summary>
public sealed partial class GalleryPage : Page
{
    public ObservableCollection<FileEntry> AllMedia { get; } = new();
    public CollectionViewSource GroupedPhotos { get; } = new() { IsSourceGrouped = true };

    private string _filter = "all";      // all | photo | video
    private string _granularity = "month";
    private List<FileEntry> _flat = new();
    private readonly SemaphoreSlim _thumbGate = new(8);
    private bool _suppressTimeline;

    private MainWindow? Owner => WindowHelper.FindOwnerWindow(this);
    private DeviceSession? Session => Owner?.Session;

    public GalleryPage()
    {
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            if (_flat.Count == 0) await LoadAllAsync();
        };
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

        var groups = filtered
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

        GroupedPhotos.Source = groups;
        _suppressTimeline = true;
        TimelineSlider.Value = 0;
        _suppressTimeline = false;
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

    /// <summary>时间轴拖动 → 滚动浏览位置。</summary>
    private void Timeline_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressTimeline) return;
        var sv = FindDescendant<ScrollViewer>(PhotoGrid);
        if (sv is null || sv.ScrollableHeight <= 0) return;
        var ratio = 1.0 - e.NewValue / 100.0;    // 滑块顶端 = 最新
        sv.ChangeView(null, sv.ScrollableHeight * ratio, null, true);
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
