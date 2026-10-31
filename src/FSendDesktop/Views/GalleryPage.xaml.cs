using System.Collections.ObjectModel;
using FSendDesktop.Infrastructure;
using FSendDesktop.Models;
using FSendDesktop.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

namespace FSendDesktop.Views;

/// <summary>图库页：相册聚合首屏 → 相册内容网格 → 点开媒体查看器。</summary>
public sealed partial class GalleryPage : Page
{
    public ObservableCollection<AlbumEntry> Albums { get; } = new();
    public ObservableCollection<FileEntry> Photos { get; } = new();

    private AlbumEntry? _currentAlbum;
    private readonly SemaphoreSlim _thumbGate = new(4);

    private MainWindow? Owner => WindowHelper.FindOwnerWindow(this);
    private DeviceSession? Session => Owner?.Session;

    public GalleryPage()
    {
        InitializeComponent();
        AlbumStrip.ItemsSource = Albums;
        PhotoGrid.ItemsSource = Photos;
        Loaded += async (_, _) => await LoadAlbumsAsync();
    }

    private async Task LoadAlbumsAsync()
    {
        if (Session is null) return;
        try
        {
            var r = await Session.Client.ListAlbumsAsync();
            Albums.Clear();
            foreach (var a in (r?.Children ?? new()).Where(a => !a.IsFolder))
                Albums.Add(a);
            ShowAlbumStrip(Albums.Count > 0);
            if (Photos.Count == 0 && Albums.Count > 0) await OpenAlbumAsync(Albums[0]);
            // 模板实例化后按需加载相册封面
            _ = DispatcherQueue.TryEnqueue(async () =>
            {
                await Task.Delay(150);
                LoadVisibleAlbumCovers();
            });
        }
        catch (Exception ex)
        {
            Log.Write("Gallery", ex.Message);
        }
    }

    private void LoadVisibleAlbumCovers()
    {
        if (Session is null) return;
        var count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(AlbumStrip);
        for (int i = 0; i < count; i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(AlbumStrip, i);
            var btn = FindDescendant<Button>(child);
            if (btn?.DataContext is AlbumEntry album) LoadAlbumCover(btn, album);
        }
    }

    private void ShowAlbumStrip(bool show)
    {
        AlbumStripHost.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        BackButton.Visibility = _currentAlbum is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void AlbumStrip_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.DataContext is not AlbumEntry album) return;
        await OpenAlbumAsync(album);
    }

    private async Task OpenAlbumAsync(AlbumEntry album)
    {
        if (Session is null) return;
        _currentAlbum = album;
        TitleText.Text = album.DisplayName;
        ShowAlbumStrip(true);
        BackButton.Visibility = Visibility.Visible;
        Photos.Clear();
        try
        {
            var r = await Session.Client.ListAlbumPhotosAsync(album.Path);
            foreach (var c in (r?.Children ?? new()).Where(c => !c.IsFolder))
                Photos.Add(c);
        }
        catch (Exception ex)
        {
            Log.Write("Gallery.Open", ex.Message);
        }
    }

    private void AlbumStrip_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is not AlbumEntry album) return;
        var btn = FindDescendant<Button>(args.ItemContainer);
        if (btn is not null) LoadAlbumCover(btn, album);
    }

    private async void Back_Click(object sender, RoutedEventArgs e)
    {
        _currentAlbum = null;
        TitleText.Text = "图库";
        Photos.Clear();
        BackButton.Visibility = Visibility.Collapsed;
        await LoadAlbumsAsync();
    }

    private async void PhotoGrid_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not FileEntry entry || Session is null) return;
        await MediaViewerWindow.LaunchAsync(Session, Photos.ToList(), entry);
    }

    // ---------- 缩略图（ContainerContentChanging 标准模式） ----------

    private void PhotoGrid_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is not FileEntry entry || Session is null) return;
        var root = FindDescendant<Grid>(args.ItemContainer);
        if (root is null) return;
        var img = FindDescendant<Image>(root);
        var badge = FindDescendant<FontIcon>(root);
        if (img is null) return;

        bool isVideo = Path.GetExtension(entry.Name).ToLowerInvariant() is ".mp4" or ".mkv" or ".mov" or ".avi" or ".webm" or ".3gp" or ".m4v";
        if (badge is not null) badge.Visibility = isVideo ? Visibility.Visible : Visibility.Collapsed;

        if (isVideo || (!FileIcons.IsImage(entry.Name) && !isVideo))
        {
            // 视频/其他文件：官方行为=显示图标，不下载原图
            img.Tag = null;
            img.Source = null;
            return;
        }
        LoadThumbInto(img, entry);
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

    private void Thumb_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is Image img) { img.Tag = null; img.Source = null; }
    }

    /// <summary>相册封面：取相册里第一张图片（跳过视频，官方行为）。</summary>
    private async void LoadAlbumCover(Button btn, AlbumEntry album)
    {
        if (Session is null) return;
        var img = FindDescendant<Image>(btn);
        if (img is null || img.Tag as string == album.Path) return;
        try
        {
            var r = await Session.Client.ListAlbumPhotosAsync(album.Path);
            var first = (r?.Children ?? new()).Where(c => !c.IsFolder && FileIcons.IsImage(c.Name)).FirstOrDefault();
            if (first is null || img.Tag as string == album.Path) return;
            await _thumbGate.WaitAsync();
            var stream = await ThumbLoader.Instance.GetAsync(Session.Client.BaseUrl, first.AbsolutePath, first.UpdateTimestamp, CancellationToken.None);
            if (stream is null) return;
            var bmp = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
            await bmp.SetSourceAsync(stream);
            img.Tag = album.Path;
            img.Source = bmp;
        }
        catch { }
        finally { _thumbGate.Release(); }
    }
}
