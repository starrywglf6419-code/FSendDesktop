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

/// <summary>消息页（原文本消息）：支持文本与多媒体（文件传输助手逻辑：粘贴/加号附件）。</summary>
public sealed partial class MessagesPage : Page
{
    private readonly List<long> _knownIds = new();
    private int _pendingCount;

    private MainWindow? Owner => WindowHelper.FindOwnerWindow(this);
    private DeviceSession? Session => Owner?.Session;

    public MessagesPage()
    {
        InitializeComponent();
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
            _knownIds.Clear();
            var items = list?.MessageList ?? new();
            foreach (var m in items)
            {
                _knownIds.Add(m.Id);
                AddMessageRow(m, scroll: false);
            }
            ScrollToEnd();
        }
        catch { }
    }

    private static Brush PcBrush() => Application.Current.Resources.TryGetValue("AppAccentSoftBrush", out var v)
        ? (Brush)v : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private static Brush PhoneBrush() => Application.Current.Resources.TryGetValue("AppSurfaceBrush", out var v)
        ? (Brush)v : new SolidColorBrush(Microsoft.UI.Colors.White);

    private void AddMessageRow(MessageItem m, bool scroll = true)
    {
        bool fromPc = m.From == "pc";
        var body = new StackPanel { Spacing = 4 };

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
            body.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 10,
                Children =
                {
                    new Border
                    {
                        Width = 38, Height = 38, CornerRadius = new CornerRadius(8),
                        Background = PcBrush(),
                        Child = new FontIcon { Glyph = "\uE8B9", FontSize = 16, Foreground = AppAccentBrush() }
                    },
                    new TextBlock
                    {
                        Text = $"{m.FileName ?? "文件"}（{FileItemVM.FormatSize(m.FileSize)}）",
                        VerticalAlignment = VerticalAlignment.Center,
                        MaxWidth = 320,
                        TextWrapping = TextWrapping.Wrap,
                    }
                }
            });
        }

        var meta = new TextBlock
        {
            Text = (fromPc ? "我" : "手机") + " · " + (m.FormattedDate ?? "")
                   + (m.Type == 1 ? (m.UploadFinished == false ? " · 传输中" : " · 已完成") : ""),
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
            MaxWidth = 420,
            Child = body
        };

        // 文件消息可点击下载（服务器端已有路径时）
        if (m.Type == 1 && !string.IsNullOrEmpty(m.RemoteFilePath))
        {
            bubble.Tapped += async (_, _) => await TransferHelper.DownloadOneAsync(Session, new FileEntry
            {
                AbsolutePath = m.RemoteFilePath!,
                Name = m.FileName ?? "file",
                Size = m.FileSize
            }, XamlRoot);
            bubble.Tag = "clickable";
        }

        var host = new Grid { Children = { bubble } };
        MsgList.Children.Add(host);
        if (scroll) ScrollToEnd();
    }

    private static Brush AppAccentBrush() => Application.Current.Resources.TryGetValue("AppAccentBrush", out var v)
        ? (Brush)v : new SolidColorBrush(Microsoft.UI.Colors.Gray);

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
        if (e.Key == Windows.System.VirtualKey.Enter && DeviceSessionConnected())
        {
            e.Handled = true;
            await SendCurrentAsync();
        }
        // Ctrl+V 粘贴多媒体
        if (e.Key == Windows.System.VirtualKey.V
            && Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
        {
            await PasteAttachmentAsync();
        }
    }

    private bool DeviceSessionConnected() => Session is not null;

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
            // 立即重建（服务器广播可能稍慢），WS 到达后防抖重建再去重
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

    private async Task PasteAttachmentAsync()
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
                using var src = await streamRef.OpenReadAsync();
                using var fs = File.Create(tmp);
                using var reader = new DataReader(src);
                await reader.LoadAsync((uint)src.Size);
                var buf = new byte[src.Size];
                reader.ReadBytes(buf);
                await fs.WriteAsync(buf);
                await SendFilesAsync(new List<string> { tmp });
                return;
            }
            AddSystemRow("剪贴板里没有可发送的文件或图片");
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
                var sw = System.Diagnostics.Stopwatch.StartNew();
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
