using FSendDesktop.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FSendDesktop;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        SystemBackdrop = new MicaBackdrop() { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt };
        ExtendsContentIntoTitleBar = true;
        AppWindow.SetIcon("Assets/AppIcon.ico");
        var size = new Windows.Graphics.SizeInt32(1180, 780);
        AppWindow.Resize(size);
        ApplyTheme(AppSettings.ThemeMode);
        RootFrame.Navigate(typeof(Views.ConnectPage));
        Nav.SelectionChanged += Nav_SelectionChanged;
        DeviceSession.GlobalStatusChanged += OnGlobalStatus;
    }

    private bool _connBarDismissed;

    private void OnGlobalStatus(string message, bool connected)
    {
        App.UiQueue?.TryEnqueue(() =>
        {
            if (connected)
            {
                _connBarDismissed = false;
                ConnBar.Title = message;
                ConnBar.Message = "";
                ConnBar.Severity = Microsoft.UI.Xaml.Controls.InfoBarSeverity.Success;
                ConnBar.IsOpen = true;
                // 成功提示 3 秒后自动收起
                var t = DispatcherQueue.CreateTimer();
                t.Interval = TimeSpan.FromSeconds(3);
                t.Tick += (_, _) => { if (connected && ConnBar.Severity == Microsoft.UI.Xaml.Controls.InfoBarSeverity.Success) ConnBar.IsOpen = false; };
                t.Start();
            }
            else if (!_connBarDismissed)
            {
                ConnBar.Title = "连接状态";
                ConnBar.Message = message;
                ConnBar.Severity = Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning;
                ConnBar.IsOpen = true;
            }
        });
    }

    private void ConnBar_Closed(InfoBar sender, object args) => _connBarDismissed = true;

    /// <summary>应用主题（light/dark/system）。</summary>
    public static void ApplyTheme(string mode)
    {
        if (App.MainWindow?.Content is not FrameworkElement root) return;
        root.RequestedTheme = mode switch
        {
            "light" => ElementTheme.Light,
            "dark" => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
    }

    public void BringToFrontAndHandleActivation()
    {
        Activate();
        AppWindow.Show();
    }

    public void NavigateTo(string tag)
    {
        var item = Nav.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => (string?)i.Tag == tag);
        if (item is not null)
        {
            Nav.SelectedItem = item;
        }
    }

    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is not NavigationViewItem item) return;
        var tag = item.Tag as string;
        switch (tag)
        {
            case "connect":
                RootFrame.Navigate(typeof(Views.ConnectPage));
                break;
            case "files":
                RootFrame.Navigate(typeof(Views.FilesPage));
                break;
            case "messages":
                RootFrame.Navigate(typeof(Views.MessagesPage));
                break;
            case "received":
                RootFrame.Navigate(typeof(Views.ReceivedPage));
                break;
            case "settings":
                RootFrame.Navigate(typeof(Views.SettingsPage));
                break;
        }
    }
}
