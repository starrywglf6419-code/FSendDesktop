using System.Runtime.InteropServices;
using FSendDesktop.Infrastructure;
using FSendDesktop.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using WinRT.Interop;

namespace FSendDesktop.Views;

/// <summary>屏幕投影：独立窗口加载官方 /screen 网页（与浏览器方案同源）。
/// 自定义标题栏（置顶/刷新按钮）；默认大尺寸；流开始后按视频真实比例自适应窗口。</summary>
public sealed partial class ScreenWindow : Window
{
    private readonly DeviceSession _session;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _probeTimer;
    private bool _streamOpen;
    private bool _pinned;
    private bool _aspectApplied;
    private bool _closed;
    private IntPtr _ownerHwnd;
    private long _launchGuardUntil;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    // 每 session 单例，避免重复开窗
    private static readonly Dictionary<string, ScreenWindow> Open = new();

    public ScreenWindow(DeviceSession session)
    {
        InitializeComponent();
        _session = session;
        Title = $"屏幕投影 · {session.Info?.DeviceName ?? "设备"}";
        SystemBackdrop = new MicaBackdrop() { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt };
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleRow);   // 标题行整条可拖动，按钮仍可点
        AppWindow.SetIcon("Assets/AppIcon.ico");

        // 默认尺寸：屏高 82%，按 9:20 手机比例推宽度（比旧的 500×1080 大得多）
        var wa = Microsoft.UI.Windowing.DisplayArea.Primary.WorkArea;
        var h = Math.Min((int)(wa.Height * 0.82), wa.Height - 24);
        var w = Math.Min((int)(h * 9.0 / 20.0) + 16, wa.Width / 2);
        AppWindow.Resize(new Windows.Graphics.SizeInt32(w, h));

        var url = $"{session.Client.BaseUrl}/screen";
        Web.Source = new Uri(url);
        Web.CoreWebView2Initialized += (_, _) =>
        {
            // 官方网页的 alert 弹窗自动确认关闭（与横幅功能重复）
            Web.CoreWebView2.ScriptDialogOpening += (_, e) => e.Accept();
        };
        // 每 2 秒侦测投影流状态：开了自动收横幅并做一次比例自适应，关了再提示
        _probeTimer = DispatcherQueue.CreateTimer();
        _probeTimer.Interval = TimeSpan.FromSeconds(2);
        _probeTimer.Tick += async (_, _) => await ProbeAsync();
        _probeTimer.Start();
        Activated += OnWindowActivated;
        Closed += (_, _) =>
        {
            _closed = true;
            _launchGuardUntil = 0;
            _ownerHwnd = IntPtr.Zero;
            Activated -= OnWindowActivated;
            _probeTimer.Stop();
            Open.Remove(session.Device.ConnectUrl);
            try { Web.Close(); } catch { }
        };
    }

    private async Task ProbeAsync()
    {
        try
        {
            var open = await _session.Client.IsScreenStreamOpenAsync();
            if (open != _streamOpen)
            {
                _streamOpen = open;
                DispatcherQueue.TryEnqueue(() => Tip.IsOpen = !open);
                if (open && !_aspectApplied)
                {
                    _aspectApplied = true;   // 只自适应一次，之后尊重用户手动拉伸
                    await Task.Delay(1200);  // 等视频元素就绪
                    await ApplyStreamAspectAsync();
                }
            }
        }
        catch { /* 探测失败保持现状 */ }
    }

    /// <summary>读取 /screen 页 video 的真实分辨率，把窗口比例调成手机流比例。</summary>
    private async Task ApplyStreamAspectAsync()
    {
        try
        {
            if (Web.CoreWebView2 is null) return;
            var script = "(function(){var v=document.querySelector('video');if(!v||!v.videoWidth)return '';return v.videoWidth+','+v.videoHeight;})()";
            var raw = await Web.CoreWebView2.ExecuteScriptAsync(script);
            var parts = raw.Trim('"').Split(',');
            if (parts.Length != 2 || !double.TryParse(parts[0], out var vw) || !double.TryParse(parts[1], out var vh)
                || vw <= 0 || vh <= 0) return;

            var scale = Content.XamlRoot?.RasterizationScale ?? 1.0;
            if (scale <= 0) scale = 1.0;
            var wa = Microsoft.UI.Windowing.DisplayArea.Primary.WorkArea;

            // 保持当前宽度，按流比例算内容高度；超屏则整体等比缩
            double contentW = Web.XamlRoot?.Size.Width ?? Content.XamlRoot?.Size.Width ?? 0;
            double contentH = contentW * vh / vw;
            double totalH = contentH + AppTitleRow.ActualHeight;
            double maxH = (wa.Height - 24) / scale;
            if (totalH > maxH)
            {
                totalH = maxH;
                contentW = (totalH - AppTitleRow.ActualHeight) * vw / vh;
            }
            var physW = (int)Math.Round(contentW * scale);
            var physH = (int)Math.Round(totalH * scale);
            if (physW > 120 && physH > 240)
                AppWindow.Resize(new Windows.Graphics.SizeInt32(
                    Math.Min(physW, wa.Width - 20), Math.Min(physH, wa.Height - 20)));
        }
        catch (Exception ex)
        {
            Log.Write("Screen", "比例自适应失败: " + ex.Message);
        }
    }

    private void Reload_Click(object sender, RoutedEventArgs e) => Web.Reload();

    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        _pinned = !_pinned;
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter p)
            p.IsAlwaysOnTop = _pinned;
        PinIcon.Glyph = _pinned ? "\uE77A" : "\uE718";   // 已置顶显示取消图钉
        Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(PinButton, _pinned ? "取消置顶" : "置顶显示");
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (_closed) return;
        if (args.WindowActivationState == WindowActivationState.Deactivated &&
            _ownerHwnd != IntPtr.Zero &&
            Environment.TickCount64 <= _launchGuardUntil &&
            GetForegroundWindow() == _ownerHwnd)
        {
            // 仅对抗这一次打开期主窗口误抢前台，随后立即结束保护，避免循环或干扰后续切窗
            _launchGuardUntil = 0;
            DispatcherQueue.TryEnqueue(BringSelfToFront);
        }
    }

    private void BringSelfToFront()
    {
        if (_closed) return;
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter p &&
            p.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized)
        {
            p.Restore();
        }
        AppWindow.Show();
        Activate();
        var hwnd = WindowNative.GetWindowHandle(this);
        if (hwnd != IntPtr.Zero)
        {
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
        }
    }

    private void BringToFrontForLaunch(IntPtr ownerHwnd)
    {
        _ownerHwnd = ownerHwnd;
        _launchGuardUntil = Environment.TickCount64 + 800;
        BringSelfToFront();

        foreach (var delayMs in new[] { 80, 260 })
        {
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(delayMs);
            timer.IsRepeating = false;
            timer.Tick += (_, _) =>
            {
                if (_closed || _ownerHwnd == IntPtr.Zero || Environment.TickCount64 > _launchGuardUntil) return;
                if (GetForegroundWindow() == _ownerHwnd)
                {
                    BringSelfToFront();
                }
            };
            timer.Start();
        }
    }

    public static void Launch(MainWindow owner)
    {
        if (owner.Session is not { } s)
        {
            owner.ShowTopBanner("请先在「连接」页选择设备", Microsoft.UI.Xaml.Controls.InfoBarSeverity.Informational, autoHide: true);
            return;
        }
        var ownerHwnd = WindowNative.GetWindowHandle(owner);
        if (Open.TryGetValue(s.Device.ConnectUrl, out var existing))
        {
            existing.BringToFrontForLaunch(ownerHwnd);
            return;
        }
        var w = new ScreenWindow(s);
        Open[s.Device.ConnectUrl] = w;
        w.BringToFrontForLaunch(ownerHwnd);
    }
}
