using System.Collections.ObjectModel;
using System.IO;
using FSendDesktop.Infrastructure;
using FSendDesktop.Models;
using FSendDesktop.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace FSendDesktop.Views;

/// <summary>相册页：官方 /album 协议的列表/新建/删除/重命名/内容浏览。</summary>
public sealed partial class AlbumsPage : Page
{
    public ObservableCollection<AlbumEntry> Albums { get; } = new();
    public ObservableCollection<FileEntry> AlbumPhotos { get; } = new();

    private AlbumEntry? _current;
    private readonly SemaphoreSlim _thumbGate = new(4);

    private MainWindow? Owner => WindowHelper.FindOwnerWindow(this);
    private DeviceSession? Session => Owner?.Session;

    public AlbumsPage()
    {
        InitializeComponent();
        AlbumGrid.ItemsSource = Albums;
        PhotoGrid.ItemsSource = AlbumPhotos;
        Loaded += async (_, _) => await LoadAsync();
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
        _current = entry;
        AlbumGrid.Visibility = Visibility.Collapsed;
        NewAlbumButton.Visibility = Visibility.Collapsed;
        DeleteButton.Visibility = Visibility.Collapsed;
        AlbumContent.Visibility = Visibility.Visible;
        AlbumTitle.Text = entry.DisplayName;
        AlbumCountText.Text = "";
        AlbumPhotos.Clear();
        ContentRing.IsActive = true;
        try
        {
            var photos = await Session.Client.ListAlbumPhotosAsync(entry.Path);
            var list = (photos?.Children ?? new()).Where(c => !c.IsFolder).ToList();
            AlbumCountText.Text = $"{list.Count} 项";
            foreach (var p in list) AlbumPhotos.Add(p);
        }
        catch (Exception ex)
        {
            Log.Write("Albums.Content", ex.Message);
            await Info("打开相册失败", ex.Message);
        }
        finally
        {
            ContentRing.IsActive = false;
        }
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        AlbumContent.Visibility = Visibility.Collapsed;
        AlbumPhotos.Clear();
        AlbumGrid.Visibility = Visibility.Visible;
        NewAlbumButton.Visibility = Visibility.Visible;
        DeleteButton.Visibility = Visibility.Visible;
        _current = null;
    }

    /// <summary>点照片/视频 → 查看器（预览条懒加载前后媒体）。</summary>
    private async void PhotoGrid_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not FileEntry entry || Session is null) return;
        var mediaList = AlbumPhotos.Where(c => FileIcons.IsMedia(c.Name)).ToList();
        if (!mediaList.Any(m => m.AbsolutePath == entry.AbsolutePath))
            mediaList.Add(entry);
        await MediaViewerWindow.LaunchAsync(Session, mediaList, entry);
    }

    /// <summary>相册内容右键 = 文件页同款菜单。</summary>
    private void PhotoGrid_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (Session is null) return;
        var entry = EntryFrom(e.OriginalSource);
        if (entry is null) return;
        var menu = FileMenu.Build(entry, Session, this, onChanged: null);
        menu.ShowAt((FrameworkElement)sender, e.GetPosition((FrameworkElement)sender));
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
        if (args.Item is not FileEntry entry || Session is null) return;
        var root = FindDescendant<Grid>(args.ItemContainer);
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
            if (img.Tag as string != entry.AbsolutePath) return;
            var stream = await ThumbLoader.Instance.GetAsync(baseUrl, entry.AbsolutePath, entry.UpdateTimestamp, CancellationToken.None);
            if (stream is null || img.Tag as string != entry.AbsolutePath) return;
            var bmp = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
            await bmp.SetSourceAsync(stream);
            if (img.Tag as string == entry.AbsolutePath) img.Source = bmp;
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
            var bmp = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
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
