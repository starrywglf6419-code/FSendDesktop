using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using FSendDesktop.Infrastructure;
using Windows.ApplicationModel.Activation;

namespace FSendDesktop;

public partial class App : Application
{
    public static MainWindow? MainWindow { get; private set; }

    /// <summary>UI 线程队列，供非 UI 上下文回投。</summary>
    public static DispatcherQueue? UiQueue { get; private set; }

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
            MainWindow = new MainWindow();
            MainWindow.Activate();
        }
    }
}
