using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace FSendDesktop.Infrastructure;

/// <summary>多窗口辅助：由任意元素反查所属窗口，以及 Win32 最小尺寸限制。</summary>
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

    // ---------- Win32 WM_GETMINMAXINFO 最小窗口尺寸限制（按 DPI 缩放） ----------

    private const uint WM_GETMINMAXINFO = 0x0024;
    private static readonly Dictionary<IntPtr, (SUBCLASSPROC Proc, int MinW, int MinH)> _hooks = new();

    private delegate nint SUBCLASSPROC(IntPtr hWnd, uint uMsg, nuint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SUBCLASSPROC pfnSubclass, nuint uIdSubclass, nuint dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SUBCLASSPROC pfnSubclass, nuint uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(IntPtr hWnd, uint uMsg, nuint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x; public int y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    public static void AttachMinSize(Window window, int minWidthDip = 760, int minHeightDip = 560)
    {
        var hwnd = WindowNative.GetWindowHandle(window);
        if (hwnd == IntPtr.Zero || _hooks.ContainsKey(hwnd)) return;

        SUBCLASSPROC proc = (hWnd, uMsg, wParam, lParam, uId, dwRef) =>
        {
            if (uMsg == WM_GETMINMAXINFO && lParam != IntPtr.Zero && _hooks.TryGetValue(hWnd, out var cfg))
            {
                var dpi = GetDpiForWindow(hWnd);
                var scale = dpi > 0 ? dpi / 96.0 : 1.0;
                var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
                mmi.ptMinTrackSize.x = (int)Math.Ceiling(cfg.MinW * scale);
                mmi.ptMinTrackSize.y = (int)Math.Ceiling(cfg.MinH * scale);
                Marshal.StructureToPtr(mmi, lParam, false);
                return 0;
            }
            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        };

        if (SetWindowSubclass(hwnd, proc, 1, 0))
        {
            _hooks[hwnd] = (proc, minWidthDip, minHeightDip);
            window.Closed += (_, _) =>
            {
                if (_hooks.Remove(hwnd, out var entry))
                {
                    RemoveWindowSubclass(hwnd, entry.Proc, 1);
                }
            };
        }
    }
}
