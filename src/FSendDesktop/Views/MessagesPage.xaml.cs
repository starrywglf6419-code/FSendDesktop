using FSendDesktop.Models;
using FSendDesktop.Services;
using FSendDesktop.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FSendDesktop.Views;

public sealed partial class MessagesPage : Page
{
    public MessagesPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (DeviceSession.Current is null)
        {
            ConnText.Text = "未连接设备";
            AddSystemRow("先在「连接」页选择设备");
            return;
        }
        var s = DeviceSession.Current;
        s.MessageReceived += OnMessageReceived;
        s.MessageUpdated += OnMessageUpdated;
        s.MessageDeleted += OnMessageDeleted;
        s.MessagesCleared += OnMessagesCleared;
        s.ConnectedChanged += OnConnectedChanged;
        OnConnectedChanged(s.IsConnected);

        try
        {
            var list = await s.Client.GetMessageListAsync();
            foreach (var m in list?.MessageList ?? new()) AddMessageRow(m, scroll: false);
            ScrollToEnd();
        }
        catch { /* 列表拉取失败不阻塞 */ }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (DeviceSession.Current is not { } s) return;
        s.MessageReceived -= OnMessageReceived;
        s.MessageUpdated -= OnMessageUpdated;
        s.MessageDeleted -= OnMessageDeleted;
        s.MessagesCleared -= OnMessagesCleared;
        s.ConnectedChanged -= OnConnectedChanged;
    }

    private void OnConnectedChanged(bool ok)
    {
        DispatcherQueue.TryEnqueue(() =>
            ConnText.Text = ok ? $"已连接 {DeviceSession.Current?.Info?.DeviceName}" : "重连中…");
    }

    private void OnMessageReceived(MessageItem m) => DispatcherQueue.TryEnqueue(() => { AddMessageRow(m); ScrollToEnd(); });
    private void OnMessageUpdated(MessageItem m) => DispatcherQueue.TryEnqueue(() => RebuildAll(null));
    private void OnMessageDeleted(long id) => DispatcherQueue.TryEnqueue(() => RebuildAll(null));
    private void OnMessagesCleared() => DispatcherQueue.TryEnqueue(() => RebuildAll(null));

    private async void RebuildAll(MessageItem? _)
    {
        if (DeviceSession.Current is not { } s) return;
        try
        {
            var list = await s.Client.GetMessageListAsync();
            MsgList.Children.Clear();
            foreach (var m in list?.MessageList ?? new()) AddMessageRow(m, scroll: false);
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
        var bubbleText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 380,
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.Transparent)
        };
        bubbleText.Text = m.Type == 0
            ? (m.Text ?? "")
            : $"📄 {m.FileName ?? "文件"}（{FileItemVM.FormatSize(m.FileSize)}）";

        var meta = new TextBlock
        {
            Text = (fromPc ? "我" : "手机") + " · " + (m.FormattedDate ?? ""),
            FontSize = 11,
            Opacity = 0.6
        };

        var bubble = new Border
        {
            Background = fromPc ? PcBrush() : PhoneBrush(),
            CornerRadius = new CornerRadius(12),
            BorderBrush = Application.Current.Resources.TryGetValue("AppStrokeBrush", out var sb)
                ? (Brush)sb : null,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 8, 12, 8),
            HorizontalAlignment = fromPc ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            MaxWidth = 420,
            Child = new StackPanel { Spacing = 4, Children = { bubbleText, meta } }
        };

        var host = new Grid { Children = { bubble } };
        MsgList.Children.Add(host);
        if (scroll) ScrollToEnd();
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
        if (e.Key == Windows.System.VirtualKey.Enter && DeviceSession.Current is not null)
        {
            e.Handled = true;
            await SendCurrentAsync();
        }
    }

    private async void Send_Click(object sender, RoutedEventArgs e) => await SendCurrentAsync();

    private async Task SendCurrentAsync()
    {
        var text = InputBox.Text.Trim();
        if (text.Length == 0) return;
        if (DeviceSession.Current is not { } s)
        {
            AddSystemRow("未连接设备，无法发送");
            return;
        }
        try
        {
            SendButton.IsEnabled = false;
            await s.SendTextAsync(text);
            InputBox.Text = "";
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

    private async void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceSession.Current is not { } s) return;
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
