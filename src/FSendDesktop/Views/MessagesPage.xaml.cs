using FSendDesktop.Infrastructure;
using FSendDesktop.Models;
using FSendDesktop.Services;
using FSendDesktop.ViewModels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;

namespace FSendDesktop.Views;

/// <summary>消息页（原文本消息）：文本 + 多媒体（文件传输助手逻辑），气泡媒体可点击预览。</summary>
public sealed partial class MessagesPage : Page
{
    private MainWindow? Owner => WindowHelper.FindOwnerWindow(this);
    private DeviceSession? Session => Owner?.Session;
    private DeviceSession? _subscribedSession;
    private string? _deviceKey;
    private List<MessageItem> _currentMessages = new();
    private CancellationTokenSource? _pageCts;
    private bool _isUnloaded;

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
        _isUnloaded = false;
        _pageCts?.Cancel();
        _pageCts?.Dispose();
        _pageCts = new CancellationTokenSource();

        if (Session is null)
        {
            ConnText.Text = "未连接设备";
            AddSystemRow("先在「连接」页选择设备");
            return;
        }
        var s = Session;
        _subscribedSession = s;
        _deviceKey = MessageCache.GetDeviceKey(s);

        s.MessageReceived += OnMessageReceived;
        s.MessageUpdated += OnMessageUpdated;
        s.MessageDeleted += OnMessageDeleted;
        s.MessagesCleared += OnMessagesCleared;
        s.ConnectedChanged += OnConnectedChanged;
        OnConnectedChanged(s.IsConnected);

        // 1) 立即同步加载本地缓存并渲染（零等待秒显历史消息）
        var cached = MessageCache.Load(_deviceKey);
        if (cached.Count > 0)
        {
            _currentMessages = DeduplicateMessages(cached);
            RenderMessages(_currentMessages);
        }

        // 2) 后台静默向手机拉取最新消息，仅在有新增/变化时更新 UI 并回写缓存
        await RefreshFromServerAsync(s, _pageCts.Token);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isUnloaded = true;
        _pageCts?.Cancel();
        _pageCts?.Dispose();
        _pageCts = null;

        if (_rebuildTimer is not null)
        {
            _rebuildTimer.Stop();
            _rebuildTimer = null;
        }
        if (_toastTimer is not null)
        {
            _toastTimer.Stop();
            _toastTimer = null;
        }

        if (_subscribedSession is { } s)
        {
            s.MessageReceived -= OnMessageReceived;
            s.MessageUpdated -= OnMessageUpdated;
            s.MessageDeleted -= OnMessageDeleted;
            s.MessagesCleared -= OnMessagesCleared;
            s.ConnectedChanged -= OnConnectedChanged;
            _subscribedSession = null;
        }

        MsgList.Children.Clear();
        _currentMessages.Clear();
    }

    private void OnConnectedChanged(bool ok)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isUnloaded)
                ConnText.Text = ok ? $"已连接 {Session?.Info?.DeviceName}" : "重连中…";
        });
    }

    // WS 推送先即时更新本地缓存，再防抖向服务器对齐
    private void OnMessageReceived(MessageItem m) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_isUnloaded) return;
        UpsertCachedMessage(m);
        DebouncedRebuild();
    });
    private void OnMessageUpdated(MessageItem m) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_isUnloaded) return;
        UpsertCachedMessage(m);
        DebouncedRebuild();
    });
    private void OnMessageDeleted(long id) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_isUnloaded) return;
        if (_currentMessages.RemoveAll(x => x.Id == id) > 0 && _deviceKey is not null)
            _ = MessageCache.SaveAsync(_deviceKey, _currentMessages);
        DebouncedRebuild();
    });
    private void OnMessagesCleared() => DispatcherQueue.TryEnqueue(() =>
    {
        if (_isUnloaded) return;
        _currentMessages.Clear();
        if (_deviceKey is not null)
            MessageCache.Clear(_deviceKey);
        DebouncedRebuild();
    });

    private DispatcherQueueTimer? _rebuildTimer;
    private DispatcherQueueTimer? _toastTimer;
    private void DebouncedRebuild()
    {
        if (_isUnloaded) return;
        if (_rebuildTimer is null)
        {
            _rebuildTimer = DispatcherQueue.CreateTimer();
            _rebuildTimer.Interval = TimeSpan.FromMilliseconds(250);
            _rebuildTimer.Tick += (_, _) => { _rebuildTimer?.Stop(); _ = RebuildAsync(); };
        }
        else
        {
            _rebuildTimer.Stop();
        }
        _rebuildTimer.Start();
    }

    private Task RebuildAsync()
    {
        if (_isUnloaded || Session is not { } s) return Task.CompletedTask;
        return RefreshFromServerAsync(s, _pageCts?.Token ?? CancellationToken.None);
    }

    private async Task RefreshFromServerAsync(DeviceSession s, CancellationToken ct)
    {
        try
        {
            var list = await s.Client.GetMessageListAsync(ct);
            if (ct.IsCancellationRequested || _isUnloaded || list is null) return;

            var incoming = DeduplicateMessages(list.MessageList ?? new());
            if (AreMessagesEqual(_currentMessages, incoming) && MsgList.Children.Count > 0)
                return;

            _currentMessages = incoming;
            RenderMessages(incoming);

            if (_deviceKey is not null)
                _ = MessageCache.SaveAsync(_deviceKey, incoming);
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private void RenderMessages(IReadOnlyList<MessageItem> items)
    {
        MsgList.Children.Clear();
        foreach (var m in items) AddMessageRow(m, scroll: false);
        ScrollToEnd();
    }

    private void UpsertCachedMessage(MessageItem m)
    {
        if (m.Id > 0)
        {
            var idx = _currentMessages.FindIndex(x => x.Id == m.Id);
            if (idx >= 0)
                _currentMessages[idx] = m;
            else
                _currentMessages.Add(m);
        }
        else
        {
            _currentMessages.Add(m);
        }

        if (_deviceKey is not null)
            _ = MessageCache.SaveAsync(_deviceKey, _currentMessages);
    }

    private static List<MessageItem> DeduplicateMessages(IReadOnlyList<MessageItem> source)
    {
        if (source.Count <= 1) return source.ToList();
        var result = new List<MessageItem>(source.Count);
        var idToIndex = new Dictionary<long, int>();
        foreach (var item in source)
        {
            if (item.Id > 0 && idToIndex.TryGetValue(item.Id, out var existingIdx))
            {
                result[existingIdx] = item;
            }
            else
            {
                if (item.Id > 0) idToIndex[item.Id] = result.Count;
                result.Add(item);
            }
        }
        return result;
    }

    private static bool AreMessagesEqual(IReadOnlyList<MessageItem> a, IReadOnlyList<MessageItem> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            var x = a[i];
            var y = b[i];
            if (x.Id != y.Id
                || x.Type != y.Type
                || x.FileSize != y.FileSize
                || x.Timestamp != y.Timestamp
                || x.UploadFinished != y.UploadFinished
                || !string.Equals(x.From, y.From, StringComparison.Ordinal)
                || !string.Equals(x.Text, y.Text, StringComparison.Ordinal)
                || !string.Equals(x.FileName, y.FileName, StringComparison.Ordinal)
                || !string.Equals(x.RemoteFilePath, y.RemoteFilePath, StringComparison.Ordinal)
                || !string.Equals(x.FormattedDate, y.FormattedDate, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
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
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        UIElement? mediaTapTarget = null;
        MenuFlyout? bubbleContextFlyout = null;

        if (m.Type == 0)
        {
            var fullText = m.Text ?? "";
            var textBlock = BuildSelectableMessageText(fullText);
            body.Children.Add(textBlock);

            var copyBtn = CreateBubbleActionButton("复制", "\uE8C8");
            copyBtn.Click += async (_, _) =>
            {
                if (await CopyTextWithFeedbackAsync(fullText, "已复制全文"))
                    ShowButtonCopiedFeedback(copyBtn, "复制", "\uE8C8");
            };
            actions.Children.Add(copyBtn);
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
                LoadBubbleThumb((Image)preview.Child, m, _pageCts?.Token ?? CancellationToken.None);
                mediaTapTarget = preview;
            }
            else
            {
                var fileRow = new StackPanel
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
                };
                body.Children.Add(fileRow);
                mediaTapTarget = fileRow;
            }

            bool readyToCopy = !string.IsNullOrEmpty(m.RemoteFilePath) && m.UploadFinished != false;
            if (readyToCopy)
            {
                var copyLabel = isImage ? "复制图片" : "复制文件";
                var copyGlyph = isImage ? "\uE91B" : "\uE8C8";
                var copyMediaBtn = CreateBubbleActionButton(copyLabel, copyGlyph);
                copyMediaBtn.Click += async (_, _) => await CopyMediaMessageAsync(m, isImage, copyMediaBtn, copyLabel, copyGlyph);
                actions.Children.Add(copyMediaBtn);

                var copyPathBtn = CreateBubbleActionButton("复制路径", "\uE71B");
                copyPathBtn.Click += async (_, _) =>
                {
                    if (await CopyTextWithFeedbackAsync(m.RemoteFilePath!, "已复制路径"))
                        ShowButtonCopiedFeedback(copyPathBtn, "复制路径", "\uE71B");
                };
                actions.Children.Add(copyPathBtn);

                bubbleContextFlyout = BuildMediaContextFlyout(m, isImage, copyMediaBtn, copyLabel, copyGlyph);
            }
            else if (!string.IsNullOrEmpty(m.FileName))
            {
                var copyNameBtn = CreateBubbleActionButton("复制文件名", "\uE8C8");
                copyNameBtn.Click += async (_, _) =>
                {
                    if (await CopyTextWithFeedbackAsync(m.FileName!, "已复制文件名"))
                        ShowButtonCopiedFeedback(copyNameBtn, "复制文件名", "\uE8C8");
                };
                actions.Children.Add(copyNameBtn);
            }
        }

        var meta = new TextBlock
        {
            Text = (fromPc ? "我" : "手机") + " · " + (m.FormattedDate ?? "")
                   + (m.Type == 1 ? (m.UploadFinished == false ? " · 传输中" : fromPc ? " · 已发送" : " · 已完成") : ""),
            FontSize = 11,
            Opacity = 0.6,
            VerticalAlignment = VerticalAlignment.Center
        };
        var footer = new Grid { ColumnSpacing = 8 };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(meta, 0);
        Grid.SetColumn(actions, 1);
        footer.Children.Add(meta);
        footer.Children.Add(actions);
        body.Children.Add(footer);

        var bubble = new Border
        {
            Background = fromPc ? PcBrush() : PhoneBrush(),
            CornerRadius = new CornerRadius(12),
            BorderBrush = Application.Current.Resources.TryGetValue("AppStrokeBrush", out var sb) ? (Brush)sb : null,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 8, 12, 8),
            HorizontalAlignment = fromPc ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            MaxWidth = 440,
            Child = body,
            ContextFlyout = bubbleContextFlyout
        };

        // 媒体消息点击预览/下载仅绑定在媒体区域，避免误触底部复制按钮
        if (m.Type == 1 && !string.IsNullOrEmpty(m.RemoteFilePath) && mediaTapTarget is not null)
        {
            mediaTapTarget.Tapped += async (_, _) =>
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

    private TextBlock BuildSelectableMessageText(string fullText)
    {
        var tb = new TextBlock
        {
            Text = fullText,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 380,
            IsTextSelectionEnabled = true
        };

        var selectionFlyout = new CommandBarFlyout { AlwaysExpanded = false };
        var copySelBtn = new AppBarButton
        {
            Label = "复制选中",
            Icon = new FontIcon { Glyph = "\uE8C8" }
        };
        copySelBtn.Click += async (_, _) =>
        {
            var sel = tb.SelectedText;
            selectionFlyout.Hide();
            if (!string.IsNullOrEmpty(sel))
                await CopyTextWithFeedbackAsync(sel, "已复制选中文字");
        };
        var copyAllBtn = new AppBarButton
        {
            Label = "复制全文",
            Icon = new FontIcon { Glyph = "\uE8A7" }
        };
        copyAllBtn.Click += async (_, _) =>
        {
            selectionFlyout.Hide();
            await CopyTextWithFeedbackAsync(fullText, "已复制全文");
        };
        var selectAllBtn = new AppBarButton
        {
            Label = "全选",
            Icon = new FontIcon { Glyph = "\uE8B3" }
        };
        selectAllBtn.Click += (_, _) => tb.SelectAll();

        selectionFlyout.PrimaryCommands.Add(copySelBtn);
        selectionFlyout.PrimaryCommands.Add(copyAllBtn);
        selectionFlyout.PrimaryCommands.Add(selectAllBtn);
        tb.SelectionFlyout = selectionFlyout;

        var ctxMenu = new MenuFlyout();
        var ctxCopySel = new MenuFlyoutItem { Text = "复制选中文字", Icon = new FontIcon { Glyph = "\uE8C8" } };
        ctxCopySel.Click += async (_, _) =>
        {
            if (!string.IsNullOrEmpty(tb.SelectedText))
                await CopyTextWithFeedbackAsync(tb.SelectedText, "已复制选中文字");
        };
        var ctxCopyAll = new MenuFlyoutItem { Text = "复制全文", Icon = new FontIcon { Glyph = "\uE8A7" } };
        ctxCopyAll.Click += async (_, _) => await CopyTextWithFeedbackAsync(fullText, "已复制全文");
        var ctxSelectAll = new MenuFlyoutItem { Text = "全选", Icon = new FontIcon { Glyph = "\uE8B3" } };
        ctxSelectAll.Click += (_, _) => tb.SelectAll();
        ctxMenu.Items.Add(ctxCopySel);
        ctxMenu.Items.Add(ctxCopyAll);
        ctxMenu.Items.Add(new MenuFlyoutSeparator());
        ctxMenu.Items.Add(ctxSelectAll);
        ctxMenu.Opening += (_, _) => ctxCopySel.IsEnabled = !string.IsNullOrEmpty(tb.SelectedText);
        tb.ContextFlyout = ctxMenu;

        tb.PointerReleased += (_, e) =>
        {
            var pos = e.GetCurrentPoint(tb).Position;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!string.IsNullOrEmpty(tb.SelectedText) && !selectionFlyout.IsOpen)
                {
                    selectionFlyout.ShowAt(tb, new FlyoutShowOptions
                    {
                        Position = pos,
                        Placement = FlyoutPlacementMode.TopEdgeAlignedLeft,
                        ShowMode = FlyoutShowMode.Transient
                    });
                }
            });
        };

        tb.SelectionChanged += (_, _) =>
        {
            if (string.IsNullOrEmpty(tb.SelectedText) && selectionFlyout.IsOpen)
                selectionFlyout.Hide();
        };

        tb.KeyDown += async (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.C
                && Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
                    .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)
                && !string.IsNullOrEmpty(tb.SelectedText))
            {
                e.Handled = true;
                await CopyTextWithFeedbackAsync(tb.SelectedText, "已复制选中文字");
            }
        };

        return tb;
    }

    private MenuFlyout BuildMediaContextFlyout(MessageItem m, bool isImage, Button targetBtn, string defaultLabel, string defaultGlyph)
    {
        var menu = new MenuFlyout();
        var copyMedia = new MenuFlyoutItem
        {
            Text = defaultLabel,
            Icon = new FontIcon { Glyph = defaultGlyph }
        };
        copyMedia.Click += async (_, _) => await CopyMediaMessageAsync(m, isImage, targetBtn, defaultLabel, defaultGlyph);
        menu.Items.Add(copyMedia);

        if (!string.IsNullOrEmpty(m.RemoteFilePath))
        {
            var copyPath = new MenuFlyoutItem { Text = "复制路径", Icon = new FontIcon { Glyph = "\uE71B" } };
            copyPath.Click += async (_, _) => await CopyTextWithFeedbackAsync(m.RemoteFilePath!, "已复制路径");
            menu.Items.Add(copyPath);
        }
        if (!string.IsNullOrEmpty(m.FileName))
        {
            var copyName = new MenuFlyoutItem { Text = "复制文件名", Icon = new FontIcon { Glyph = "\uE8C8" } };
            copyName.Click += async (_, _) => await CopyTextWithFeedbackAsync(m.FileName!, "已复制文件名");
            menu.Items.Add(copyName);
        }
        return menu;
    }

    private static Button CreateBubbleActionButton(string label, string glyph)
    {
        return new Button
        {
            Padding = new Thickness(7, 3, 7, 3),
            MinHeight = 0,
            MinWidth = 0,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Content = BuildButtonContent(label, glyph)
        };
    }

    private static StackPanel BuildButtonContent(string label, string glyph) => new()
    {
        Orientation = Orientation.Horizontal,
        Spacing = 4,
        Children =
        {
            new FontIcon { Glyph = glyph, FontSize = 11, Opacity = 0.75 },
            new TextBlock { Text = label, FontSize = 11, Opacity = 0.8 }
        }
    };

    private async void ShowButtonCopiedFeedback(Button btn, string restoreLabel, string restoreGlyph)
    {
        btn.Content = BuildButtonContent("已复制", "\uE73E");
        try
        {
            await Task.Delay(1800, _pageCts?.Token ?? CancellationToken.None);
            if (!_isUnloaded)
                btn.Content = BuildButtonContent(restoreLabel, restoreGlyph);
        }
        catch (OperationCanceledException) { }
    }

    private void ShowCopyToast(string message)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            CopyToastText.Text = message;
            CopyToast.Visibility = Visibility.Visible;
            if (_toastTimer is null)
            {
                _toastTimer = DispatcherQueue.CreateTimer();
                _toastTimer.Interval = TimeSpan.FromMilliseconds(1600);
                _toastTimer.Tick += (_, _) =>
                {
                    _toastTimer?.Stop();
                    CopyToast.Visibility = Visibility.Collapsed;
                };
            }
            else
            {
                _toastTimer.Stop();
            }
            _toastTimer.Start();
        });
    }

    private async Task<bool> CopyTextWithFeedbackAsync(string text, string toastMsg)
    {
        var ok = await TrySetClipboardAsync(() =>
        {
            var pkg = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            pkg.SetText(text);
            return pkg;
        });
        if (ok) ShowCopyToast(toastMsg);
        return ok;
    }

    private async Task CopyMediaMessageAsync(MessageItem m, bool isImage, Button btn, string restoreLabel, string restoreGlyph)
    {
        if (Session is null || string.IsNullOrEmpty(m.RemoteFilePath)) return;
        btn.IsEnabled = false;
        btn.Content = BuildButtonContent("复制中…", "\uE895");
        try
        {
            var safeName = string.IsNullOrWhiteSpace(m.FileName) ? $"file_{m.Id}" : Path.GetFileName(m.FileName);
            var tmp = Path.Combine(Path.GetTempPath(), $"fsend_copy_{m.Id}_{safeName}");
            using (var net = await Session.Client.DownloadFileStreamAsync(m.RemoteFilePath))
            using (var fs = File.Create(tmp))
                await net.CopyToAsync(fs);

            var file = await StorageFile.GetFileFromPathAsync(tmp);
            var ok = await TrySetClipboardAsync(() =>
            {
                var pkg = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
                pkg.SetStorageItems(new List<IStorageItem> { file });
                if (isImage)
                    pkg.SetBitmap(RandomAccessStreamReference.CreateFromFile(file));
                return pkg;
            });

            if (ok)
            {
                ShowCopyToast(isImage ? "已复制图片" : "已复制文件");
                ShowButtonCopiedFeedback(btn, restoreLabel, restoreGlyph);
                return;
            }
        }
        catch (Exception ex)
        {
            AddSystemRow("复制失败：" + ex.Message);
        }
        finally
        {
            btn.IsEnabled = true;
        }
        btn.Content = BuildButtonContent(restoreLabel, restoreGlyph);
    }

    private async Task<bool> TrySetClipboardAsync(Func<DataPackage> buildPackage)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                var pkg = buildPackage();
                Clipboard.SetContent(pkg);
                Clipboard.Flush();
                return true;
            }
            catch (System.Runtime.InteropServices.COMException) when (attempt < 4)
            {
                await Task.Delay(40);
            }
            catch (Exception ex)
            {
                AddSystemRow("写入剪贴板失败：" + ex.Message);
                return false;
            }
        }
        AddSystemRow("剪贴板被其他程序占用，请重试");
        return false;
    }

    private async void LoadBubbleThumb(Image img, MessageItem m, CancellationToken ct)
    {
        if (Session is null || m.RemoteFilePath is null || ct.IsCancellationRequested) return;
        try
        {
            var stream = await ThumbLoader.Instance.GetAsync(
                Session.Client.BaseUrl, m.RemoteFilePath, m.Timestamp, ct);
            if (stream is null || ct.IsCancellationRequested || _isUnloaded) return;
            var bmp = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage { DecodePixelWidth = 360 };
            await bmp.SetSourceAsync(stream);
            if (ct.IsCancellationRequested || _isUnloaded) return;
            img.Source = bmp;
        }
        catch (OperationCanceledException) { }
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
        // Ctrl+V 粘贴多媒体/文件附件（纯文本交由 TextBox 原生处理，杜绝二次粘贴并支持光标处插入）
        if (e.Key == Windows.System.VirtualKey.V
            && Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
        {
            var content = Clipboard.GetContent();
            if (content.Contains(StandardDataFormats.Bitmap) || content.Contains(StandardDataFormats.StorageItems))
            {
                e.Handled = true;
                await HandlePasteAsync();
            }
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
                try
                {
                    using (var src = await streamRef.OpenReadAsync())
                    {
                        var decoder = await BitmapDecoder.CreateAsync(src);
                        var pixelData = await decoder.GetPixelDataAsync(
                            BitmapPixelFormat.Bgra8,
                            BitmapAlphaMode.Straight,
                            new BitmapTransform(),
                            ExifOrientationMode.RespectExifOrientation,
                            ColorManagementMode.ColorManageToSRgb);
                        var pixels = pixelData.DetachPixelData();

                        using var mem = new InMemoryRandomAccessStream();
                        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, mem);
                        encoder.SetPixelData(
                            BitmapPixelFormat.Bgra8,
                            BitmapAlphaMode.Straight,
                            decoder.OrientedPixelWidth,
                            decoder.OrientedPixelHeight,
                            decoder.DpiX > 0 ? decoder.DpiX : 96,
                            decoder.DpiY > 0 ? decoder.DpiY : 96,
                            pixels);
                        await encoder.FlushAsync();
                        mem.Seek(0);

                        using var fs = File.Create(tmp);
                        using var netStream = mem.AsStreamForRead();
                        await netStream.CopyToAsync(fs);
                    }

                    if (!File.Exists(tmp) || new FileInfo(tmp).Length == 0)
                    {
                        AddSystemRow("剪贴板里没有可用的图像数据");
                        return;
                    }
                    await SendFilesAsync(new List<string> { tmp });
                }
                finally
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                }
                return;
            }
            // 纯文本（右键菜单触发）→ 插入至光标或替换选区
            if (content.Contains(StandardDataFormats.Text))
            {
                var text = await content.GetTextAsync();
                if (!string.IsNullOrEmpty(text))
                {
                    var sel = InputBox.SelectionStart;
                    InputBox.SelectedText = text;
                    InputBox.SelectionStart = sel + text.Length;
                    InputBox.SelectionLength = 0;
                }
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

        bool sentByShortcut = false;
        ContentDialog? dialog = null;

        box.KeyDown += (_, ke) =>
        {
            if (ke.Key == Windows.System.VirtualKey.Enter
                && Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
                    .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
            {
                ke.Handled = true;
                if (sentByShortcut) return;
                sentByShortcut = true;
                dialog?.Hide();
            }
        };

        dialog = new ContentDialog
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
        if (sentByShortcut || result == ContentDialogResult.Primary)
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
            _currentMessages.Clear();
            if (_deviceKey is not null)
                MessageCache.Clear(_deviceKey);
            MsgList.Children.Clear();
        }
        catch (Exception ex)
        {
            AddSystemRow("清空失败：" + ex.Message);
        }
    }
}
