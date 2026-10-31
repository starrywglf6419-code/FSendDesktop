using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using FSendDesktop.Infrastructure;
using Windows.ApplicationModel.Activation;

namespace FSendDesktop;

public partial class App : Application
{
    /// <summary>所有活动窗口（多开设备时一窗一设备）。</summary>
    public static List<MainWindow> Windows { get; } = new();

    /// <summary>主窗口（第一个）。</summary>
    public static MainWindow? MainWindow => Windows.Count > 0 ? Windows[0] : null;

    public static void AddWindow(MainWindow window)
    {
        lock (Windows) Windows.Add(window);
        window.Closed += (_, _) => { lock (Windows) Windows.Remove(window); };
    }

    public App()
    {
        // 全局异常落盘（packaged 崩溃仅报 CoreMessagingXP，需要这里抓真凶）
        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            Log.Write("FATAL", e.ExceptionObject?.ToString() ?? "unknown");
        TaskScheduler.UnobservedTaskException += (s, e) =>
        {
            Log.Write("TASK-FATAL", e.Exception.ToString());
            e.SetObserved();
        };
        UnhandledException += (s, e) =>
        {
            Log.Write("XAML-FATAL", e.Exception.ToString());
            e.Handled = true;
        };

        InitializeComponent();
        UiQueue = DispatcherQueue.GetForCurrentThread();
        // 收集本次启动的分享/文件激活负载，供连接后使用
        AppState.CaptureActivation(AppInstance.GetCurrent().GetActivatedEventArgs());
    }

    /// <summary>UI 线程队列，供非 UI 上下文回投。</summary>
    public static DispatcherQueue? UiQueue { get; private set; }

    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        EnsureWindow();
    }

    public void OnRedirected(AppActivationArguments args)
    {
        UiQueue?.TryEnqueue(() =>
        {
            AppState.CaptureActivation(args);
            EnsureWindow();
            MainWindow?.BringToFrontAndHandleActivation();
        });
    }

    private void EnsureWindow()
    {
        if (MainWindow is null)
        {
            var w = new MainWindow();
            AddWindow(w);
            w.Activate();
        }
    }
}
