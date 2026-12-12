using System.Collections.ObjectModel;
using System.IO;
using FSendDesktop.Infrastructure;
using FSendDesktop.Models;
using FSendDesktop.Services;
using FSendDesktop.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace FSendDesktop.Views;

/// <summary>相册页：官方 /album 协议的列表/新建/删除/重命名/内容浏览。</summary>
public sealed partial class AlbumsPage : Page
{
    public ObservableCollection<AlbumEntry> Albums { get; } = new();
    public ObservableCollection<FileEntry> AlbumPhotos { get; } = new();
    public CollectionViewSource GroupedPhotos { get; } = new() { IsSourceGrouped = true };

    private AlbumEntry? _current;
    private readonly List<FileEntry> _rawPhotos = new();
    private List<FileEntry> _displayedFlat = new();
    private List<PhotoGroupVM> _groups = new();
    private string _granularity = "none";   // none | year | month | day
    private string _sortBy = "time";        // time | size
    private bool _sortAsc = false;
    private long _albumLoadSeq;
    private readonly SemaphoreSlim _thumbGate = new(4);
    private bool _isUnloaded;

    private MainWindow? Owner => WindowHelper.FindOwnerWindow(this);
    private DeviceSession? Session => Owner?.Session;

    public AlbumsPage()
    {
        InitializeComponent();
        AlbumGrid.ItemsSource = Albums;
        PhotoGrid.ItemsSource = AlbumPhotos;

        var st = AppState.AlbumsState;
        _granularity = st.Granularity is "year" or "month" or "day" ? st.Granularity : "none";
        _sortBy = st.SortBy is "size" or "time" ? st.SortBy : "time";
        _sortAsc = st.SortAsc;
        SyncToolbarState();

        AddAccelerators();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void AddAccelerators()
    {
        var selectAllAcc = new KeyboardAccelerator
        {
            Key = VirtualKey.A,
            Modifiers = VirtualKeyModifiers.Control
        };
        selectAllAcc.Invoked += (_, args) =>
        {
            if (_current is null) return;
            if (FocusManager.GetFocusedElement(XamlRoot) is TextBox) return;
            args.Handled = true;
            SelectAll_Click(null, null);
        };
        KeyboardAccelerators.Add(selectAllAcc);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isUnloaded = false;
        AlbumGrid.ItemsSource = Albums;
        MediaViewerWindow.MediaDeleted -= OnMediaDeleted;
        MediaViewerWindow.MediaDeleted += OnMediaDeleted;

        var savedAlbumId = AppState.AlbumsState.SelectedAlbumId;
        var savedOffset = AppState.AlbumsState.ScrollOffset;

        await LoadAsync();
        if (_isUnloaded) return;

        if (!string.IsNullOrEmpty(savedAlbumId))
        {
            var match = Albums.FirstOrDefault(a => a.AlbumId == savedAlbumId);
            if (match is not null)
            {
                await OpenAlbumAsync(match, savedOffset > 0 ? savedOffset : null);
                return;
            }
        }

        if (savedOffset > 0)
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (!_isUnloaded)
                    FindDescendant<ScrollViewer>(AlbumGrid)?.ChangeView(null, savedOffset, null, true);
            });
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isUnloaded = true;
        Interlocked.Increment(ref _albumLoadSeq);
        SaveState();
        var sv = _current is not null
            ? FindDescendant<ScrollViewer>(PhotoGrid)
            : FindDescendant<ScrollViewer>(AlbumGrid);
        AppState.AlbumsState.ScrollOffset = sv?.VerticalOffset ?? 0;

        MediaViewerWindow.MediaDeleted -= OnMediaDeleted;
        PhotoGrid.ItemsSource = null;
        AlbumGrid.ItemsSource = null;
        GroupedPhotos.Source = null;
        _groups.Clear();
        _rawPhotos.Clear();
        _displayedFlat.Clear();
        AlbumPhotos.Clear();
        Albums.Clear();
    }

    private void SaveState()
    {
        var st = AppState.AlbumsState;
        st.SelectedAlbumId = _current?.AlbumId;
        st.SelectedAlbumName = _current?.DisplayName;
        st.Granularity = _granularity;
        st.SortBy = _sortBy;
        st.SortAsc = _sortAsc;
    }

    private void SyncToolbarState()
    {
        GYear.IsChecked = _granularity == "year";
        GMonth.IsChecked = _granularity == "month";
        GDay.IsChecked = _granularity == "day";

        SortSizeItem.IsChecked = _sortBy == "size";
        SortTimeItem.IsChecked = _sortBy == "time";
        SortAscItem.IsChecked = _sortAsc;
        SortDescItem.IsChecked = !_sortAsc;
    }

    private void OnMediaDeleted(string path)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isUnloaded) return;
            RemovePhotosFromCurrent(new[] { path });
        });
    }

    private void RemovePhotosFromCurrent(IEnumerable<string> paths)
    {
        var set = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        if (set.Count == 0) return;

        int removed = _rawPhotos.RemoveAll(c => set.Contains(c.AbsolutePath));
        if (removed == 0) return;

        foreach (var p in set)
            ThumbLoader.Instance.Invalidate(p);

        if (_granularity is not ("year" or "month" or "day"))
        {
            for (int i = AlbumPhotos.Count - 1; i >= 0; i--)
            {
                if (set.Contains(AlbumPhotos[i].AbsolutePath))
                    AlbumPhotos.RemoveAt(i);
            }
            _displayedFlat.RemoveAll(c => set.Contains(c.AbsolutePath));
            EmptyPhotoText.Visibility = _rawPhotos.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateCountText();
            return;
        }

        var sv = FindDescendant<ScrollViewer>(PhotoGrid);
        double savedOffset = sv?.VerticalOffset ?? 0;
        RebuildPhotoView(savedOffset > 0 ? savedOffset : null);
    }

    private async Task LoadAsync()
    {
        if (Session is null) return;
        try
        {
            var r = await Session.Client.ListAlbumsAsync();
            Albums.Clear();
            foreach (var a in r?.Children ?? new()) Albums.Add(a);
        }
        catch (Exception ex)
        {
            Log.Write("Albums", ex.Message);
        }
    }

    private async void NewAlbum_Click(object sender, RoutedEventArgs e)
    {
        if (Session is null) return;
        var box = new TextBox { PlaceholderText = "输入相册名称" };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "新建相册",
            Content = box,
            PrimaryButtonText = "创建",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var name = box.Text.Trim();
        if (name.Length == 0) return;
        try
        {
            await Session.Client.CreateAlbumAsync(name, 0, null);
            await LoadAsync();
        }
        catch (Exception ex)
        {
            await Info("新建失败", ex.Message);
        }
    }

    private async void DeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        if (Session is null) return;
        var sel = AlbumGrid.SelectedItems.OfType<AlbumEntry>().ToList();
        if (sel.Count == 0) return;
        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "确认删除相册",
            Content = $"将删除 {sel.Count} 个相册（{(sel.Count == 1 ? sel[0].DisplayName : "多项")}）。相册内的文件不会被删除。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            await Session.Client.DeleteAlbumsAsync(
                sel.Where(a => !a.IsFolder).Select(a => a.AlbumId).ToList(),
                sel.Where(a => a.IsFolder).Select(a => a.AlbumId).ToList());
            await LoadAsync();
        }
        catch (Exception ex)
        {
            await Info("删除失败", ex.Message);
        }
    }

    private void AlbumGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => DeleteButton.IsEnabled = AlbumGrid.SelectedItems.Count > 0;

    /// <summary>单击相册 → 进入相册内容（图片网格），点照片才开查看器。</summary>
    private async void AlbumGrid_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not AlbumEntry entry || Session is null) return;
        await OpenAlbumAsync(entry);
    }

    private async Task OpenAlbumAsync(AlbumEntry entry, double? restoreScrollOffset = null)
    {
        if (Session is null) return;
        var seq = Interlocked.Increment(ref _albumLoadSeq);
        _current = entry;
        AlbumGrid.Visibility = Visibility.Collapsed;
        NewAlbumButton.Visibility = Visibility.Collapsed;
        DeleteButton.Visibility = Visibility.Collapsed;
        AlbumContent.Visibility = Visibility.Visible;
        AlbumTitle.Text = entry.DisplayName;
        AlbumCountText.Text = "";
        EmptyPhotoText.Visibility = Visibility.Collapsed;
        PhotoGrid.ItemsSource = null;
        GroupedPhotos.Source = null;
        _groups.Clear();
        _rawPhotos.Clear();
        _displayedFlat.Clear();
        AlbumPhotos.Clear();
        SyncToolbarState();
        SaveState();
        ContentRing.IsActive = true;
        try
        {
            var photos = await Session.Client.ListAlbumPhotosAsync(entry.Path);
            if (_isUnloaded || _albumLoadSeq != seq || _current?.AlbumId != entry.AlbumId) return;
            var list = (photos?.Children ?? new()).Where(c => !c.IsFolder).ToList();
            _rawPhotos.Clear();
            _rawPhotos.AddRange(list);
            RebuildPhotoView(restoreScrollOffset);
        }
        catch (Exception ex)
        {
            if (_isUnloaded || _albumLoadSeq != seq) return;
            Log.Write("Albums.Content", ex.Message);
            await Info("打开相册失败", ex.Message);
        }
        finally
        {
            if (_albumLoadSeq == seq)
                ContentRing.IsActive = false;
        }
    }

    private List<FileEntry> SortPhotos(IEnumerable<FileEntry> source)
    {
        IEnumerable<FileEntry> sorted = _sortBy switch
        {
            "size" => _sortAsc
                ? source.OrderBy(c => c.Size).ThenByDescending(c => c.UpdateTimestamp)
                : source.OrderByDescending(c => c.Size).ThenByDescending(c => c.UpdateTimestamp),
            _ => _sortAsc
                ? source.OrderBy(c => c.UpdateTimestamp).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                : source.OrderByDescending(c => c.UpdateTimestamp).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
        };
        return sorted.ToList();
    }

    private void RebuildPhotoView(double? restoreScrollOffset = null)
    {
        if (_isUnloaded) return;

        bool isGrouped = _granularity is "year" or "month" or "day";
        if (isGrouped)
        {
            var grouped = _rawPhotos.GroupBy(c =>
            {
                var d = DateTimeOffset.FromUnixTimeMilliseconds(Math.Max(0, c.UpdateTimestamp)).LocalDateTime;
                return _granularity switch
                {
                    "year" => $"{d:yyyy年}",
                    "day" => $"{d:yyyy年M月d日}",
                    _ => $"{d:yyyy年M月}"
                };
            });

            var orderedGroups = (_sortBy == "time" && _sortAsc)
                ? grouped.OrderBy(g => g.Min(c => c.UpdateTimestamp))
                : grouped.OrderByDescending(g => g.Max(c => c.UpdateTimestamp));

            _groups = orderedGroups.Select(g =>
            {
                var vm = new PhotoGroupVM { Label = g.Key };
                vm.AddRange(SortPhotos(g));
                return vm;
            }).ToList();

            _displayedFlat = _groups.SelectMany(g => g).ToList();
            AlbumPhotos.Clear();
            PhotoGrid.ItemsSource = null;
            GroupedPhotos.Source = _groups;
            PhotoGrid.ItemsSource = GroupedPhotos.View;
        }
        else
        {
            _groups.Clear();
            GroupedPhotos.Source = null;
            var sorted = SortPhotos(_rawPhotos);
            _displayedFlat = sorted;
            PhotoGrid.ItemsSource = null;
            AlbumPhotos.Clear();
            foreach (var p in sorted) AlbumPhotos.Add(p);
            PhotoGrid.ItemsSource = AlbumPhotos;
        }

        EmptyPhotoText.Visibility = _rawPhotos.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateCountText();

        if (restoreScrollOffset is > 0)
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (!_isUnloaded)
                    FindDescendant<ScrollViewer>(PhotoGrid)?.ChangeView(null, restoreScrollOffset.Value, null, true);
            });
        }
    }

    private void UpdateCountText()
    {
        if (_current is null)
        {
            AlbumCountText.Text = "";
            return;
        }
        int total = _rawPhotos.Count;
        int sel = PhotoGrid.SelectedItems.Count;
        AlbumCountText.Text = sel > 0 ? $"{total} 项 · 已选 {sel} 项" : $"{total} 项";
    }

    private void Granularity_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton tb) return;
        var tag = (string)tb.Tag;
        _granularity = (_granularity == tag) ? "none" : tag;
        SyncToolbarState();
        SaveState();
        RebuildPhotoView();
    }

    private void SortItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleMenuFlyoutItem mi) return;
        _sortBy = (string)mi.Tag;
        SyncToolbarState();
        SaveState();
        RebuildPhotoView();
    }

    private void SortDirItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleMenuFlyoutItem mi) return;
        _sortAsc = (string)mi.Tag == "asc";
        SyncToolbarState();
        SaveState();
        RebuildPhotoView();
    }

    private void SelectAll_Click(object? sender, RoutedEventArgs? e)
    {
        if (_current is null || _displayedFlat.Count == 0) return;
        if (PhotoGrid.SelectedItems.Count >= _displayedFlat.Count)
            PhotoGrid.SelectedItems.Clear();
        else
            PhotoGrid.SelectAll();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null || Session is null) return;
        var sv = FindDescendant<ScrollViewer>(PhotoGrid);
        var offset = sv?.VerticalOffset;
        await OpenAlbumAsync(_current, offset is > 0 ? offset : null);
    }

    private void PhotoGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => UpdateCountText();

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        Interlocked.Increment(ref _albumLoadSeq);
        ContentRing.IsActive = false;
        AlbumContent.Visibility = Visibility.Collapsed;
        EmptyPhotoText.Visibility = Visibility.Collapsed;
        PhotoGrid.ItemsSource = null;
        GroupedPhotos.Source = null;
        _groups.Clear();
        _rawPhotos.Clear();
        _displayedFlat.Clear();
        AlbumPhotos.Clear();
        AlbumGrid.Visibility = Visibility.Visible;
        NewAlbumButton.Visibility = Visibility.Visible;
        DeleteButton.Visibility = Visibility.Visible;
        _current = null;
        AppState.AlbumsState.SelectedAlbumId = null;
        AppState.AlbumsState.SelectedAlbumName = null;
        AppState.AlbumsState.ScrollOffset = 0;
    }

    /// <summary>点照片/视频 → 查看器（预览条懒加载前后媒体）；Ctrl/Shift 多选时不打开。</summary>
    private async void PhotoGrid_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not FileEntry entry || Session is null) return;
        var ctrl = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        var shift = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        if (ctrl || shift) return;

        var mediaList = _displayedFlat.Where(c => FileIcons.IsMedia(c.Name)).ToList();
        if (!mediaList.Any(m => m.AbsolutePath == entry.AbsolutePath))
            mediaList.Add(entry);
        await MediaViewerWindow.LaunchAsync(Session, mediaList, entry);
    }

    /// <summary>相册内容右键 = 文件页同款菜单（含多选批量操作与移动/复制到相册）。</summary>
    private void PhotoGrid_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (Session is null) return;
        var entry = EntryFrom(e.OriginalSource);
        if (entry is null) return;

        var selected = PhotoGrid.SelectedItems.OfType<FileEntry>().ToList();
        if (!selected.Any(x => string.Equals(x.AbsolutePath, entry.AbsolutePath, StringComparison.OrdinalIgnoreCase)))
        {
            PhotoGrid.SelectedItems.Clear();
            PhotoGrid.SelectedItems.Add(entry);
            selected = new List<FileEntry> { entry };
        }

        var menu = FileMenu.Build(
            entry,
            Session,
            this,
            onChanged: () =>
            {
                if (_current is not null) _ = OpenAlbumAsync(_current);
            },
            enableAlbumMove: true,
            currentAlbumPath: _current?.Path,
            selectedEntries: selected,
            onMoved: (movedEntries, targetAlbumPath) =>
            {
                if (_isUnloaded) return;
                if (_current is not null && PathsEqual(targetAlbumPath, _current.Path))
                    return;
                RemovePhotosFromCurrent(movedEntries.Select(m => m.AbsolutePath));
            });
        menu.ShowAt((FrameworkElement)sender, e.GetPosition((FrameworkElement)sender));
    }

    private static bool PathsEqual(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        return string.Equals(
            a.Replace('\\', '/').TrimEnd('/'),
            b.Replace('\\', '/').TrimEnd('/'),
            StringComparison.OrdinalIgnoreCase);
    }

    private FileEntry? EntryFrom(object? originalSource)
    {
        var fe = originalSource as FrameworkElement;
        while (fe is not null && fe.DataContext is not FileEntry)
            fe = fe.Parent as FrameworkElement ?? (fe as ContentPresenter)?.Content as FrameworkElement;
        return fe?.DataContext as FileEntry;
    }

    // ---------- 相册内容缩略图 ----------

    private static bool IsVideoName(string name) =>
        Path.GetExtension(name).ToLowerInvariant() is ".mp4" or ".mkv" or ".mov" or ".avi" or ".webm" or ".3gp" or ".m4v";

    private void PhotoGrid_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        var root = FindDescendant<Grid>(args.ItemContainer);
        if (root is null) return;
        var img = FindDescendant<Image>(root);
        var badge = FindDescendant<FontIcon>(root);
        if (img is null) return;

        if (args.InRecycleQueue || args.Item is not FileEntry entry || Session is null)
        {
            img.Tag = null;
            img.Source = null;
            if (badge is not null) badge.Visibility = Visibility.Collapsed;
            return;
        }

        bool isVideo = IsVideoName(entry.Name);
        if (badge is not null) badge.Visibility = isVideo ? Visibility.Visible : Visibility.Collapsed;
        if (isVideo || !FileIcons.IsImage(entry.Name))
        {
            img.Tag = null;
            img.Source = null;
            return;
        }
        LoadPhotoThumb(img, entry);
    }

    private async void LoadPhotoThumb(Image img, FileEntry entry)
    {
        if (img.Tag as string == entry.AbsolutePath && img.Source is not null) return;
        var baseUrl = Session!.Client.BaseUrl;
        img.Tag = entry.AbsolutePath;
        img.Source = null;
        try
        {
            await _thumbGate.WaitAsync();
            if (_isUnloaded || img.Tag as string != entry.AbsolutePath) return;
            var stream = await ThumbLoader.Instance.GetAsync(baseUrl, entry.AbsolutePath, entry.UpdateTimestamp, CancellationToken.None);
            if (_isUnloaded || stream is null || img.Tag as string != entry.AbsolutePath) return;
            var bmp = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage { DecodePixelWidth = 300 };
            await bmp.SetSourceAsync(stream);
            if (!_isUnloaded && img.Tag as string == entry.AbsolutePath) img.Source = bmp;
        }
        catch (Exception ex) { Log.Write("Albums.Thumb", $"{entry.Name}: {ex.Message}"); }
        finally { _thumbGate.Release(); }
    }

    /// <summary>相册封面缩略图：跳过视频取第一张图片。</summary>
    private void AlbumGrid_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is not AlbumEntry album || Session is null) return;
        var root = FindDescendant<Grid>(args.ItemContainer);
        var img = FindDescendant<Image>(args.ItemContainer);
        if (root is null || img is null) return;
        var badge = root.Children.OfType<FontIcon>().FirstOrDefault();
        _ = LoadCoverAsync(img, album);
    }

    private async Task LoadCoverAsync(Image img, AlbumEntry album)
    {
        if (Session is null) return;
        img.Tag = album.AlbumId;
        try
        {
            var photos = await Session.Client.ListAlbumPhotosAsync(album.Path);
            var first = (photos?.Children ?? new()).Where(c => !c.IsFolder && FileIcons.IsImage(c.Name)).FirstOrDefault();
            if (first is null || img.Tag as string != album.AlbumId) return;
            var stream = await ThumbLoader.Instance.GetAsync(
                Session.Client.BaseUrl, first.AbsolutePath, first.UpdateTimestamp, CancellationToken.None);
            if (stream is null || img.Tag as string != album.AlbumId) return;
            var bmp = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage { DecodePixelWidth = 300 };
            await bmp.SetSourceAsync(stream);
            if (img.Tag as string == album.AlbumId) img.Source = bmp;
            // 图片加载成功后隐藏徽标
            if (img.Parent is Grid g)
                foreach (var c in g.Children.OfType<FontIcon>()) c.Visibility = Visibility.Collapsed;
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

    private void AlbumGrid_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        var entry = AlbumEntryFrom(e.OriginalSource);
        if (entry is null) return;
        var menu = new Microsoft.UI.Xaml.Controls.MenuFlyout();
        var open = new Microsoft.UI.Xaml.Controls.MenuFlyoutItem { Text = "查看照片" };
        open.Click += async (_, _) =>
        {
            if (Session is null) return;
            var photos = await Session.Client.ListAlbumPhotosAsync(entry.Path);
            var list = (photos?.Children ?? new()).Where(c => !c.IsFolder).ToList();
            if (list.Count == 0) { await Info("空相册", "这个相册里没有照片"); return; }
            await MediaViewerWindow.LaunchAsync(Session, list, list[0]);
        };
        menu.Items.Add(open);
        var rename = new Microsoft.UI.Xaml.Controls.MenuFlyoutItem { Text = "重命名" };
        rename.Click += async (_, _) =>
        {
            if (Session is null) return;
            var box = new TextBox { Text = entry.DisplayName };
            var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "重命名相册", Content = box, PrimaryButtonText = "确定", CloseButtonText = "取消" };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            var name = box.Text.Trim();
            if (name.Length == 0 || name == entry.DisplayName) return;
            try
            {
                await Session.Client.RenameAlbumAsync(entry.AlbumId, name, entry.IsFolder);
                await LoadAsync();
            }
            catch (Exception ex) { await Info("重命名失败", ex.Message); }
        };
        menu.Items.Add(rename);
        var del = new Microsoft.UI.Xaml.Controls.MenuFlyoutItem { Text = "删除相册" };
        del.Click += async (_, _) =>
        {
            if (Session is null) return;
            var confirm = new ContentDialog { XamlRoot = XamlRoot, Title = "删除相册", Content = $"删除「{entry.DisplayName}」？相册内的文件不会被删除。", PrimaryButtonText = "删除", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
            try
            {
                await Session.Client.DeleteAlbumsAsync(
                    entry.IsFolder ? new List<string>() : new List<string> { entry.AlbumId },
                    entry.IsFolder ? new List<string> { entry.AlbumId } : new List<string>());
                await LoadAsync();
            }
            catch (Exception ex) { await Info("删除失败", ex.Message); }
        };
        menu.Items.Add(del);
        menu.ShowAt((FrameworkElement)sender, e.GetPosition((FrameworkElement)sender));
    }

    private AlbumEntry? AlbumEntryFrom(object? originalSource)
    {
        var fe = originalSource as FrameworkElement;
        while (fe is not null && fe.DataContext is not AlbumEntry)
            fe = fe.Parent as FrameworkElement ?? (fe as ContentPresenter)?.Content as FrameworkElement;
        return fe?.DataContext as AlbumEntry;
    }

    private async Task Info(string title, string msg)
        => await new ContentDialog { XamlRoot = XamlRoot, Title = title, Content = msg, CloseButtonText = "好" }.ShowAsync();
}
