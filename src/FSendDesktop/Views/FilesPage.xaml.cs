using System.Collections.ObjectModel;
using System.IO;
using FSendDesktop.Infrastructure;
using FSendDesktop.Models;
using FSendDesktop.Services;
using FSendDesktop.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;

namespace FSendDesktop.Views;

public sealed partial class FilesPage : Page
{
    public ObservableCollection<FileItemVM> Items { get; } = new();
    public ObservableCollection<SideEntryVM> Locations { get; } = new();
    public ObservableCollection<SideEntryVM> Categories { get; } = new();

    private string _currentPath = "";
    private string? _category;          // null = 位置模式
    private bool _gridView = true;
    private string _sortBy = "name";
    private bool _busy;
    private bool _reloadPending;
    private bool _initialized;
    private List<FileItemVM>? _searchResults;
    private List<FileEntry> _clipboard = new();
    private bool _clipboardIsMove;
    private readonly SemaphoreSlim _thumbGate = new(4);

    private static DeviceSession? Session => DeviceSession.Current;

    public FilesPage()
    {
        InitializeComponent();
        GridGrid.ItemsSource = Items;
        ListGrid.ItemsSource = Items;
        LocationList.ItemsSource = Locations;
        CategoryList.ItemsSource = Categories;
        Loaded += async (_, _) => await InitializeAsync();
    }

    private async Task InitializeAsync()
    {
        if (Session is null)
        {
            ShowEmpty("先在「连接」页选择设备");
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

            if (Locations.Count > 0)
            {
                _initialized = true;
                LocationList.SelectedIndex = 0;   // 触发进入内部存储
            }
        }
        catch (Exception ex)
        {
            ShowEmpty("加载位置失败：" + ex.Message);
        }
    }

    // ---------- 缩略图 ----------

    private async void ThumbImage_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is not Image img) return;
        if (args.NewValue is not FileItemVM vm || vm.IsFolder) return;
        if (!FileIcons.IsImage(vm.Entry.Name) || Session is null) return;

        var baseUrl = Session.Client.BaseUrl;
        var path = vm.Entry.AbsolutePath;
        var ts = vm.Entry.UpdateTimestamp;
        img.Tag = path;
        img.Source = null;
        try
        {
            await _thumbGate.WaitAsync();
            if (img.Tag as string != path) return;
            var stream = await ThumbLoader.Instance.GetAsync(baseUrl, path, ts, CancellationToken.None);
            if (stream is null)
            {
                Log.Write("Thumb", $"加载失败 {path}");
                return;
            }
            if (img.Tag as string != path) return;
            var bmp = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
            await bmp.SetSourceAsync(stream);
            if (img.Tag as string == path) img.Source = bmp;
        }
        catch (Exception ex) { Log.Write("Thumb", $"异常 {path}: {ex.Message}"); }
        finally { _thumbGate.Release(); }
    }

    private void ThumbImage_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is Image img) { img.Tag = null; img.Source = null; }
    }

    // ---------- 导航与加载 ----------

    private async void LocationList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LocationList.SelectedItem is not SideEntryVM item) return;
        CategoryList.SelectedIndex = -1;
        _category = null;
        _searchResults = null;
        await NavigateAsync(item.Path ?? "/");
    }

    private async void CategoryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CategoryList.SelectedItem is not SideEntryVM item) return;
        LocationList.SelectedIndex = -1;
        _category = item.Category;
        _searchResults = null;
        PathText.Text = item.Title;
        await LoadAsync();
    }

    private async Task NavigateAsync(string path)
    {
        _currentPath = path;
        PathText.Text = path;
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        Log.Write("FilesPage.LoadAsync", $"enter session_null={Session is null} busy={_busy} path={_currentPath} category={_category}");
        if (Session is null) return;
        if (_busy) { _reloadPending = true; return; }   // 忙碌中：标记稍后重载
        _busy = true;
        LoadRing.IsActive = true;
        try
        {
            PathResult? result = _category switch
            {
                "all_photo" => await Session.Client.ListAllPhotosAsync(),
                "all_video" => await Session.Client.ListAllVideosAsync(),
                "music" => null,
                "document" => await Session.Client.ListDocumentsAsync(),
                "zip" => await Session.Client.ListZipsAsync(),
                "apk" => await Session.Client.ListApksAsync(),
                "application" => await Session.Client.ListAppsAsync(),
                _ => _searchResults is null
                    ? await Session.Client.ListPathAsync(_currentPath.Length == 0 ? "/" : _currentPath)
                    : null
            };

            List<FileEntry> children;
            if (_category == "music")
            {
                var music = await Session.Client.ListMusicAsync();
                children = music.Cast<FileEntry>().ToList();
            }
            else if (_searchResults is not null)
            {
                children = _searchResults.Select(v => v.Entry).ToList();
            }
            else
            {
                children = result?.Children ?? new List<FileEntry>();
                if (result?.AbsolutePath is { Length: > 0 } ap && _category is null && _searchResults is null)
                    _currentPath = ap;
            }

            ApplySort(children);
            FillItems(children);
        }
        catch (Exception ex)
        {
            Log.Write("FilesPage.Load", ex.ToString());
            ShowEmpty("加载失败：" + ex.Message);
        }
        finally
        {
            LoadRing.IsActive = false;
            _busy = false;
            if (_reloadPending)
            {
                _reloadPending = false;
                await LoadAsync();
            }
        }
    }

    private void ApplySort(List<FileEntry> children)
    {
        IOrderedEnumerable<FileEntry>? q = _sortBy switch
        {
            "time" => children.OrderByDescending(c => c.UpdateTimestamp),
            "size" => children.OrderByDescending(c => c.Size),
            _ => children.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
        };
        // 文件夹永远在前
        var sorted = q.ToList();
        sorted.Sort((a, b) => b.IsFolder.CompareTo(a.IsFolder) is > 0 ? 1 : b.IsFolder.CompareTo(a.IsFolder) is < 0 ? -1 : 0);
        children.Clear();
        children.AddRange(sorted);
    }

    private void FillItems(List<FileEntry> children)
    {
        Items.Clear();
        foreach (var c in children) Items.Add(new FileItemVM(c));
        Log.Write("FilesPage.Fill", $"path={_currentPath} category={_category} items={Items.Count}");
        EmptyText.Visibility = Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = "这里什么都没有";
        UpdateCommands();
    }

    private void ShowEmpty(string text)
    {
        Items.Clear();
        EmptyText.Visibility = Visibility.Visible;
        EmptyText.Text = text;
    }

    // ---------- 工具栏事件 ----------

    private async void Up_Click(object sender, RoutedEventArgs e)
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

    private async void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        var view = _gridView ? (Control)GridGrid : ListGrid;
        if (view is GridView gv) { if (gv.SelectedItems.Count == Items.Count) gv.SelectedItems.Clear(); else gv.SelectAll(); }
        if (view is ListView lv) { if (lv.SelectedItems.Count == Items.Count) lv.SelectedItems.Clear(); else lv.SelectAll(); }
        await Task.CompletedTask;
    }

    private void ViewToggle_Click(object sender, RoutedEventArgs e)
    {
        // 按钮状态：未按下=网格，按下=列表
        _gridView = ViewToggle.IsChecked != true;
        GridGrid.Visibility = _gridView ? Visibility.Visible : Visibility.Collapsed;
        ListGrid.Visibility = _gridView ? Visibility.Collapsed : Visibility.Visible;
        ViewIcon.Glyph = _gridView ? "\uF0E2" : "\uE8FD";
        UpdateCommands();
    }

    private void SortBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized) return;   // XAML 初始化触发时忽略
        _sortBy = (SortBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "name";
        _ = LoadAsync();
    }

    private async void SearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var kw = args.QueryText.Trim();
        if (kw.Length == 0 || Session is null) return;
        try
        {
            LoadRing.IsActive = true;
            var r = await Session.Client.SearchAsync(kw);
            _searchResults = (r?.Children ?? new()).Select(c => new FileItemVM(c)).ToList();
            _category = null;
            CategoryList.SelectedIndex = -1;
            LocationList.SelectedIndex = -1;
            PathText.Text = $"搜索「{kw}」";
            FillItems(_searchResults.Select(v => v.Entry).ToList());
        }
        catch (Exception ex)
        {
            ShowEmpty("搜索失败：" + ex.Message);
        }
        finally { LoadRing.IsActive = false; }
    }

    // ---------- 选择与命令 ----------

    private void Grid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateCommands();

    private List<FileEntry> SelectedEntries()
    {
        var view = _gridView ? (Control)GridGrid : ListGrid;
        IEnumerable<object> sel = view is GridView gv ? gv.SelectedItems : (view as ListView)!.SelectedItems;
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
        PasteButton.IsEnabled = _clipboard.Count > 0 && _category is null && _searchResults is null;
        SelText.Text = any ? $"已选 {sel.Count} 项" : "";
    }

    private async void Grid_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not FileItemVM vm) return;
        if (vm.IsFolder && _searchResults is null)
        {
            _category = null;
            CategoryList.SelectedIndex = -1;
            LocationList.SelectedIndex = -1;
            await NavigateAsync(vm.Entry.AbsolutePath);
            return;
        }
        if (vm.IsFolder && _searchResults is not null)
        {
            // 搜索结果中的文件夹：直接进入
            _searchResults = null;
            LocationList.SelectedIndex = -1;
            CategoryList.SelectedIndex = -1;
            await NavigateAsync(vm.Entry.AbsolutePath);
            return;
        }
        await ShowFileActionsAsync(vm);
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

    private async void DownloadSelected_Click(object sender, RoutedEventArgs e)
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

        try
        {
            var single = entries.Count == 1 && !entries[0].IsFolder
                ? entries[0] : null;
            if (single is not null)
            {
                var target = UniquePath(folder, single.Name);
                label.Text = $"{single.Name} · 0%";
                var sw = System.Diagnostics.Stopwatch.StartNew();
                using var stream = await Session.Client.DownloadFileStreamAsync(single.AbsolutePath, cts.Token);
                await using var fs = File.Create(target);
                long done = 0;
                var buffer = new byte[256 * 1024];
                int read;
                while ((read = await stream.ReadAsync(buffer, cts.Token)) > 0)
                {
                    await fs.WriteAsync(buffer.AsMemory(0, read), cts.Token);
                    done += read;
                    var pct = done * 100.0 / Math.Max(1, single.Size);
                    var mbps = done / 1024.0 / 1024 / Math.Max(0.5, sw.Elapsed.TotalSeconds);
                    bar.Value = pct;
                    label.Text = $"{single.Name} · {pct:0.#}% · {mbps:0.#} MB/s";
                }
            }
            else
            {
                label.Text = $"打包 {entries.Count} 项…";
                var id = await Session.Client.CreateZipDownloadAsync(entries.Select(e => e.AbsolutePath), cts.Token);
                var zipName = $"文件闪传_{DateTime.Now:yyyyMMdd_HHmmss}.zip";
                var target = UniquePath(folder, zipName);
                using var stream = await Session.Client.DownloadZipStreamAsync(id, cts.Token);
                await using var fs = File.Create(target);
                var buffer = new byte[256 * 1024];
                int read; long total = 0;
                while ((read = await stream.ReadAsync(buffer, cts.Token)) > 0)
                {
                    await fs.WriteAsync(buffer.AsMemory(0, read), cts.Token);
                    total += read;
                    bar.IsIndeterminate = total < 512 * 1024;
                }
                bar.IsIndeterminate = false;
            }
            HideDialog(dialog);
            await InfoAsync("下载完成", $"已保存到 {folder}");
        }
        catch (OperationCanceledException)
        {
            HideDialog(dialog);
        }
        catch (Exception ex)
        {
            HideDialog(dialog);
            await InfoAsync("下载失败", ex.Message);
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

    private async void DeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        var sel = SelectedEntries();
        if (sel.Count == 0 || Session is null) return;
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
            await LoadAsync();
        }
        catch (Exception ex)
        {
            await InfoAsync("删除失败", ex.Message);
        }
    }

    private async void RenameSelected_Click(object sender, RoutedEventArgs e)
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
            await LoadAsync();
        }
        catch (Exception ex)
        {
            await InfoAsync("重命名失败", ex.Message);
        }
    }

    // ---------- 复制 / 剪切 / 粘贴 ----------

    private void CopySelected_Click(object sender, RoutedEventArgs e)
    {
        _clipboard = SelectedEntries();
        _clipboardIsMove = false;
        UpdateCommands();
    }

    private void CutSelected_Click(object sender, RoutedEventArgs e)
    {
        _clipboard = SelectedEntries();
        _clipboardIsMove = true;
        UpdateCommands();
    }

    private async void Paste_Click(object sender, RoutedEventArgs e)
    {
        if (Session is null || _clipboard.Count == 0) return;
        var dest = _currentPath;
        if (string.IsNullOrEmpty(dest) || _category is not null) return;
        try
        {
            foreach (var item in _clipboard)
            {
                if (item.AbsolutePath == dest) continue;
                var action = await CopyMoveOneAsync(item, dest);
                if (action == 3) break;   // 停止
            }
            _clipboard.Clear();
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
                await Session!.Client.CopyMoveAsync(item.AbsolutePath, dest, action, _clipboardIsMove);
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
                action = r switch
                {
                    ContentDialogResult.Primary => 1,
                    ContentDialogResult.Secondary => 2,
                    _ => -1
                };
                if (r == ContentDialogResult.None) return 3;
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

    private async void Page_DragOver(object sender, DragEventArgs e)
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
                });
                await Session.Client.UploadFileAsync(p, target, null, prog, cts.Token);
            }
            HideDialog(dialog);
            await LoadAsync();
        }
        catch (OperationCanceledException) { HideDialog(dialog); }
        catch (Exception ex)
        {
            HideDialog(dialog);
            await InfoAsync("上传失败", ex.Message);
        }
    }
}
