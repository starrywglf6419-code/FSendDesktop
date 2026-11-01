using FSendDesktop.Infrastructure;
using FSendDesktop.Models;
using FSendDesktop.Services;
using FSendDesktop.ViewModels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;

namespace FSendDesktop.Views;

/// <summary>消息页（原文本消息）：文本 + 多媒体（文件传输助手逻辑），气泡媒体可点击预览。</summary>
public sealed partial class MessagesPage : Page
{
    private MainWindow? Owner => WindowHelper.FindOwnerWindow(this);
    private DeviceSession? Session => Owner?.Session;

    public MessagesPage()
    {
        InitializeComponent();
        // 输入框右键菜单（WinUI TextBox 默认没有）
        var menu = new MenuFlyout();
        var paste = new MenuFlyoutItem { Text = "粘贴附件 / 文本" };
        paste.Click += async (_, _) => await HandlePasteAsync();
        menu.Items.Add(paste);
        var selectAll = new MenuFlyoutItem { Text = "全选" };
        selectAll.Click += (_, _) => InputBox.SelectAll();
        menu.Items.Add(selectAll);
        var clearMenu = new MenuFlyoutItem { Text = "清空输入" };
        clearMenu.Click += (_, _) => InputBox.Text = "";
        menu.Items.Add(clearMenu);
        InputBox.ContextFlyout = menu;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (Session is null)
        {
            ConnText.Text = "未连接设备";
            AddSystemRow("先在「连接」页选择设备");
            return;
        }
        var s = Session;
        s.MessageReceived += OnMessageReceived;
        s.MessageUpdated += OnMessageUpdated;
        s.MessageDeleted += OnMessageDeleted;
        s.MessagesCleared += OnMessagesCleared;
        s.ConnectedChanged += OnConnectedChanged;
        OnConnectedChanged(s.IsConnected);

        await RebuildAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (Session is not { } s) return;
        s.MessageReceived -= OnMessageReceived;
        s.MessageUpdated -= OnMessageUpdated;
        s.MessageDeleted -= OnMessageDeleted;
        s.MessagesCleared -= OnMessagesCleared;
        s.ConnectedChanged -= OnConnectedChanged;
    }

    private void OnConnectedChanged(bool ok)
    {
        DispatcherQueue.TryEnqueue(() =>
            ConnText.Text = ok ? $"已连接 {Session?.Info?.DeviceName}" : "重连中…");
    }

    // WS 推送统一走防抖重建（服务器是唯一事实源）
    private void OnMessageReceived(MessageItem m) => DispatcherQueue.TryEnqueue(DebouncedRebuild);
    private void OnMessageUpdated(MessageItem m) => DispatcherQueue.TryEnqueue(DebouncedRebuild);
    private void OnMessageDeleted(long id) => DispatcherQueue.TryEnqueue(DebouncedRebuild);
    private void OnMessagesCleared() => DispatcherQueue.TryEnqueue(DebouncedRebuild);

    private DispatcherQueueTimer? _rebuildTimer;
    private void DebouncedRebuild()
    {
        _rebuildTimer?.Stop();
        _rebuildTimer = DispatcherQueue.CreateTimer();
        _rebuildTimer.Interval = TimeSpan.FromMilliseconds(250);
        _rebuildTimer.Tick += (_, _) => { _rebuildTimer?.Stop(); _ = RebuildAsync(); };
        _rebuildTimer.Start();
    }

    private async Task RebuildAsync()
    {
        if (Session is not { } s) return;
        try
        {
            var list = await s.Client.GetMessageListAsync();
            MsgList.Children.Clear();
            var items = list?.MessageList ?? new();
            foreach (var m in items) AddMessageRow(m, scroll: false);
            ScrollToEnd();
        }
        catch { }
    }

    private static Brush PcBrush() => Application.Current.Resources.TryGetValue("AppAccentSoftBrush", out var v)
        ? (Brush)v : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private static Brush PhoneBrush() => Application.Current.Resources.TryGetValue("AppSurfaceBrush", out var v)
        ? (Brush)v : new SolidColorBrush(Microsoft.UI.Colors.White);
    private static Brush AccentBrush() => Application.Current.Resources.TryGetValue("AppAccentBrush", out var v)
        ? (Brush)v : new SolidColorBrush(Microsoft.UI.Colors.Gray);

    private void AddMessageRow(MessageItem m, bool scroll = true)
    {
        bool fromPc = m.From == "pc";
        var body = new StackPanel { Spacing = 6 };

        if (m.Type == 0)
        {
            body.Children.Add(new TextBlock
            {
                Text = m.Text ?? "",
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 380,
            });
        }
        else
        {
            // 多媒体消息：图片直接渲染预览缩略图；视频/音频/其他显示图标行
            var isImage = !string.IsNullOrEmpty(m.FileName) && FileIcons.IsImage(m.FileName);
            var isVideo = !string.IsNullOrEmpty(m.FileName) && Path.GetExtension(m.FileName).ToLowerInvariant()
                is ".mp4" or ".mkv" or ".mov" or ".avi" or ".webm" or ".3gp" or ".m4v";

            if (isImage && m.RemoteFilePath is { Length: > 0 })
            {
                var preview = new Border
                {
                    Width = 240, Height = 160, CornerRadius = new CornerRadius(8),
                    Background = PhoneBrush(),
                    Child = new Image { Stretch = Stretch.UniformToFill }
                };
                body.Children.Add(preview);
                LoadBubbleThumb((Image)preview.Child, m);
            }
            else
            {
                body.Children.Add(new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 10,
                    Children =
                    {
                        new Border
                        {
                            Width = 44, Height = 44, CornerRadius = new CornerRadius(8),
                            Background = PcBrush(),
                            Child = new FontIcon
                            {
                                Glyph = isVideo ? "\uE714" : "\uE8B9",
                                FontSize = 18, Foreground = AccentBrush()
                            }
                        },
                        new TextBlock
                        {
                            Text = $"{m.FileName ?? "文件"}（{FileItemVM.FormatSize(m.FileSize)}）",
                            VerticalAlignment = VerticalAlignment.Center,
                            MaxWidth = 320, TextWrapping = TextWrapping.Wrap,
                        }
                    }
                });
            }
        }

        var meta = new TextBlock
        {
            Text = (fromPc ? "我" : "手机") + " · " + (m.FormattedDate ?? "")
                   + (m.Type == 1 ? (m.UploadFinished == false ? " · 传输中" : fromPc ? " · 已发送" : " · 已完成") : ""),
            FontSize = 11,
            Opacity = 0.6
        };
        body.Children.Add(meta);

        var bubble = new Border
        {
            Background = fromPc ? PcBrush() : PhoneBrush(),
            CornerRadius = new CornerRadius(12),
            BorderBrush = Application.Current.Resources.TryGetValue("AppStrokeBrush", out var sb) ? (Brush)sb : null,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 8, 12, 8),
            HorizontalAlignment = fromPc ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            MaxWidth = 440,
            Child = body
        };

        // 媒体消息点击 → 查看器（服务器端已有路径时）
        if (m.Type == 1 && !string.IsNullOrEmpty(m.RemoteFilePath))
        {
            bubble.Tapped += async (_, _) =>
            {
                if (Session is null) return;
                var entry = new FileEntry
                {
                    AbsolutePath = m.RemoteFilePath!,
                    Name = m.FileName ?? "file",
                    Size = m.FileSize
                };
                if (FileIcons.IsMedia(entry.Name))
                    await MediaViewerWindow.LaunchAsync(Session, new List<FileEntry> { entry }, entry);
                else
                    await TransferHelper.DownloadOneAsync(Session, entry, XamlRoot);
            };
        }

        var host = new Grid { Children = { bubble } };
        MsgList.Children.Add(host);
        if (scroll) ScrollToEnd();
    }

    private async void LoadBubbleThumb(Image img, MessageItem m)
    {
        if (Session is null || m.RemoteFilePath is null) return;
        try
        {
            var stream = await ThumbLoader.Instance.GetAsync(
                Session.Client.BaseUrl, m.RemoteFilePath, m.Timestamp, CancellationToken.None);
            if (stream is null) return;
            var bmp = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
            await bmp.SetSourceAsync(stream);
            img.Source = bmp;
        }
        catch { }
    }

    private void AddSystemRow(string text)
    {
        MsgList.Children.Add(new TextBlock
        {
            Text = text,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.Gray),
            FontSize = 12
        });
    }

    private void ScrollToEnd()
    {
        MsgScroll.UpdateLayout();
        MsgScroll.ChangeView(null, MsgScroll.ScrollableHeight, null, disableAnimation: true);
    }

    private async void InputBox_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter && Session is not null)
        {
            e.Handled = true;
            await SendCurrentAsync();
        }
        // Ctrl+V 粘贴多媒体
        if (e.Key == Windows.System.VirtualKey.V
            && Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
        {
            await HandlePasteAsync();
        }
    }

    private async void Send_Click(object sender, RoutedEventArgs e) => await SendCurrentAsync();

    private async Task SendCurrentAsync()
    {
        var text = InputBox.Text.Trim();
        if (text.Length == 0) return;
        if (Session is not { } s)
        {
            AddSystemRow("未连接设备，无法发送");
            return;
        }
        try
        {
            SendButton.IsEnabled = false;
            await s.SendTextAsync(text);
            InputBox.Text = "";
            await RebuildAsync();
        }
        catch (Exception ex)
        {
            AddSystemRow("发送失败：" + ex.Message);
        }
        finally
        {
            SendButton.IsEnabled = true;
        }
    }

    // ---------- 多媒体附件（文件传输助手逻辑） ----------

    private async void Attach_Click(object sender, RoutedEventArgs e)
    {
        if (Session is null) return;
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));
        var files = await picker.PickMultipleFilesAsync();
        var paths = files.Where(f => f.Path is not null).Select(f => f.Path!).ToList();
        await SendFilesAsync(paths);
    }

    private async Task HandlePasteAsync()
    {
        if (Session is null) return;
        try
        {
            var content = Clipboard.GetContent();
            if (content.Contains(StandardDataFormats.StorageItems))
            {
                var items = await content.GetStorageItemsAsync();
                var paths = items.Where(i => i.Path is { Length: > 0 }).Select(i => i.Path).ToList();
                if (paths.Count > 0) { await SendFilesAsync(paths); return; }
            }
            if (content.Contains(StandardDataFormats.Bitmap))
            {
                var streamRef = await content.GetBitmapAsync();
                var tmp = Path.Combine(Path.GetTempPath(), $"fsend_paste_{DateTime.Now:HHmmssfff}.png");
                // 写完立即关闭句柄再发送：杀软扫描新文件时会短暂锁定，长持句柄会撞 "being used by another process"
                long written;
                using (var src = await streamRef.OpenReadAsync())
                using (var fs = File.Create(tmp))
                {
                    // 截图工具的位图流 Size 常为 0，不能按 src.Size 一次读——分块 Partial 读到流尽
                    using var reader = new DataReader(src);
                    reader.InputStreamOptions = InputStreamOptions.Partial;
                    var buf = new byte[64 * 1024];
                    uint loaded;
                    while ((loaded = await reader.LoadAsync((uint)buf.Length)) > 0)
                    {
                        var chunk = new byte[loaded];
                        reader.ReadBytes(chunk);
                        await fs.WriteAsync(chunk, 0, (int)loaded);
                    }
                    written = fs.Length;
                }
                if (written == 0)
                {
                    AddSystemRow("剪贴板里没有可用的图像数据");
                    return;
                }
                await SendFilesAsync(new List<string> { tmp });
                return;
            }
            // 纯文本 → 填入输入框
            if (content.Contains(StandardDataFormats.Text))
            {
                var text = await content.GetTextAsync();
                InputBox.Text += text;
            }
        }
        catch (Exception ex)
        {
            AddSystemRow("读取剪贴板失败：" + ex.Message);
        }
    }

    private async Task SendFilesAsync(List<string> paths)
    {
        if (Session is null || paths.Count == 0) return;
        foreach (var p in paths)
        {
            if (!File.Exists(p)) continue;
            var name = Path.GetFileName(p);
            var sys = AddProgressRow($"正在发送 {name}");
            try
            {
                await Session.Client.SendFileMessageAsync(p, new Progress<(long done, long total)>(x =>
                {
                    var pct = x.total > 0 ? x.done * 100.0 / x.total : 0;
                    UpdateProgressRow(sys, $"正在发送 {name} · {pct:0.#}%");
                }));
                UpdateProgressRow(sys, $"已发送 {name}");
                await RebuildAsync();
            }
            catch (Exception ex)
            {
                UpdateProgressRow(sys, $"发送 {name} 失败：{ex.Message}");
            }
        }
    }

    private TextBlock AddProgressRow(string text)
    {
        var tb = new TextBlock
        {
            Text = text,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.Gray),
            FontSize = 12
        };
        MsgList.Children.Add(tb);
        ScrollToEnd();
        return tb;
    }

    private void UpdateProgressRow(TextBlock tb, string text)
    {
        DispatcherQueue.TryEnqueue(() => { tb.Text = text; ScrollToEnd(); });
    }

    // ---------- 全屏输入 ----------

    private async void Expand_Click(object sender, RoutedEventArgs e) => await ShowFullInputAsync();

    private async Task ShowFullInputAsync()
    {
        var box = new TextBox
        {
            Text = InputBox.Text,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 300,
            Width = 880,   // ContentDialog 的 MaxWidth 资源对内容不生效，直接钉宽
            MaxLength = 4000,
            PlaceholderText = "输入消息…（Enter 换行，Ctrl+Enter 发送）"
        };
        var attachBtn = new Button
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 6,
                Children = { new FontIcon { Glyph = "\uE710", FontSize = 14 }, new TextBlock { Text = "添加附件" } }
            }
        };
        var clearBtn = new Button
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 6,
                Children = { new FontIcon { Glyph = "\uE711", FontSize = 14 }, new TextBlock { Text = "清空" } }
            }
        };
        var btnRow = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 8, 0, 0),
            Children = { attachBtn, clearBtn }
        };
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(box);
        panel.Children.Add(btnRow);

        var pendingFiles = new List<string>();
        attachBtn.Click += async (_, _) =>
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));
            var files = await picker.PickMultipleFilesAsync();
            pendingFiles.AddRange(files.Where(f => f.Path is not null).Select(f => f.Path!));
            attachBtn.Content = new TextBlock { Text = $"附件 {pendingFiles.Count} 个" };
        };
        clearBtn.Click += (_, _) => { box.Text = ""; pendingFiles.Clear(); attachBtn.Content = "添加附件"; };
        box.KeyDown += async (_, ke) =>
        {
            if (ke.Key == Windows.System.VirtualKey.Enter
                && Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
                    .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
            {
                ke.Handled = true;
                // 发送并关窗
                await SendFromFullInput(box.Text.Trim(), pendingFiles);
                try { (box.XamlRoot.Content as Grid)?.Children.Clear(); } catch { }
            }
        };

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "全屏输入",
            Content = panel,
            PrimaryButtonText = "发送",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        dialog.Resources["ContentDialogMaxWidth"] = 1100.0;   // 默认弹窗太窄，放宽容纳长文
        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary)
            await SendFromFullInput(box.Text.Trim(), pendingFiles);
    }

    private async Task SendFromFullInput(string text, List<string> files)
    {
        if (Session is not { } s) return;
        try
        {
            if (text.Length > 0) await s.SendTextAsync(text);
            await SendFilesAsync(files);
            InputBox.Text = "";
            await RebuildAsync();
        }
        catch (Exception ex)
        {
            AddSystemRow("发送失败：" + ex.Message);
        }
    }

    private void ClearInput_Click(object sender, RoutedEventArgs e) => InputBox.Text = "";

    private async void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (Session is not { } s) return;
        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "清空全部消息",
            Content = "手机上的消息也会被清空，且无法恢复。",
            PrimaryButtonText = "清空",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            await s.Client.DeleteAllMessagesAsync();
            MsgList.Children.Clear();
        }
        catch (Exception ex)
        {
            AddSystemRow("清空失败：" + ex.Message);
        }
    }
}
