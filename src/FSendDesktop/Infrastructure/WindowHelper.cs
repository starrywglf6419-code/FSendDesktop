using Microsoft.UI.Xaml;

namespace FSendDesktop.Infrastructure;

/// <summary>多窗口辅助：由任意元素反查所属窗口。</summary>
public static class WindowHelper
{
    public static MainWindow? FindOwnerWindow(FrameworkElement element)
    {
        foreach (var w in App.Windows)
        {
            if (w.Content is FrameworkElement root && root.XamlRoot is { } xr && element.XamlRoot == xr)
                return w;
        }
        return null;
    }
}
