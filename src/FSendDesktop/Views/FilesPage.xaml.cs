using System.Collections.ObjectModel;
using System.IO;
using FSendDesktop.Infrastructure;
using FSendDesktop.Models;
using FSendDesktop.Services;
using FSendDesktop.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using Windows.System;

namespace FSendDesktop.Views;

public sealed partial class FilesPage : Page
{
    public ObservableCollection<FileItemVM> Items { get; } = new();
    public ObservableCollection<SideEntryVM> Locations { get; } = new();
    public ObservableCollection<SideEntryVM> Categories { get; } = new();
    public ObservableCollection<CrumbVM> Breadcrumbs { get; } = new();

    private string _currentPath = "";
    private string _rootTitle = "内部存储";
    private string? _category;          // null = 位置模式
    private bool _gridView = true;
    private string _sortBy = "name";
    private bool _sortAsc = true;
    private CancellationTokenSource? _loadCts;
    private long _loadSeq;
    private bool _disposed;
    private bool _suppressNavSelection;
    private bool _restoringScroll;
    private bool _sidePaneOpen = true;
    private const double SideAutoCollapseWidth = 860.0;
    private List<FileItemVM>? _searchResults;
    private readonly SemaphoreSlim _thumbGate = new(4);

    private MainWindow? Owner => WindowHelper.FindOwnerWindow(this);
    private DeviceSession? Session => Owner?.Session;

    public FilesPage()
    {
        InitializeComponent();
        GridGrid.ItemsSource = Items;
        ListGrid.ItemsSource = Items;
        LocationList.ItemsSource = Locations;
        CategoryList.ItemsSource = Categories;
        BreadcrumbBar.ItemsSource = Breadcrumbs;

        // 恢复轻量视图与排序偏好
        var st = AppState.FilesState;
        _gridView = st.GridView;
        _sortBy = st.SortBy;
        _sortAsc = st.SortAsc;
        ViewToggle.IsChecked = !_gridView;
        GridGrid.Visibility = _gridView ? Visibility.Visible : Visibility.Collapsed;
        ListGrid.Visibility = _gridView ? Visibility.Collapsed : Visibility.Visible;
        ViewIcon.Glyph = _gridView ? "\uF0E2" : "\uE8FD";
        SyncSortMenu();

        AddAccelerators();
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        _disposed = false;
        MediaViewerWindow.MediaDeleted -= OnMediaDeleted;
        MediaViewerWindow.MediaDeleted += OnMediaDeleted;
        UpdateSidePaneByWidth(ActualWidth);
        await InitializeAsync();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        _disposed = true;
        Interlocked.Increment(ref _loadSeq);
        CancelActiveLoad();
        MediaViewerWindow.MediaDeleted -= OnMediaDeleted;
        var sv = FindScrollViewer(_gridView ? (DependencyObject)GridGrid : ListGrid);
        if (sv is not null) AppState.FilesState.ScrollOffset = sv.VerticalOffset;
        Items.Clear();
        Locations.Clear();
        Categories.Clear();
        Breadcrumbs.Clear();
    }

    private void OnMediaDeleted(string path)
    {
        if (_disposed || string.IsNullOrEmpty(path)) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed) return;
            ThumbLoader.Instance.Invalidate(path);
            var vm = Items.FirstOrDefault(v => string.Equals(v.Entry.AbsolutePath, path, StringComparison.Ordinal));
            if (vm is not null)
            {
                Items.Remove(vm);
                EmptyText.Visibility = Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                UpdateCommands();
            }
        });
    }

    /// <summary>快捷键（对齐官方：Ctrl+A 全选 / Ctrl+D 下载 / Delete 删除 / V 切视图 / Esc 上一级）。</summary>
    private void AddAccelerators()
    {
        void Add(VirtualKey k, Action a, bool ctrl = false)
        {
            var acc = new KeyboardAccelerator { Key = k, Modifiers = ctrl ? VirtualKeyModifiers.Control : VirtualKeyModifiers.None };
            acc.Invoked += (_, args) =>
            {
                if (FocusManager.GetFocusedElement(XamlRoot) is TextBox) return;
                args.Handled = true;
                a();
            };
            KeyboardAccelerators.Add(acc);
        }
        Add(VirtualKey.A, () => SelectAll_Click(null, null), ctrl: true);
        Add(VirtualKey.D, () => DownloadSelected_Click(null, null), ctrl: true);
        Add(VirtualKey.C, () => CopySelected_Click(null, null), ctrl: true);
        Add(VirtualKey.X, () => CutSelected_Click(null, null), ctrl: true);
        Add(VirtualKey.V, () => Paste_Click(null, null), ctrl: true);
        Add(VirtualKey.N, () => NewFolder_Click(null, null), ctrl: true);
        Add(VirtualKey.Delete, () => DeleteSelected_Click(null, null));
        Add(VirtualKey.V, () => ViewToggle_Click(null, null));
        Add(VirtualKey.Escape, () => Up_Click(null, null));
    }

    private async Task InitializeAsync()
    {
        if (Session is null)
        {
            ShowEmpty("先在「连接」页选择设备");
            NewFolderButton.IsEnabled = false;
            return;
        }
        Locations.Clear();
        Categories.Clear();
        try
        {
            var loc = await Session.Client.GetCustomLocationAsync();
            Log.Write("FilesPage.Init", $"locations={loc?.CustomLocationList.Count ?? -1} root={loc?.RootLocation?.Path}");
            if (loc?.RootLocation is { } root)
                Locations.Add(new SideEntryVM { Title = root.Name, Glyph = "\uED25", Path = root.Path });
            if (loc?.CustomLocationList is { } custom)
                foreach (var c in custom.Where(c => !c.IsAlbum))
                    Locations.Add(new SideEntryVM { Title = c.Name, Glyph = "\uE8B7", Path = c.Path });

            Categories.Add(new SideEntryVM { Title = "全部图片", Glyph = "\uEB9F", Category = "all_photo" });
            Categories.Add(new SideEntryVM { Title = "全部视频", Glyph = "\uE714", Category = "all_video" });
            Categories.Add(new SideEntryVM { Title = "音乐", Glyph = "\uE8D6", Category = "music" });
            Categories.Add(new SideEntryVM { Title = "文档", Glyph = "\uE8A5", Category = "document" });
            Categories.Add(new SideEntryVM { Title = "压缩包", Glyph = "\uE8B4", Category = "zip" });
            Categories.Add(new SideEntryVM { Title = "安装包", Glyph = "\uE95A", Category = "apk" });
            Categories.Add(new SideEntryVM { Title = "应用程序", Glyph = "\uE71D", Category = "application" });

            var st = AppState.FilesState;
            if (st.Category is { Length: > 0 } savedCat)
            {
                _suppressNavSelection = true;
                try
                {
                    var catVm = Categories.FirstOrDefault(c => c.Category == savedCat);
                    if (catVm is not null) CategoryList.SelectedItem = catVm;
                    _category = savedCat;
                    _rootTitle = st.RootTitle;
                }
                finally { _suppressNavSelection = false; }
                PathToBreadcrumbs(null);
                _restoringScroll = st.ScrollOffset > 0;
                await LoadAsync();
            }
            else if (!string.IsNullOrEmpty(st.CurrentPath))
            {
                _suppressNavSelection = true;
                try
                {
                    _currentPath = st.CurrentPath;
                    _rootTitle = st.RootTitle;
                    _category = null;
                    if (!string.IsNullOrEmpty(st.SelectedLocationPath))
                    {
                        var locVm = Locations.FirstOrDefault(l => l.Path == st.SelectedLocationPath);
                        if (locVm is not null) LocationList.SelectedItem = locVm;
                    }
                }
                finally { _suppressNavSelection = false; }
                PathToBreadcrumbs(_currentPath);
                _restoringScroll = st.ScrollOffset > 0;
                await LoadAsync();
            }
            else if (Locations.Count > 0)
            {
                LocationList.SelectedIndex = 0;   // 触发进入内部存储
            }
        }
        catch (Exception ex)
        {
            ShowEmpty("加载位置失败：" + ex.Message);
        }
    }

    // ---------- 工具栏自适应：宽度不足时从右到左收起文字、保留图标；按钮本身永不隐藏 ----------

    private bool _compressing;
    private void ActionBar_SizeChanged(object sender, SizeChangedEventArgs e)
        => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, UpdateToolbarCompression);

    private void UpdateToolbarCompression()
    {
        if (_compressing) return;
        var viewport = ActionBarScroll.ViewportWidth;
        if (viewport <= 0) return;
        _compressing = true;
        try
        {
            // 延迟到布局事件外执行，UpdateLayout 后 ActualWidth 才是新鲜值；
            // 全部按钮先恢复完整状态，再按右→左顺序收文字（图标保留、按钮永不隐藏）
            TextBlock[] texts = { PasteText, CutText, CopyText, RenameText, DeleteText, DownloadText, NewFolderText, UploadText };
            foreach (var t in texts) t.Visibility = Visibility.Visible;
            ActionBarPanel.UpdateLayout();

            foreach (var t in texts)
            {
                if (ActionBarPanel.ActualWidth <= viewport + 1) return;
                t.Visibility = Visibility.Collapsed;   // 只收文字，图标保留
                ActionBarPanel.UpdateLayout();
            }
            // 全部收起仍放不下 → 交给横向滚动，绝不隐藏按钮
        }
        finally { _compressing = false; }
    }

    // ---------- 侧栏收起/展开与窄宽自适应 ----------

    private void SideToggle_Click(object sender, RoutedEventArgs e)
    {
        var next = !_sidePaneOpen;
        // 若切回与当前宽度自动态一致，解除手动锁定恢复自动响应；否则锁定用户偏好
        bool autoOpen = ActualWidth <= 0 || ActualWidth >= SideAutoCollapseWidth;
        AppState.FilesState.IsSidePaneOpen = (next == autoOpen) ? null : next;
        ApplySidePaneState(next);
    }

    private void Page_SizeChanged(object sender, SizeChangedEventArgs e)
        => UpdateSidePaneByWidth(e.NewSize.Width);

    private void UpdateSidePaneByWidth(double pageWidth)
    {
        if (pageWidth <= 0) return;
        bool shouldOpen;
        if (AppState.FilesState.IsSidePaneOpen is { } locked)
        {
            if (locked && pageWidth >= SideAutoCollapseWidth)
                AppState.FilesState.IsSidePaneOpen = null;
            shouldOpen = locked;
        }
        else
        {
            shouldOpen = pageWidth >= SideAutoCollapseWidth;
        }
        ApplySidePaneState(shouldOpen);
    }

    private void ApplySidePaneState(bool open)
    {
        _sidePaneOpen = open;
        SidePane.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        SideColumn.Width = open ? new GridLength(212) : new GridLength(0);
        RootGrid.ColumnSpacing = open ? 16 : 0;
        SideToggleIcon.Glyph = open ? "\uE89F" : "\uE8A0";
        ToolTipService.SetToolTip(SideToggleButton, open ? "收起侧栏" : "展开侧栏");
    }

    private void SaveNavState()
    {
        var st = AppState.FilesState;
        st.CurrentPath = _currentPath;
        st.RootTitle = _rootTitle;
        st.Category = _category;
        st.SelectedLocationPath = (LocationList.SelectedItem as SideEntryVM)?.Path;
        st.GridView = _gridView;
        st.SortBy = _sortBy;
        st.SortAsc = _sortAsc;
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject? root)
    {
        if (root is null) return null;
        if (root is ScrollViewer sv) return sv;
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var found = FindScrollViewer(VisualTreeHelper.GetChild(root, i));
            if (found is not null) return found;
        }
        return null;
    }

    // ---------- 导航与加载 ----------

    private async void LocationList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressNavSelection || LocationList.SelectedItem is not SideEntryVM item) return;
        _suppressNavSelection = true;
        try { CategoryList.SelectedIndex = -1; } finally { _suppressNavSelection = false; }
        _category = null;
        _searchResults = null;
        _rootTitle = item.Title;
        AppState.FilesState.ScrollOffset = 0;
        await NavigateAsync(item.Path ?? "/");
    }

    private async void CategoryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressNavSelection || CategoryList.SelectedItem is not SideEntryVM item) return;
        _suppressNavSelection = true;
        try { LocationList.SelectedIndex = -1; } finally { _suppressNavSelection = false; }
        _category = item.Category;
        _searchResults = null;
        _rootTitle = item.Title;
        AppState.FilesState.ScrollOffset = 0;
        SaveNavState();
        PathToBreadcrumbs(null);
        await LoadAsync();
    }

    private async Task NavigateAsync(string path)
    {
        _currentPath = path;
        AppState.FilesState.ScrollOffset = 0;
        SaveNavState();
        PathToBreadcrumbs(path);
        await LoadAsync();
    }

    private void PathToBreadcrumbs(string? path)
    {
        Breadcrumbs.Clear();
        if (_category is not null || _searchResults is not null)
        {
            Breadcrumbs.Add(new CrumbVM { Title = _rootTitle, Path = null });
            return;
        }
        Breadcrumbs.Add(new CrumbVM { Title = _rootTitle, Path = locationRootPath() });
        if (string.IsNullOrEmpty(path)) return;
        var parts = path.TrimEnd('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        // 第一段是存储根（/storage/emulated/0），已在 root crumb 里
        var acc = "/storage/emulated/0";
        for (int i = 3; i < parts.Length; i++)
        {
            acc += "/" + parts[i];
            Breadcrumbs.Add(new CrumbVM { Title = parts[i], Path = acc });
        }
    }

    private string locationRootPath() =>
        (LocationList.SelectedItem as SideEntryVM)?.Path ?? "/storage/emulated/0";

    private async void Crumb_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.DataContext is not CrumbVM crumb) return;
        if (crumb.Path is null) return;
        LocationList.SelectedIndex = -1;
        CategoryList.SelectedIndex = -1;
        _category = null;
        _searchResults = null;
        await NavigateAsync(crumb.Path);
    }

    private void CancelActiveLoad()
    {
        var old = Interlocked.Exchange(ref _loadCts, null);
        if (old is not null)
        {
            try { old.Cancel(); } catch { }
            old.Dispose();
        }
    }

    private async Task LoadAsync()
    {
        var seq = Interlocked.Increment(ref _loadSeq);
        var cts = new CancellationTokenSource();
        var old = Interlocked.Exchange(ref _loadCts, cts);
        if (old is not null)
        {
            try { old.Cancel(); } catch { }
            old.Dispose();
        }
        var ct = cts.Token;

        Log.Write("FilesPage.LoadAsync", $"enter seq={seq} session_null={Session is null} path={_currentPath} category={_category}");
        if (Session is null || _disposed) return;

        LoadRing.IsActive = true;
        NewFolderButton.IsEnabled = _category is null && _searchResults is null;
        try
        {
            PathResult? result = _category switch
            {
                "all_photo" => await Session.Client.ListAllPhotosAsync(ct),
                "all_video" => await Session.Client.ListAllVideosAsync(ct),
                "music" => null,
                "document" => await Session.Client.ListDocumentsAsync(ct),
                "zip" => await Session.Client.ListZipsAsync(ct),
                "apk" => await Session.Client.ListApksAsync(ct),
                "application" => await Session.Client.ListAppsAsync(ct),
                _ => _searchResults is null
                    ? await Session.Client.ListPathAsync(_currentPath.Length == 0 ? "/" : _currentPath, ct: ct)
                    : null
            };

            if (_disposed || ct.IsCancellationRequested || _loadSeq != seq) return;

            List<FileEntry> children;
            if (_category == "music")
            {
                var music = await Session.Client.ListMusicAsync(ct);
                if (_disposed || ct.IsCancellationRequested || _loadSeq != seq) return;
                children = music.Cast<FileEntry>().ToList();
            }
            else if (_searchResults is not null)
            {
                children = _searchResults.Select(v => v.Entry).ToList();
            }
            else
            {
                children = result?.Children ?? new List<FileEntry>();
                if (result?.AbsolutePath is { Length: > 0 } ap && _category is null)
                    _currentPath = ap;
            }

            ApplySort(children);
            if (_disposed || ct.IsCancellationRequested || _loadSeq != seq) return;
            FillItems(children);
        }
        catch (OperationCanceledException)
        {
            Log.Write("FilesPage.LoadAsync", $"cancelled seq={seq}");
        }
        catch (Exception ex)
        {
            if (_disposed || ct.IsCancellationRequested || _loadSeq != seq) return;
            Log.Error("FilesPage.Load", "加载目录失败", ex);
            ShowEmpty("加载失败：" + ex.Message);
        }
        finally
        {
            if (_loadSeq == seq)
                LoadRing.IsActive = false;
        }
    }

    /// <summary>官方排序语义：名称/大小/类型/修改日期 × 升序/降序，文件夹永远在前。</summary>
    private void ApplySort(List<FileEntry> children)
    {
        IEnumerable<FileEntry> q = _sortBy switch
        {
            "time" => _sortAsc
                ? children.OrderBy(c => c.UpdateTimestamp)
                : children.OrderByDescending(c => c.UpdateTimestamp),
            "size" => _sortAsc
                ? children.OrderBy(c => c.IsFolder ? -1 : c.Size)
                : children.OrderByDescending(c => c.IsFolder ? long.MaxValue : c.Size),
            "type" => _sortAsc
                ? children.OrderBy(c => Path.GetExtension(c.Name).ToLowerInvariant())
                : children.OrderByDescending(c => Path.GetExtension(c.Name).ToLowerInvariant()),
            _ => _sortAsc
                ? children.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                : children.OrderByDescending(c => c.Name, StringComparer.OrdinalIgnoreCase)
        };
        var sorted = q.ToList();
        var folders = sorted.Where(c => c.IsFolder).ToList();
        var files = sorted.Where(c => !c.IsFolder).ToList();
        children.Clear();
        children.AddRange(folders);
        children.AddRange(files);
    }

    private void SyncSortMenu()
    {
        void Check(string tag, bool on)
        {
            foreach (var item in SortMenuLive.Items.OfType<ToggleMenuFlyoutItem>())
                if ((string?)item.Tag == tag) item.IsChecked = on;
        }
        Check("name", _sortBy == "name"); Check("size", _sortBy == "size");
        Check("type", _sortBy == "type"); Check("time", _sortBy == "time");
        Check("asc", _sortAsc); Check("desc", !_sortAsc);
    }

    private void FillItems(List<FileEntry> children)
    {
        Items.Clear();
        foreach (var c in children) Items.Add(new FileItemVM(c));
        Log.Write("FilesPage.Fill", $"path={_currentPath} category={_category} items={Items.Count}");
        EmptyText.Visibility = Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = "这里什么都没有";
        SaveNavState();
        UpdateCommands();
        if (_restoringScroll)
        {
            _restoringScroll = false;
            var targetOffset = AppState.FilesState.ScrollOffset;
            if (targetOffset > 0)
            {
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    if (_disposed) return;
                    FindScrollViewer(_gridView ? (DependencyObject)GridGrid : ListGrid)
                        ?.ChangeView(null, targetOffset, null, true);
                });
            }
        }
    }

    private void ShowEmpty(string text)
    {
        Items.Clear();
        EmptyText.Visibility = Visibility.Visible;
        EmptyText.Text = text;
    }

    // ---------- 工具栏事件 ----------

    private async void Up_Click(object? sender, RoutedEventArgs? e)
    {
        if (_category is not null || _searchResults is not null)
        {
            _category = null;
            _searchResults = null;
            CategoryList.SelectedIndex = -1;
            if (Locations.Count > 0) { LocationList.SelectedIndex = 0; return; }
        }
        if (_currentPath.Length <= 1) return;
        var parent = _currentPath.TrimEnd('/');
        var idx = parent.LastIndexOf('/');
        if (idx <= 0) parent = "/";
        else parent = parent[..idx];
        await NavigateAsync(parent);
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadAsync();

    private void SelectAll_Click(object? sender, RoutedEventArgs? e)
    {
        var view = _gridView ? (Control)GridGrid : ListGrid;
        if (view is GridView gv) { if (gv.SelectedItems.Count == Items.Count) gv.SelectedItems.Clear(); else gv.SelectAll(); }
        if (view is ListView lv) { if (lv.SelectedItems.Count == Items.Count) lv.SelectedItems.Clear(); else lv.SelectAll(); }
    }

    private void ViewToggle_Click(object? sender, RoutedEventArgs? e)
    {
        // 按钮状态：未按下=网格，按下=列表
        _gridView = ViewToggle.IsChecked != true;
        GridGrid.Visibility = _gridView ? Visibility.Visible : Visibility.Collapsed;
        ListGrid.Visibility = _gridView ? Visibility.Collapsed : Visibility.Visible;
        ViewIcon.Glyph = _gridView ? "\uF0E2" : "\uE8FD";
        SaveNavState();
        UpdateCommands();
    }

    private void SortItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleMenuFlyoutItem mi) return;
        _sortBy = (string)mi.Tag;
        SyncSortMenu();
        SaveNavState();
        _ = LoadAsync();
    }

    private void SortDirItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleMenuFlyoutItem mi) return;
        _sortAsc = (string)mi.Tag == "asc";
        SyncSortMenu();
        SaveNavState();
        _ = LoadAsync();
    }

    private async void SearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var kw = args.QueryText.Trim();
        SearchPage.PendingKeyword = kw;
        if (Owner is { } w) w.NavigateTo("search");
        await Task.CompletedTask;
    }

    // ---------- 选择与命令 ----------

    private void Grid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateCommands();

    private List<FileEntry> SelectedEntries()
    {
        var view = _gridView ? (Control)GridGrid : ListGrid;
        IEnumerable<object> sel = view is GridView gv ? gv.SelectedItems : (view as ListView)!.SelectedItems;
        return sel.OfType<FileItemVM>().Select(v => v.Entry).ToList();
    }

    private FileEntry? EntryFrom(object? originalSource)
    {
        var fe = originalSource as FrameworkElement;
        while (fe is not null && fe.DataContext is not FileItemVM)
            fe = fe.Parent as FrameworkElement ?? (fe as ContentPresenter)?.Content as FrameworkElement;
        return (fe?.DataContext as FileItemVM)?.Entry;
    }

    /// <summary>双击：文件夹进入；媒体（图片/视频/音频）进查看器；其他文件直接下载。</summary>
    private async void Grid_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        var entry = EntryFrom(e.OriginalSource);
        if (entry is null) return;
        if (entry.IsFolder)
        {
            _category = null;
            _searchResults = null;
            CategoryList.SelectedIndex = -1;
            LocationList.SelectedIndex = -1;
            await NavigateAsync(entry.AbsolutePath);
            return;
        }
        if (FileIcons.IsMedia(entry.Name) && Session is not null)
        {
            var mediaList = Items.Where(v => FileIcons.IsMedia(v.Entry.Name) && !v.Entry.IsFolder)
                                 .Select(v => v.Entry).ToList();
            await MediaViewerWindow.LaunchAsync(Session, mediaList, entry);
            return;
        }
        await DownloadEntriesAsync(new List<FileEntry> { entry });
    }

    /// <summary>右键菜单（官方语义）：打开/下载、重命名、删除、复制、剪切。</summary>
    private void Grid_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        var entry = EntryFrom(e.OriginalSource);
        var menu = new MenuFlyout();
        if (entry is not null)
        {
            if (!EntrySelected(entry))
            {
                var view = _gridView ? (Control)GridGrid : ListGrid;
                if (view is GridView gv) gv.SelectedItems.Clear();
                if (view is ListView lv) lv.SelectedItems.Clear();
                SelectEntry(entry);
            }
            if (entry.IsFolder)
            {
                var open = new MenuFlyoutItem { Text = "打开" };
                open.Click += async (_, _) => { _category = null; _searchResults = null; LocationList.SelectedIndex = -1; CategoryList.SelectedIndex = -1; await NavigateAsync(entry.AbsolutePath); };
                menu.Items.Add(open);
            }
            else
            {
                var dl = new MenuFlyoutItem { Text = "下载" };
                dl.Click += async (_, _) => await DownloadEntriesAsync(new List<FileEntry> { entry });
                menu.Items.Add(dl);
            }
            var rn = new MenuFlyoutItem { Text = "重命名" };
            rn.Click += async (_, _) => await RenameEntryAsync(entry);
            menu.Items.Add(rn);
            var cp = new MenuFlyoutItem { Text = "复制" };
            cp.Click += (_, _) => { Owner!.ClipFiles = new List<FileEntry> { entry }; Owner.ClipIsMove = false; UpdateCommands(); };
            menu.Items.Add(cp);
            var cut = new MenuFlyoutItem { Text = "剪切" };
            cut.Click += (_, _) => { Owner!.ClipFiles = new List<FileEntry> { entry }; Owner.ClipIsMove = true; UpdateCommands(); };
            menu.Items.Add(cut);
            var del = new MenuFlyoutItem { Text = "删除" };
            del.Click += async (_, _) => await DeleteEntriesAsync(new List<FileEntry> { entry });
            menu.Items.Add(del);
        }
        else
        {
            // 空白处右键：新建文件夹 / 粘贴 / 全选
            var nf = new MenuFlyoutItem { Text = "新建文件夹" };
            nf.Click += async (_, _) => await NewFolder_ClickedAsync();
            menu.Items.Add(nf);
            var paste = new MenuFlyoutItem { Text = "粘贴", IsEnabled = Owner?.ClipFiles.Count > 0 };
            paste.Click += async (_, _) => await PasteClickedAsync();
            menu.Items.Add(paste);
            var sa = new MenuFlyoutItem { Text = "全选" };
            sa.Click += (_, _) => SelectAll_Click(null, null);
            menu.Items.Add(sa);
        }
        menu.ShowAt((FrameworkElement)sender, e.GetPosition((FrameworkElement)sender));
    }

    private bool EntrySelected(FileEntry entry)
    {
        var view = _gridView ? (Control)GridGrid : ListGrid;
        var sel = view is GridView gv ? gv.SelectedItems : (view as ListView)!.SelectedItems;
        return sel.OfType<FileItemVM>().Any(v => v.Entry.AbsolutePath == entry.AbsolutePath);
    }

    private void SelectEntry(FileEntry entry)
    {
        var vm = Items.FirstOrDefault(v => v.Entry.AbsolutePath == entry.AbsolutePath);
        if (vm is null) return;
        var view = _gridView ? (Control)GridGrid : ListGrid;
        if (view is GridView gv) gv.SelectedItems.Add(vm);
        if (view is ListView lv) lv.SelectedItems.Add(vm);
    }

    private void UpdateCommands()
    {
        var sel = SelectedEntries();
        bool any = sel.Count > 0, one = sel.Count == 1;
        DownloadButton.IsEnabled = any;
        DeleteButton.IsEnabled = any;
        RenameButton.IsEnabled = one;
        CopyButton.IsEnabled = any;
        CutButton.IsEnabled = any;
        PasteButton.IsEnabled = Owner?.ClipFiles.Count > 0 && _category is null && _searchResults is null;
        SelText.Text = any ? $"已选 {sel.Count} 项" : "";
    }

    private async Task ShowFileActionsAsync(FileItemVM vm)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = vm.Name,
            Content = $"{vm.SizeText}\n{vm.DateText}",
            PrimaryButtonText = "下载",
            SecondaryButtonText = "重命名",
            CloseButtonText = "关闭"
        };
        var r = await dialog.ShowAsync();
        if (r == ContentDialogResult.Primary)
            await DownloadEntriesAsync(new List<FileEntry> { vm.Entry });
        else if (r == ContentDialogResult.Secondary)
            await RenameEntryAsync(vm.Entry);
    }

    // ---------- 下载 ----------

    private async void DownloadSelected_Click(object? sender, RoutedEventArgs? e)
        => await DownloadEntriesAsync(SelectedEntries());

    private async Task DownloadEntriesAsync(List<FileEntry> entries)
    {
        if (Session is null || entries.Count == 0) return;
        var folder = AppSettings.DownloadFolder;
        Directory.CreateDirectory(folder);
        var cts = new CancellationTokenSource();
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "正在下载",
            Content = new StackPanel { Spacing = 10 },
            CloseButtonText = "取消"
        };
        var panel = (StackPanel)dialog.Content;
        var bar = new ProgressBar { Maximum = 100 };
        var label = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(bar);
        panel.Children.Add(label);
        dialog.Closed += (_, _) => cts.Cancel();

        var single = entries.Count == 1 && !entries[0].IsFolder ? entries[0] : null;
        if (single is null)
            bar.IsIndeterminate = true;

        // 必须在 UI 线程提前捕获 Client 与 DispatcherQueue，严禁在 Task.Run 后台线程访问 Session/XamlRoot/UI 控件
        var client = Session.Client;
        var uiQueue = DispatcherQueue;
        var task = TransferManager.Register("下载", single is not null ? single.Name : $"打包 {entries.Count} 项", single?.Size ?? 0);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long lastDone = 0;

        try
        {
            var targetPath = "";
            if (single is not null)
            {
                targetPath = TransferHelper.UniquePath(folder, single.Name);
                label.Text = $"{single.Name} · 0%";
                var remotePath = single.AbsolutePath;
                var singleName = single.Name;
                var singleSize = single.Size;
                lastDone = await Task.Run(async () =>
                {
                    await using var stream = await client.DownloadFileStreamAsync(remotePath, cts.Token).ConfigureAwait(false);
                    return await TransferHelper.SaveStreamWithTempAsync(stream, targetPath, (done, elapsed) =>
                    {
                        lastDone = done;
                        var mbps = done / 1024.0 / 1024 / Math.Max(0.5, elapsed);
                        uiQueue.TryEnqueue(() =>
                        {
                            if (singleSize > 0)
                            {
                                var pct = Math.Min(100, done * 100.0 / singleSize);
                                bar.Value = pct;
                                label.Text = $"{singleName} · {pct:0.#}% · {mbps:0.#} MB/s";
                            }
                            else
                            {
                                label.Text = $"{singleName} · 已下载 {done / 1024.0 / 1024:0.##} MB · {mbps:0.#} MB/s";
                            }
                        });
                        TransferManager.Update(task, done, elapsed, TransferState.Running);
                    }, cts.Token).ConfigureAwait(false);
                }, cts.Token);
            }
            else
            {
                label.Text = $"正在打包 {entries.Count} 项…";
                var zipName = $"文件闪传_{DateTime.Now:yyyyMMdd_HHmmss}.zip";
                targetPath = TransferHelper.UniquePath(folder, zipName);
                var paths = entries.Select(e => e.AbsolutePath).ToList();
                lastDone = await Task.Run(async () =>
                {
                    var id = await client.CreateZipDownloadAsync(paths, cts.Token).ConfigureAwait(false);
                    await using var stream = await client.DownloadZipStreamAsync(id, cts.Token).ConfigureAwait(false);
                    return await TransferHelper.SaveStreamWithTempAsync(stream, targetPath, (done, elapsed) =>
                    {
                        lastDone = done;
                        var mbps = done / 1024.0 / 1024 / Math.Max(0.5, elapsed);
                        uiQueue.TryEnqueue(() =>
                        {
                            label.Text = $"打包下载 · 已下载 {done / 1024.0 / 1024:0.##} MB · {mbps:0.#} MB/s";
                        });
                        TransferManager.Update(task, done, elapsed, TransferState.Running);
                    }, cts.Token).ConfigureAwait(false);
                }, cts.Token);
            }
            HideDialog(dialog);
            task.TargetPath = targetPath;
            TransferManager.Update(task, lastDone, sw.Elapsed.TotalSeconds, TransferState.Done);
            await InfoAsync("下载完成", $"已保存到 {folder}");
        }
        catch (OperationCanceledException)
        {
            HideDialog(dialog);
            TransferManager.Update(task, lastDone, sw.Elapsed.TotalSeconds, TransferState.Cancelled);
        }
        catch (Exception ex)
        {
            HideDialog(dialog);
            var errMsg = TransferHelper.FormatError(ex);
            Log.Error("Transfer", $"FilesPage download failed [{task.Title}]", ex);
            TransferManager.Update(task, lastDone, sw.Elapsed.TotalSeconds, TransferState.Failed, errMsg);
            await InfoAsync("下载失败", errMsg);
        }
    }

    private static void HideDialog(ContentDialog d)
    {
        try { d.Hide(); } catch { }
    }

    private async Task InfoAsync(string title, string msg)
    {
        await new ContentDialog { XamlRoot = XamlRoot, Title = title, Content = msg, CloseButtonText = "好" }.ShowAsync();
    }

    internal static string UniquePath(string dir, string name)
    {
        var p = Path.Combine(dir, name);
        if (!File.Exists(p)) return p;
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (int i = 1; ; i++)
        {
            p = Path.Combine(dir, $"{stem}({i}){ext}");
            if (!File.Exists(p)) return p;
        }
    }

    // ---------- 删除 / 重命名 ----------

    private async void DeleteSelected_Click(object? sender, RoutedEventArgs? e)
    {
        var sel = SelectedEntries();
        if (sel.Count == 0) return;
        await DeleteEntriesAsync(sel);
    }

    private async Task DeleteEntriesAsync(List<FileEntry> entries)
    {
        if (Session is null || entries.Count == 0) return;
        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "确认删除",
            Content = $"将删除手机上的 {entries.Count} 项（{(entries.Count == 1 ? entries[0].Name : "多项内容")}），删除后无法恢复。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            await Session.Client.DeleteAsync(entries.Select(s => s.AbsolutePath).ToList());
            // 局部移除：全量重建会让长列表滚回开头
            foreach (var e in entries)
            {
                ThumbLoader.Instance.Invalidate(e.AbsolutePath);
                var vm = Items.FirstOrDefault(v => v.Entry.AbsolutePath == e.AbsolutePath);
                if (vm is not null) Items.Remove(vm);
            }
            EmptyText.Visibility = Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateCommands();
        }
        catch (Exception ex)
        {
            await InfoAsync("删除失败", ex.Message);
        }
    }

    private async void RenameSelected_Click(object? sender, RoutedEventArgs? e)
    {
        var sel = SelectedEntries();
        if (sel.Count == 1) await RenameEntryAsync(sel[0]);
    }

    private async Task RenameEntryAsync(FileEntry entry)
    {
        if (Session is null) return;
        var box = new TextBox { Text = entry.Name };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "重命名",
            Content = box,
            PrimaryButtonText = "确定",
            CloseButtonText = "取消"
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var newName = box.Text.Trim();
        if (newName.Length == 0 || newName == entry.Name) return;
        try
        {
            await Session.Client.RenameAsync(entry.AbsolutePath, newName);
            ThumbLoader.Instance.Invalidate(entry.AbsolutePath);
            await LoadAsync();
        }
        catch (Exception ex)
        {
            await InfoAsync("重命名失败", ex.Message);
        }
    }

    // ---------- 新建文件夹 ----------

    private async void NewFolder_Click(object? sender, RoutedEventArgs? e) => await NewFolder_ClickedAsync();

    private async Task NewFolder_ClickedAsync()
    {
        if (Session is null) return;
        var box = new TextBox { PlaceholderText = "名称不能包含 / ? * : | < >" };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "新建文件夹",
            Content = box,
            PrimaryButtonText = "创建",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var name = box.Text.Trim();
        if (name.Length == 0) return;
        if ("/?*:|<>".Any(name.Contains))
        {
            await InfoAsync("名称不合法", "文件夹名称不能包含 / ? * : | < >");
            return;
        }
        var targetDir = _category is null && _searchResults is null && _currentPath.Length > 0
            ? _currentPath : "/storage/emulated/0";
        try
        {
            await Session.Client.NewFolderAsync(targetDir, name);
            await LoadAsync();
        }
        catch (Exception ex)
        {
            await InfoAsync("新建文件夹失败", ex.Message);
        }
    }

    // ---------- 复制 / 剪切 / 粘贴 ----------

    private void CopySelected_Click(object? sender, RoutedEventArgs? e)
    {
        if (Owner is null) return;
        Owner.ClipFiles = SelectedEntries();
        Owner.ClipIsMove = false;
        UpdateCommands();
    }

    private void CutSelected_Click(object? sender, RoutedEventArgs? e)
    {
        if (Owner is null) return;
        Owner.ClipFiles = SelectedEntries();
        Owner.ClipIsMove = true;
        UpdateCommands();
    }

    private async void Paste_Click(object? sender, RoutedEventArgs? e) => await PasteClickedAsync();

    private async Task PasteClickedAsync()
    {
        if (Session is null || Owner is null || Owner.ClipFiles.Count == 0) return;
        var dest = _currentPath;
        if (string.IsNullOrEmpty(dest) || _category is not null) return;
        try
        {
            foreach (var item in Owner.ClipFiles)
            {
                if (item.AbsolutePath == dest) continue;
                var action = await CopyMoveOneAsync(item, dest);
                if (action == 3) break;   // 停止
            }
            Owner.ClipFiles.Clear();
            UpdateCommands();
            await LoadAsync();
        }
        catch (Exception ex)
        {
            await InfoAsync("粘贴失败", ex.Message);
        }
    }

    /// <returns>最终 existsAction（0 正常完成 / 3 停止）</returns>
    private async Task<int> CopyMoveOneAsync(FileEntry item, string dest)
    {
        int action = 0;
        while (true)
        {
            try
            {
                await Session!.Client.CopyMoveAsync(item.AbsolutePath, dest, action, Owner!.ClipIsMove);
                return action;
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("-18") || ex.Message.Contains("18"))
            {
                var dialog = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    Title = $"{item.Name} 已存在",
                    Content = "选择如何处理同名文件：",
                    PrimaryButtonText = "替换",
                    SecondaryButtonText = "保留两者",
                    CloseButtonText = "跳过"
                };
                var r = await dialog.ShowAsync();
                if (r == ContentDialogResult.None)
                {
                    // 用户选择跳过当前文件，不中止后续文件队列
                    return -1;
                }
                action = r switch
                {
                    ContentDialogResult.Primary => 1,
                    ContentDialogResult.Secondary => 2,
                    _ => -1
                };
            }
        }
    }

    // ---------- 上传 ----------

    private async void Upload_Click(object sender, RoutedEventArgs e)
    {
        if (Session is null) return;
        var picker = new FileOpenPicker
        {
            SuggestedStartLocation = PickerLocationId.Desktop,
            ViewMode = PickerViewMode.List
        };
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));
        var files = await picker.PickMultipleFilesAsync();
        if (files.Count == 0) return;
        await UploadLocalFilesAsync(files.Where(f => f.Path is not null).Select(f => f.Path!).ToList());
    }

    private void Page_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "上传到当前目录";
        }
    }

    private async void Page_Drop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var paths = items.Where(i => i is Windows.Storage.StorageFile).Select(i => i.Path).ToList();
            if (paths.Count > 0) await UploadLocalFilesAsync(paths);
        }
        catch (Exception ex)
        {
            await InfoAsync("读取拖入内容失败", ex.Message);
        }
    }

    public async Task UploadLocalFilesAsync(List<string> paths)
    {
        if (Session is null || paths.Count == 0) return;
        // 分类/搜索视图没有目标目录：落到内部存储根
        var target = _category is null && _searchResults is null && _currentPath.Length > 0
            ? _currentPath : "/storage/emulated/0";

        var cts = new CancellationTokenSource();
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "正在上传",
            Content = new StackPanel { Spacing = 10 },
            CloseButtonText = "取消"
        };
        var panel = (StackPanel)dialog.Content;
        var label = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var bar = new ProgressBar();
        panel.Children.Add(label);
        panel.Children.Add(bar);
        dialog.Closed += (_, _) => cts.Cancel();

        var task = TransferManager.Register("上传", $"{paths.Count} 个文件 → {target.Split('/').LastOrDefault() ?? target}", 0);
        try
        {
            for (int i = 0; i < paths.Count; i++)
            {
                var p = paths[i];
                var fi = new FileInfo(p);
                label.Text = $"({i + 1}/{paths.Count}) {Path.GetFileName(p)} · 0%";
                bar.Value = 0;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var prog = new Progress<(long done, long total)>(x =>
                {
                    var pct = x.total > 0 ? x.done * 100.0 / x.total : 0;
                    var mbps = x.done / 1024.0 / 1024 / Math.Max(0.5, sw.Elapsed.TotalSeconds);
                    bar.Value = pct;
                    label.Text = $"({i + 1}/{paths.Count}) {Path.GetFileName(p)} · {pct:0.#}% · {mbps:0.#} MB/s";
                    TransferManager.Update(task, x.done, sw.Elapsed.TotalSeconds, TransferState.Running, fi.Name);
                });
                await Session.Client.UploadFileAsync(p, target, null, prog, cts.Token);
            }
            HideDialog(dialog);
            TransferManager.Update(task, 0, 0, TransferState.Done);
            await LoadAsync();
        }
        catch (OperationCanceledException) { HideDialog(dialog); TransferManager.Update(task, 0, 0, TransferState.Cancelled); }
        catch (Exception ex)
        {
            HideDialog(dialog);
            TransferManager.Update(task, 0, 0, TransferState.Failed, ex.Message);
            await InfoAsync("上传失败", ex.Message);
        }
    }

    // ---------- 缩略图 ----------

    private async void ThumbImage_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is not Image img) return;
        // 必须第一时间清理复用容器残留的旧图与 Tag，防止文件夹或非图片项错显上一项的缩略图
        img.Tag = null;
        img.Source = null;
        img.Visibility = Visibility.Collapsed;

        if (_disposed || args.NewValue is not FileItemVM vm || vm.IsFolder || vm.Entry.IsApplication) return;
        if (!FileIcons.IsImage(vm.Entry.Name) || Session is not { } session) return;

        var baseUrl = session.Client.BaseUrl;
        var path = vm.Entry.AbsolutePath;
        var ts = vm.Entry.UpdateTimestamp;
        img.Tag = path;
        try
        {
            await _thumbGate.WaitAsync();
            try
            {
                if (_disposed || img.Tag as string != path ||
                    img.DataContext is not FileItemVM cur1 || cur1.IsFolder || cur1.Entry.AbsolutePath != path)
                    return;

                var stream = await ThumbLoader.Instance.GetAsync(baseUrl, path, ts, CancellationToken.None);
                if (stream is null || _disposed || img.Tag as string != path ||
                    img.DataContext is not FileItemVM cur2 || cur2.IsFolder || cur2.Entry.AbsolutePath != path)
                {
                    if (stream is null) Log.Write("Thumb", $"加载失败 {path}");
                    return;
                }

                var bmp = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage { DecodePixelWidth = 256 };
                await bmp.SetSourceAsync(stream);
                if (!_disposed && img.Tag as string == path &&
                    img.DataContext is FileItemVM cur3 && !cur3.IsFolder && cur3.Entry.AbsolutePath == path)
                {
                    img.Source = bmp;
                    img.Visibility = Visibility.Visible;
                }
            }
            finally
            {
                _thumbGate.Release();
            }
        }
        catch (Exception ex) { Log.Write("Thumb", $"异常 {path}: {ex.Message}"); }
    }

    private void ThumbImage_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is Image img)
        {
            img.Tag = null;
            img.Source = null;
            img.Visibility = Visibility.Collapsed;
        }
    }
}
