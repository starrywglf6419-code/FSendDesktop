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
using Windows.System;

namespace FSendDesktop.Views;

/// <summary>独立搜索页：关键词 + 文件类型 + 修改日期 + 大小范围（官方 /search 全参数）。</summary>
public sealed partial class SearchPage : Page
{
    public ObservableCollection<FileItemVM> Items { get; } = new();
    private readonly SemaphoreSlim _thumbGate = new(4);

    private bool _gridView = true;
    private string _sortBy = "name";
    private bool _sortAsc = true;
    private bool _disposed;
    private bool _compressing;
    private bool _restoringScroll;

    /// <summary>轻量筛选条件快照（仅存纯数据，切页回来恢复）。</summary>
    private sealed class SearchFilterSnapshot
    {
        public string? DeviceKey;
        public string FileTypeTag = "";
        public string DateTag = "";
        public DateTimeOffset? DateStart;
        public DateTimeOffset? DateEnd;
        public string SizeTag = "";
        public int SizeCondIdx;
        public double SizeStart = 1;
        public double SizeEnd = 10;
        public int SizeUnitIdx = 1;
        public bool AdvancedExpanded;
        public bool HasSearched;
    }
    private static readonly SearchFilterSnapshot _filterSnap = new();

    /// <summary>从文件页搜索框跳转时预置的关键词。</summary>
    public static string? PendingKeyword { get; set; }

    private MainWindow? Owner => WindowHelper.FindOwnerWindow(this);
    private DeviceSession? Session => Owner?.Session;

    public SearchPage()
    {
        InitializeComponent();
        ResultGrid.ItemsSource = Items;
        ResultList.ItemsSource = Items;

        var st = AppState.SearchState;
        _gridView = st.GridView;
        _sortBy = st.SortBy;
        _sortAsc = st.SortAsc;
        ViewToggle.IsChecked = !_gridView;
        ResultGrid.Visibility = _gridView ? Visibility.Visible : Visibility.Collapsed;
        ResultList.Visibility = _gridView ? Visibility.Collapsed : Visibility.Visible;
        ViewIcon.Glyph = _gridView ? "\uF0E2" : "\uE8FD";
        SyncSortMenu();

        AddAccelerators();
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    private void AddAccelerators()
    {
        void Add(VirtualKey k, Action a, bool ctrl = false)
        {
            var acc = new KeyboardAccelerator { Key = k, Modifiers = ctrl ? VirtualKeyModifiers.Control : VirtualKeyModifiers.None };
            acc.Invoked += (_, args) =>
            {
                if (FocusManager.GetFocusedElement(XamlRoot) is TextBox or RichEditBox or NumberBox) return;
                args.Handled = true;
                a();
            };
            KeyboardAccelerators.Add(acc);
        }
        Add(VirtualKey.A, () => SelectAll_Click(null, null), ctrl: true);
        Add(VirtualKey.D, () => DownloadSelected_Click(null, null), ctrl: true);
        Add(VirtualKey.C, () => CopySelected_Click(null, null), ctrl: true);
        Add(VirtualKey.X, () => CutSelected_Click(null, null), ctrl: true);
        Add(VirtualKey.Delete, () => DeleteSelected_Click(null, null));
        Add(VirtualKey.V, () => ViewToggle_Click(null, null));
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        _disposed = false;
        MediaViewerWindow.MediaDeleted -= OnMediaDeleted;
        MediaViewerWindow.MediaDeleted += OnMediaDeleted;

        var devKey = Session?.Client.BaseUrl;
        if (!string.Equals(_filterSnap.DeviceKey, devKey, StringComparison.OrdinalIgnoreCase))
        {
            ResetFilterSnapshot(devKey);
        }

        if (PendingKeyword is { Length: > 0 } kw)
        {
            KeywordBox.Text = kw;
            PendingKeyword = null;
            AppState.SearchState.Query = kw;
            AppState.SearchState.ScrollOffset = 0;
            await DoSearchAsync();
            return;
        }

        RestoreStateFromSnapshot();
        if (_filterSnap.HasSearched || !string.IsNullOrWhiteSpace(KeywordBox.Text))
        {
            _restoringScroll = AppState.SearchState.ScrollOffset > 0;
            await DoSearchAsync();
        }
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        _disposed = true;
        MediaViewerWindow.MediaDeleted -= OnMediaDeleted;
        SaveStateToSnapshot();
        var sv = FindScrollViewer(_gridView ? (DependencyObject)ResultGrid : ResultList);
        if (sv is not null) AppState.SearchState.ScrollOffset = sv.VerticalOffset;
        Items.Clear();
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
                EmptyText.Text = Items.Count == 0 ? "没有匹配的结果" : $"找到 {Items.Count} 项";
                EmptyText.Visibility = Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                UpdateCommands();
            }
        });
    }

    private static void ResetFilterSnapshot(string? devKey)
    {
        _filterSnap.DeviceKey = devKey;
        _filterSnap.FileTypeTag = "";
        _filterSnap.DateTag = "";
        _filterSnap.DateStart = null;
        _filterSnap.DateEnd = null;
        _filterSnap.SizeTag = "";
        _filterSnap.SizeCondIdx = 0;
        _filterSnap.SizeStart = 1;
        _filterSnap.SizeEnd = 10;
        _filterSnap.SizeUnitIdx = 1;
        _filterSnap.AdvancedExpanded = false;
        _filterSnap.HasSearched = false;
    }

    private void SaveStateToSnapshot()
    {
        var st = AppState.SearchState;
        st.Query = KeywordBox.Text;
        st.GridView = _gridView;
        st.SortBy = _sortBy;
        st.SortAsc = _sortAsc;

        _filterSnap.DeviceKey = Session?.Client.BaseUrl;
        _filterSnap.AdvancedExpanded = AdvancedPanel.Visibility == Visibility.Visible;
        _filterSnap.FileTypeTag = new[] { TPhoto, TVideo, TMusic, TDoc, TRar, TApk, TApp }
            .FirstOrDefault(t => t.IsChecked == true)?.Tag as string ?? "";
        _filterSnap.DateTag = new[] { DToday, DYest, D7, D30, DCustom }
            .FirstOrDefault(t => t.IsChecked == true)?.Tag as string ?? "";
        _filterSnap.DateStart = DateStartPick.Date;
        _filterSnap.DateEnd = DateEndPick.Date;
        _filterSnap.SizeTag = SCustom.IsChecked == true ? "custom" : "";
        _filterSnap.SizeCondIdx = SizeCond.SelectedIndex;
        _filterSnap.SizeStart = SizeStart.Value;
        _filterSnap.SizeEnd = SizeEnd.Value;
        _filterSnap.SizeUnitIdx = SizeUnit.SelectedIndex;
    }

    private void RestoreStateFromSnapshot()
    {
        KeywordBox.Text = AppState.SearchState.Query;

        AdvancedPanel.Visibility = _filterSnap.AdvancedExpanded ? Visibility.Visible : Visibility.Collapsed;
        AdvancedToggle.Content = _filterSnap.AdvancedExpanded ? "收起" : "展开";

        var typeBtn = new[] { TAny, TPhoto, TVideo, TMusic, TDoc, TRar, TApk, TApp }
            .FirstOrDefault(t => (string?)t.Tag == _filterSnap.FileTypeTag) ?? TAny;
        SelectOne((TAny, false), (TPhoto, false), (TVideo, false), (TMusic, false), (TDoc, false), (TRar, false), (TApk, false), (TApp, false));
        typeBtn.IsChecked = true;

        var dateBtn = new[] { DAny, DToday, DYest, D7, D30, DCustom }
            .FirstOrDefault(t => (string?)t.Tag == _filterSnap.DateTag) ?? DAny;
        SelectOne((DAny, false), (DToday, false), (DYest, false), (D7, false), (D30, false), (DCustom, false));
        dateBtn.IsChecked = true;
        var dateCustom = dateBtn == DCustom;
        DateStartPick.Visibility = dateCustom ? Visibility.Visible : Visibility.Collapsed;
        DateEndPick.Visibility = dateCustom ? Visibility.Visible : Visibility.Collapsed;
        if (_filterSnap.DateStart is { } ds) DateStartPick.Date = ds;
        if (_filterSnap.DateEnd is { } de) DateEndPick.Date = de;

        bool sizeCustom = _filterSnap.SizeTag == "custom";
        SAny.IsChecked = !sizeCustom;
        SCustom.IsChecked = sizeCustom;
        SizeCond.SelectedIndex = _filterSnap.SizeCondIdx;
        SizeStart.Value = _filterSnap.SizeStart;
        SizeEnd.Value = _filterSnap.SizeEnd;
        SizeUnit.SelectedIndex = _filterSnap.SizeUnitIdx;
        SizeCond.Visibility = sizeCustom ? Visibility.Visible : Visibility.Collapsed;
        SizeStart.Visibility = sizeCustom ? Visibility.Visible : Visibility.Collapsed;
        SizeEnd.Visibility = (sizeCustom && SizeCond.SelectedIndex == 2) ? Visibility.Visible : Visibility.Collapsed;
        SizeMid.Visibility = SizeEnd.Visibility;
        SizeUnit.Visibility = sizeCustom ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------- 操作栏窄宽自适应（与文件页一致） ----------

    private void ActionBar_SizeChanged(object sender, SizeChangedEventArgs e)
        => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, UpdateToolbarCompression);

    private void UpdateToolbarCompression()
    {
        if (_compressing || _disposed) return;
        var viewport = ActionBarScroll.ViewportWidth;
        if (viewport <= 0) return;
        _compressing = true;
        try
        {
            TextBlock[] texts = { CutText, CopyText, RenameText, DeleteText, DownloadText };
            foreach (var t in texts) t.Visibility = Visibility.Visible;
            ActionBarPanel.UpdateLayout();

            foreach (var t in texts)
            {
                if (ActionBarPanel.ActualWidth <= viewport + 1) return;
                t.Visibility = Visibility.Collapsed;
                ActionBarPanel.UpdateLayout();
            }
        }
        finally { _compressing = false; }
    }

    // ---------- 高级筛选折叠（搜索框常驻） ----------

    private void ToggleAdvanced_Click(object sender, RoutedEventArgs e)
    {
        var show = AdvancedPanel.Visibility == Visibility.Collapsed;
        AdvancedPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        AdvancedToggle.Content = show ? "收起" : "展开";
    }

    private async void KeywordBox_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            await DoSearchAsync();
        }
    }

    // ----- chips 互斥选择 -----

    private void SelectOne(params (ToggleButton tb, bool on)[] states)
    {
        foreach (var (tb, on) in states) tb.IsChecked = on;
    }

    private void TypeChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton clicked) return;
        var on = clicked.IsChecked == true;
        SelectOne((TAny, false), (TPhoto, false), (TVideo, false), (TMusic, false), (TDoc, false), (TRar, false), (TApk, false), (TApp, false));
        clicked.IsChecked = on;
        if (!on) TAny.IsChecked = true;
        else if (clicked == TAny) foreach (var t in new[] { TPhoto, TVideo, TMusic, TDoc, TRar, TApk, TApp }) t.IsChecked = false;
    }

    private void DateChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton clicked) return;
        var on = clicked.IsChecked == true;
        SelectOne((DAny, false), (DToday, false), (DYest, false), (D7, false), (D30, false), (DCustom, false));
        clicked.IsChecked = on;
        if (!on) DAny.IsChecked = true;
        var custom = clicked == DCustom && on;
        DateStartPick.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        DateEndPick.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SizeChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton clicked) return;
        var on = clicked.IsChecked == true;
        SAny.IsChecked = !on;
        SCustom.IsChecked = on;
        var custom = clicked == SCustom && on;
        SizeCond.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        SizeStart.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        SizeEnd.Visibility = (custom && SizeCond.SelectedIndex == 2) ? Visibility.Visible : Visibility.Collapsed;
        SizeMid.Visibility = SizeEnd.Visibility;
        SizeUnit.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BuildQuery(SearchQuery q)
    {
        q.Keyword = KeywordBox.Text.Trim();
        if (TPhoto.IsChecked == true) q.FileTypes.Add("photo");
        if (TVideo.IsChecked == true) q.FileTypes.Add("video");
        if (TMusic.IsChecked == true) q.FileTypes.Add("music");
        if (TDoc.IsChecked == true) q.FileTypes.Add("document");
        if (TRar.IsChecked == true) q.FileTypes.Add("rar");
        if (TApk.IsChecked == true) q.FileTypes.Add("apk");
        if (TApp.IsChecked == true) q.FileTypes.Add("app");

        foreach (var (tb, val) in new[] { (DToday, "today"), (DYest, "yesterday"), (D7, "last_7_days"), (D30, "last_30_days") })
        {
            if (tb.IsChecked == true)
            {
                q.DateModified = val;
                break;
            }
        }
        if (DCustom.IsChecked == true)
        {
            q.DateModified = "custom";
            q.DateCondition = "between";
            q.DateStart = $"{DateStartPick.Date.Year:0000}-{DateStartPick.Date.Month:00}-{DateStartPick.Date.Day:00}";
            q.DateEnd = $"{DateEndPick.Date.Year:0000}-{DateEndPick.Date.Month:00}-{DateEndPick.Date.Day:00}";
        }

        if (SCustom.IsChecked == true)
        {
            var cond = (SizeCond.SelectedItem as ComboBoxItem)?.Tag as string ?? "greater_than";
            q.FileSize = "1";
            q.FileSizeCondition = cond;
            q.FileSizeUnit = (SizeUnit.SelectedItem as ComboBoxItem)?.Tag as string ?? "mb";
            q.FileSizeStart = SizeStart.Value.ToString("0.#");
            if (cond == "between") q.FileSizeEnd = SizeEnd.Value.ToString("0.#");
        }
    }

    private async void Search_Click(object sender, RoutedEventArgs e) => await DoSearchAsync();

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        KeywordBox.Text = "";
        TypeChip_Click(TAny, new RoutedEventArgs());
        DateChip_Click(DAny, new RoutedEventArgs());
        SizeChip_Click(SAny, new RoutedEventArgs());
        Items.Clear();
        _filterSnap.HasSearched = false;
        AppState.SearchState.Query = "";
        AppState.SearchState.ScrollOffset = 0;
        SaveStateToSnapshot();
        EmptyText.Text = "输入条件开始搜索";
        EmptyText.Visibility = Visibility.Visible;
        UpdateCommands();
    }

    private async Task DoSearchAsync()
    {
        if (Session is null)
        {
            EmptyText.Text = "先在「连接」页选择设备";
            EmptyText.Visibility = Visibility.Visible;
            return;
        }
        var q = new SearchQuery();
        BuildQuery(q);
        _filterSnap.HasSearched = true;
        SaveStateToSnapshot();
        LoadRing.IsActive = true;
        EmptyText.Visibility = Visibility.Collapsed;
        try
        {
            var r = await Session.Client.SearchAdvancedAsync(q);
            var children = r?.Children ?? new();
            if (r is { Code: not 0 }) throw new InvalidOperationException(r.Message);
            ApplySort(children);
            Items.Clear();
            foreach (var c in children) Items.Add(new FileItemVM(c));
            EmptyText.Text = Items.Count == 0 ? "没有匹配的结果" : $"找到 {Items.Count} 项";
            EmptyText.Visibility = Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateCommands();

            if (_restoringScroll)
            {
                _restoringScroll = false;
                var targetOffset = AppState.SearchState.ScrollOffset;
                if (targetOffset > 0)
                {
                    DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                    {
                        if (_disposed) return;
                        FindScrollViewer(_gridView ? (DependencyObject)ResultGrid : ResultList)
                            ?.ChangeView(null, targetOffset, null, true);
                    });
                }
            }
        }
        catch (Exception ex)
        {
            Log.Write("Search", ex.ToString());
            Items.Clear();
            EmptyText.Text = "搜索失败：" + ex.Message;
            EmptyText.Visibility = Visibility.Visible;
            UpdateCommands();
        }
        finally
        {
            LoadRing.IsActive = false;
        }
    }

    // ---------- 排序 / 视图 / 全选 / 刷新 ----------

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

    private void SortItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleMenuFlyoutItem mi) return;
        _sortBy = (string)mi.Tag;
        SyncSortMenu();
        AppState.SearchState.SortBy = _sortBy;
        ResortCurrentItems();
    }

    private void SortDirItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleMenuFlyoutItem mi) return;
        _sortAsc = (string)mi.Tag == "asc";
        SyncSortMenu();
        AppState.SearchState.SortAsc = _sortAsc;
        ResortCurrentItems();
    }

    private void ResortCurrentItems()
    {
        if (Items.Count == 0) return;
        var list = Items.Select(v => v.Entry).ToList();
        ApplySort(list);
        Items.Clear();
        foreach (var c in list) Items.Add(new FileItemVM(c));
        UpdateCommands();
    }

    private void ViewToggle_Click(object? sender, RoutedEventArgs? e)
    {
        _gridView = ViewToggle.IsChecked != true;
        ResultGrid.Visibility = _gridView ? Visibility.Visible : Visibility.Collapsed;
        ResultList.Visibility = _gridView ? Visibility.Collapsed : Visibility.Visible;
        ViewIcon.Glyph = _gridView ? "\uF0E2" : "\uE8FD";
        AppState.SearchState.GridView = _gridView;
        UpdateCommands();
    }

    private void SelectAll_Click(object? sender, RoutedEventArgs? e)
    {
        if (_gridView)
        {
            if (ResultGrid.SelectedItems.Count == Items.Count) ResultGrid.SelectedItems.Clear();
            else ResultGrid.SelectAll();
        }
        else
        {
            if (ResultList.SelectedItems.Count == Items.Count) ResultList.SelectedItems.Clear();
            else ResultList.SelectAll();
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await DoSearchAsync();

    // ---------- 选择与菜单栏命令 ----------

    private void Result_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateCommands();

    private List<FileEntry> SelectedEntries()
    {
        var sel = _gridView ? ResultGrid.SelectedItems : ResultList.SelectedItems;
        return sel.OfType<FileItemVM>().Select(v => v.Entry).ToList();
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
        SelText.Text = any ? $"已选 {sel.Count} 项" : (Items.Count > 0 ? $"共 {Items.Count} 项" : "");
    }

    private bool EntrySelected(FileEntry entry)
    {
        var sel = _gridView ? ResultGrid.SelectedItems : ResultList.SelectedItems;
        return sel.OfType<FileItemVM>().Any(v => v.Entry.AbsolutePath == entry.AbsolutePath);
    }

    private void SelectEntry(FileEntry entry)
    {
        var vm = Items.FirstOrDefault(v => v.Entry.AbsolutePath == entry.AbsolutePath);
        if (vm is null) return;
        if (_gridView) ResultGrid.SelectedItems.Add(vm);
        else ResultList.SelectedItems.Add(vm);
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

    private async void Result_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (EntryFrom(e.OriginalSource) is not { } entry) return;
        if (entry.IsFolder) return;
        if (FileIcons.IsMedia(entry.Name) && Session is not null)
        {
            var mediaList = Items.Where(v => FileIcons.IsMedia(v.Entry.Name) && !v.Entry.IsFolder)
                                 .Select(v => v.Entry).ToList();
            await MediaViewerWindow.LaunchAsync(Session, mediaList, entry);
            return;
        }
        await TransferHelper.DownloadOneAsync(Session, entry, XamlRoot);
    }

    private FileEntry? EntryFrom(object? originalSource)
    {
        var fe = originalSource as FrameworkElement;
        while (fe is not null && fe.DataContext is not FileItemVM)
            fe = fe.Parent as FrameworkElement ?? (fe as ContentPresenter)?.Content as FrameworkElement;
        return (fe?.DataContext as FileItemVM)?.Entry;
    }

    private void Result_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        var entry = EntryFrom(e.OriginalSource);
        if (entry is null || Session is null) return;
        if (!EntrySelected(entry))
        {
            if (_gridView) ResultGrid.SelectedItems.Clear();
            else ResultList.SelectedItems.Clear();
            SelectEntry(entry);
        }
        var menu = FileMenu.Build(entry, Session, this, onChanged: () =>
        {
            ThumbLoader.Instance.Invalidate(entry.AbsolutePath);
            var vm = Items.FirstOrDefault(v => v.Entry.AbsolutePath == entry.AbsolutePath);
            if (vm is not null) Items.Remove(vm);
            EmptyText.Text = Items.Count == 0 ? "没有匹配的结果" : $"找到 {Items.Count} 项";
            EmptyText.Visibility = Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateCommands();
        });
        menu.ShowAt((FrameworkElement)sender, e.GetPosition((FrameworkElement)sender));
    }

    // ---------- 下载 / 删除 / 重命名 / 复制 / 剪切 ----------

    private async void DownloadSelected_Click(object? sender, RoutedEventArgs? e)
        => await DownloadEntriesAsync(SelectedEntries());

    private async Task DownloadEntriesAsync(List<FileEntry> entries)
    {
        if (Session is null || entries.Count == 0) return;
        if (entries.Count == 1 && !entries[0].IsFolder)
        {
            await TransferHelper.DownloadOneAsync(Session, entries[0], XamlRoot);
            return;
        }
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
        var bar = new ProgressBar { Maximum = 100, IsIndeterminate = true };
        var label = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Text = $"正在打包 {entries.Count} 项…" };
        panel.Children.Add(bar);
        panel.Children.Add(label);
        dialog.Closed += (_, _) => cts.Cancel();

        // 必须在 UI 线程提前捕获 Client 与 DispatcherQueue，严禁在 Task.Run 后台线程访问 Session/XamlRoot/UI 控件
        var client = Session.Client;
        var uiQueue = DispatcherQueue;
        var task = TransferManager.Register("下载", $"打包 {entries.Count} 项", 0);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long lastDone = 0;
        try
        {
            var zipName = $"文件闪传_{DateTime.Now:yyyyMMdd_HHmmss}.zip";
            var targetPath = TransferHelper.UniquePath(folder, zipName);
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

            try { dialog.Hide(); } catch { }
            task.TargetPath = targetPath;
            TransferManager.Update(task, lastDone, sw.Elapsed.TotalSeconds, TransferState.Done);
            await InfoAsync("下载完成", $"已保存到 {folder}");
        }
        catch (OperationCanceledException)
        {
            try { dialog.Hide(); } catch { }
            TransferManager.Update(task, lastDone, sw.Elapsed.TotalSeconds, TransferState.Cancelled);
        }
        catch (Exception ex)
        {
            try { dialog.Hide(); } catch { }
            var errMsg = TransferHelper.FormatError(ex);
            Log.Error("Transfer", $"SearchPage download failed [{task.Title}]", ex);
            TransferManager.Update(task, lastDone, sw.Elapsed.TotalSeconds, TransferState.Failed, errMsg);
            await InfoAsync("下载失败", errMsg);
        }
    }

    private async void DeleteSelected_Click(object? sender, RoutedEventArgs? e)
    {
        var sel = SelectedEntries();
        if (Session is null || sel.Count == 0) return;
        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "确认删除",
            Content = $"将删除手机上的 {sel.Count} 项（{(sel.Count == 1 ? sel[0].Name : "多项内容")}），删除后无法恢复。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            await Session.Client.DeleteAsync(sel.Select(s => s.AbsolutePath).ToList());
            foreach (var entry in sel)
            {
                ThumbLoader.Instance.Invalidate(entry.AbsolutePath);
                var vm = Items.FirstOrDefault(v => v.Entry.AbsolutePath == entry.AbsolutePath);
                if (vm is not null) Items.Remove(vm);
            }
            EmptyText.Text = Items.Count == 0 ? "没有匹配的结果" : $"找到 {Items.Count} 项";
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
        if (Session is null || sel.Count != 1) return;
        var entry = sel[0];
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
            await DoSearchAsync();
        }
        catch (Exception ex)
        {
            await InfoAsync("重命名失败", ex.Message);
        }
    }

    private void CopySelected_Click(object? sender, RoutedEventArgs? e)
    {
        if (Owner is null) return;
        var sel = SelectedEntries();
        if (sel.Count == 0) return;
        Owner.ClipFiles = sel;
        Owner.ClipIsMove = false;
    }

    private void CutSelected_Click(object? sender, RoutedEventArgs? e)
    {
        if (Owner is null) return;
        var sel = SelectedEntries();
        if (sel.Count == 0) return;
        Owner.ClipFiles = sel;
        Owner.ClipIsMove = true;
    }

    private async Task InfoAsync(string title, string msg)
        => await new ContentDialog { XamlRoot = XamlRoot, Title = title, Content = msg, CloseButtonText = "好" }.ShowAsync();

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
                    return;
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
        catch { }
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
