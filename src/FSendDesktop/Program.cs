using Microsoft.UI.Dispatching;
using Microsoft.Windows.AppLifecycle;
using Windows.ApplicationModel.Activation;

namespace FSendDesktop;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        global::WinRT.ComWrappersSupport.InitializeComWrappers();
        FSendDesktop.Infrastructure.AppState.CaptureStartupArgs(args ?? Array.Empty<string>());
        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            FSendDesktop.Infrastructure.Log.Write("FATAL-MAIN", e.ExceptionObject?.ToString() ?? "unknown");

        // 单实例：已运行时把激活（分享/文件/协议）重定向到现有窗口
        var instance = AppInstance.FindOrRegisterForKey("fsend-main");
        if (!instance.IsCurrent)
        {
            var current = AppInstance.GetCurrent().GetActivatedEventArgs();
            instance.RedirectActivationToAsync(current).AsTask().Wait();
            return 0;
        }

        instance.Activated += (s, e) => ((App)global::Microsoft.UI.Xaml.Application.Current).OnRedirected(e);

        global::Microsoft.UI.Xaml.Application.Start(cb =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App();
        });

        return 0;
    }
}
