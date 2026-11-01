using System.Collections.ObjectModel;
using FSendDesktop.Infrastructure;
using FSendDesktop.Models;
using FSendDesktop.Services;
using FSendDesktop.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

namespace FSendDesktop.Views;

/// <summary>独立搜索页：关键词 + 文件类型 + 修改日期 + 大小范围（官方 /search 全参数）。</summary>
public sealed partial class SearchPage : Page
{
    public ObservableCollection<FileItemVM> Items { get; } = new();
    private readonly SemaphoreSlim _thumbGate = new(4);

    /// <summary>从文件页搜索框跳转时预置的关键词。</summary>
    public static string? PendingKeyword { get; set; }

    private MainWindow? Owner => WindowHelper.FindOwnerWindow(this);
    private DeviceSession? Session => Owner?.Session;

    public SearchPage()
    {
        InitializeComponent();
        ResultGrid.ItemsSource = Items;
        Loaded += async (_, _) =>
        {
            if (PendingKeyword is { Length: > 0 } kw)
            {
                KeywordBox.Text = kw;
                PendingKeyword = null;
                await DoSearchAsync();
            }
        };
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
        EmptyText.Text = "输入条件开始搜索";
        EmptyText.Visibility = Visibility.Visible;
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
        LoadRing.IsActive = true;
        EmptyText.Visibility = Visibility.Collapsed;
        try
        {
            var r = await Session.Client.SearchAdvancedAsync(q);
            var children = r?.Children ?? new();
            if (r is { Code: not 0 }) throw new InvalidOperationException(r.Message);
            Items.Clear();
            foreach (var c in children) Items.Add(new FileItemVM(c));
            EmptyText.Text = Items.Count == 0 ? "没有匹配的结果" : $"找到 {Items.Count} 项";
            EmptyText.Visibility = Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            Log.Write("Search", ex.ToString());
            Items.Clear();
            EmptyText.Text = "搜索失败：" + ex.Message;
            EmptyText.Visibility = Visibility.Visible;
        }
        finally
        {
            LoadRing.IsActive = false;
        }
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
        if (entry is null) return;
        var menu = new Microsoft.UI.Xaml.Controls.MenuFlyout();
        if (entry.IsFolder)
        {
            var open = new Microsoft.UI.Xaml.Controls.MenuFlyoutItem { Text = "在文件页打开所在目录" };
            open.Click += (_, _) =>
            {
                var dir = entry.AbsolutePath[..entry.AbsolutePath.LastIndexOf('/')];
                if (Owner is { } w) { w.NavigateTo("files"); }
            };
            menu.Items.Add(open);
        }
        else
        {
            var dl = new Microsoft.UI.Xaml.Controls.MenuFlyoutItem { Text = "下载" };
            dl.Click += async (_, _) => await TransferHelper.DownloadOneAsync(Session, entry, XamlRoot);
            menu.Items.Add(dl);
        }
        menu.ShowAt((FrameworkElement)sender, e.GetPosition((FrameworkElement)sender));
    }

    // ---------- 缩略图 ----------

    private async void ThumbImage_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is not Image img) return;
        if (args.NewValue is not FileItemVM vm || vm.IsFolder || vm.Entry.IsApplication) return;
        if (!FileIcons.IsImage(vm.Entry.Name) || Session is null) return;
        var baseUrl = Session.Client.BaseUrl;
        var path = vm.Entry.AbsolutePath;
        img.Tag = path;
        img.Source = null;
        try
        {
            await _thumbGate.WaitAsync();
            if (img.Tag as string != path) return;
            var stream = await ThumbLoader.Instance.GetAsync(baseUrl, path, vm.Entry.UpdateTimestamp, CancellationToken.None);
            if (stream is null || img.Tag as string != path) return;
            var bmp = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
            await bmp.SetSourceAsync(stream);
            if (img.Tag as string == path) img.Source = bmp;
        }
        catch { }
        finally { _thumbGate.Release(); }
    }

    private void ThumbImage_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is Image img) { img.Tag = null; img.Source = null; }
    }
}
