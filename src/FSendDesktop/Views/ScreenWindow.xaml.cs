using FSendDesktop.Infrastructure;
using FSendDesktop.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FSendDesktop.Views;

/// <summary>屏幕投影：独立窗口加载官方 /screen 网页（与浏览器方案同源）。
/// 无 win32 额头；自动侦测投影流状态收起提示；官方网页弹窗自动关闭。</summary>
public sealed partial class ScreenWindow : Window
{
    private readonly DeviceSession _session;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _probeTimer;
    private bool _streamOpen;

    // 每 session 单例，避免重复开窗
    private static readonly Dictionary<string, ScreenWindow> Open = new();

    public ScreenWindow(DeviceSession session)
    {
        InitializeComponent();
        _session = session;
        Title = $"屏幕投影 · {session.Info?.DeviceName ?? "设备"}";
        SystemBackdrop = new MicaBackdrop() { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt };
        ExtendsContentIntoTitleBar = true;
        AppWindow.SetIcon("Assets/AppIcon.ico");
        // 手机竖屏比例（约 9:19.5）
        AppWindow.Resize(new Windows.Graphics.SizeInt32(500, 1080));
        var url = $"{session.Client.BaseUrl}/screen";
        Web.Source = new Uri(url);
        Web.CoreWebView2Initialized += (_, _) =>
        {
            // 官方网页的 alert 弹窗自动确认关闭（与横幅功能重复）
            Web.CoreWebView2.ScriptDialogOpening += (_, e) => e.Accept();
        };
        // 每 2 秒侦测投影流状态：开了自动收横幅，关了再提示
        _probeTimer = DispatcherQueue.CreateTimer();
        _probeTimer.Interval = TimeSpan.FromSeconds(2);
        _probeTimer.Tick += async (_, _) => await ProbeAsync();
        _probeTimer.Start();
        Closed += (_, _) => { _probeTimer.Stop(); Open.Remove(session.Device.ConnectUrl); };
    }

    private async Task ProbeAsync()
    {
        try
        {
            using var req = new System.Net.Http.HttpClient();
            req.Timeout = TimeSpan.FromSeconds(2);
            var body = await req.GetStringAsync($"{_session.Client.BaseUrl}/isScreenStreamOpen");
            var open = body.Contains("\"code\":0");
            if (open != _streamOpen)
            {
                _streamOpen = open;
                DispatcherQueue.TryEnqueue(() => Tip.IsOpen = !open);
            }
        }
        catch { /* 探测失败保持现状 */ }
    }

    private void Reload_Click(object sender, RoutedEventArgs e) => Web.Reload();

    public static void Launch(MainWindow owner)
    {
        if (owner.Session is not { } s) return;
        if (Open.TryGetValue(s.Device.ConnectUrl, out var existing))
        {
            existing.Activate();
            existing.AppWindow.Show();
            return;
        }
        var w = new ScreenWindow(s);
        Open[s.Device.ConnectUrl] = w;
        w.Activate();
    }
}
