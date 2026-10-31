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
        }
        catch (Exception ex)
        {
            Log.Write("Gallery", ex.Message);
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

    // ---------- 缩略图 ----------

    private async void Thumb_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is not Image img) return;
        if (args.NewValue is not FileEntry entry || Session is null) return;
        var baseUrl = Session.Client.BaseUrl;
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
        catch { }
        finally { _thumbGate.Release(); }
    }

    private void Thumb_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is Image img) { img.Tag = null; img.Source = null; }
    }

    private async void AlbumCover_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is not Image img) return;
        if (args.NewValue is not string albumPath || Session is null) return;
        var baseUrl = Session.Client.BaseUrl;
        img.Tag = albumPath;
        try
        {
            // 取相册目录第一张图片做封面
            var r = await Session.Client.ListAlbumPhotosAsync(albumPath);
            var first = (r?.Children ?? new()).Where(c => FileIcons.IsImage(c.Name) || c.Name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)).FirstOrDefault();
            if (first is null || img.Tag as string != albumPath) return;
            await _thumbGate.WaitAsync();
            var stream = await ThumbLoader.Instance.GetAsync(baseUrl, first.AbsolutePath, first.UpdateTimestamp, CancellationToken.None);
            if (stream is null || img.Tag as string != albumPath) return;
            var bmp = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
            await bmp.SetSourceAsync(stream);
            if (img.Tag as string == albumPath) img.Source = bmp;
        }
        catch { }
        finally { _thumbGate.Release(); }
    }
}
