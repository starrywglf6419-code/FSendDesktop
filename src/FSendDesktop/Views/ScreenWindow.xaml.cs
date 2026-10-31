using FSendDesktop.Services;
using Microsoft.UI.Xaml;

namespace FSendDesktop.Views;

/// <summary>屏幕投影：独立窗口加载官方 /screen 网页（与浏览器方案同源），窗口旋转/缩放自适应。</summary>
public sealed partial class ScreenWindow : Window
{
    private readonly DeviceSession _session;

    public ScreenWindow(DeviceSession session)
    {
        InitializeComponent();
        _session = session;
        Title = $"屏幕投影 · {session.Info?.DeviceName ?? "设备"}";
        AppWindow.SetIcon("Assets/AppIcon.ico");
        var size = new Windows.Graphics.SizeInt32(1000, 720);
        AppWindow.Resize(size);
        var url = $"{session.Client.BaseUrl}/screen";
        UrlText.Text = url;
        TitleText.Text = $"屏幕投影 · {session.Info?.DeviceName ?? "设备"}";
        Web.Source = new Uri(url);
    }

    private void Reload_Click(object sender, RoutedEventArgs e) => Web.Reload();

    public static void Launch(MainWindow owner)
    {
        if (owner.Session is { } s)
        {
            var w = new ScreenWindow(s);
            w.Activate();
        }
    }
}
