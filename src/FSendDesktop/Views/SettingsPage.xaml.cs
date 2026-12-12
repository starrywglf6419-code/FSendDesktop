using System.Diagnostics;
using System.IO;
using FSendDesktop.Infrastructure;
using FSendDesktop.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32;
using Windows.ApplicationModel;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;

namespace FSendDesktop.Views;

public sealed partial class SettingsPage : Page
{
    private const string StartupTaskId = "FSendStartupTask";
    private const string RunRegPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "FSendDesktop";

    private int _logStatusSeq;
    private bool _suppressAutoStartToggle;

    public SettingsPage()
    {
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            ThemeBox.SelectedIndex = AppSettings.ThemeMode switch
            {
                "light" => 1,
                "dark" => 2,
                _ => 0
            };
            DownloadPathText.Text = AppSettings.DownloadFolder;
            AutoConnectSwitch.IsOn = AppSettings.AutoConnectFavorite;
            AppVersionText.Text = GetAppVersionText();
            RefreshLogSummary();
            await RefreshAutoStartStateAsync();
        };
    }

    private static string GetAppVersionText()
    {
        try
        {
            var v = Windows.ApplicationModel.Package.Current.Id.Version;
            if (v.Major > 0 || v.Minor > 0 || v.Build > 0)
                return $"v{v.Major}.{v.Minor}.{v.Build}";
        }
        catch
        {
            // 非打包运行回退到程序集版本或默认版本号
        }

        var asmVer = typeof(SettingsPage).Assembly.GetName().Version;
        if (asmVer is not null && !(asmVer.Major == 1 && asmVer.Minor == 0 && asmVer.Build == 0))
            return $"v{asmVer.Major}.{asmVer.Minor}.{asmVer.Build}";

        return "v1.3.1";
    }

    private void AutoConnect_Toggled(object sender, RoutedEventArgs e)
        => AppSettings.AutoConnectFavorite = AutoConnectSwitch.IsOn;

    private static bool IsPackaged()
    {
        try
        {
            _ = Package.Current.Id;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task RefreshAutoStartStateAsync()
    {
        _suppressAutoStartToggle = true;
        try
        {
            if (IsPackaged())
            {
                var task = await StartupTask.GetAsync(StartupTaskId);
                AutoStartSwitch.IsOn = task.State is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy;
                switch (task.State)
                {
                    case StartupTaskState.DisabledByUser:
                        AutoStartSwitch.IsEnabled = true;
                        AutoStartHintText.Text = "已在系统任务管理器中禁用，请前往「任务管理器 → 启动应用」手动启用";
                        AutoStartHintText.Visibility = Visibility.Visible;
                        break;
                    case StartupTaskState.DisabledByPolicy:
                        AutoStartSwitch.IsEnabled = false;
                        AutoStartHintText.Text = "开机自启已被系统组策略禁用";
                        AutoStartHintText.Visibility = Visibility.Visible;
                        break;
                    case StartupTaskState.EnabledByPolicy:
                        AutoStartSwitch.IsEnabled = false;
                        AutoStartHintText.Text = "开机自启已由系统组策略强制启用";
                        AutoStartHintText.Visibility = Visibility.Visible;
                        break;
                    default:
                        AutoStartSwitch.IsEnabled = true;
                        AutoStartHintText.Visibility = Visibility.Collapsed;
                        break;
                }
            }
            else
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunRegPath, writable: false);
                var val = key?.GetValue(RunValueName) as string;
                AutoStartSwitch.IsEnabled = true;
                AutoStartSwitch.IsOn = !string.IsNullOrWhiteSpace(val);
                AutoStartHintText.Visibility = Visibility.Collapsed;
            }
        }
        catch (Exception ex)
        {
            Log.Error("SettingsPage", "读取开机自启状态失败", ex);
        }
        finally
        {
            _suppressAutoStartToggle = false;
        }
    }

    private async void AutoStart_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressAutoStartToggle) return;
        bool enable = AutoStartSwitch.IsOn;
        try
        {
            if (IsPackaged())
            {
                var task = await StartupTask.GetAsync(StartupTaskId);
                if (enable)
                {
                    var state = await task.RequestEnableAsync();
                    if (state is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy)
                    {
                        AutoStartHintText.Visibility = Visibility.Collapsed;
                    }
                    else
                    {
                        _suppressAutoStartToggle = true;
                        try { AutoStartSwitch.IsOn = false; } finally { _suppressAutoStartToggle = false; }
                        AutoStartHintText.Text = state == StartupTaskState.DisabledByUser
                            ? "开机启动已被用户在任务管理器中禁用，请前往「任务管理器 → 启动应用」手动启用"
                            : $"无法启用开机自启（状态：{state}）";
                        AutoStartHintText.Visibility = Visibility.Visible;
                    }
                }
                else
                {
                    task.Disable();
                    AutoStartHintText.Visibility = Visibility.Collapsed;
                }
            }
            else
            {
                using var key = Registry.CurrentUser.CreateSubKey(RunRegPath);
                if (enable)
                {
                    var exe = Environment.ProcessPath;
                    if (!string.IsNullOrEmpty(exe))
                        key.SetValue(RunValueName, $"\"{exe}\"");
                }
                else
                {
                    key.DeleteValue(RunValueName, throwOnMissingValue: false);
                }
                AutoStartHintText.Visibility = Visibility.Collapsed;
            }
        }
        catch (Exception ex)
        {
            Log.Error("SettingsPage", "切换开机自启失败", ex);
            _suppressAutoStartToggle = true;
            try { AutoStartSwitch.IsOn = !enable; } finally { _suppressAutoStartToggle = false; }
            AutoStartHintText.Text = "设置开机自启失败：" + ex.Message;
            AutoStartHintText.Visibility = Visibility.Visible;
        }
    }

    private void ThemeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var mode = (ThemeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "system";
        AppSettings.ThemeMode = mode;
        MainWindow.ApplyTheme(mode);
    }

    private async void PickDownloadFolder_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.Downloads };
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(WindowHelper.FindOwnerWindow(this) ?? App.MainWindow));
        var folder = await picker.PickSingleFolderAsync();
        if (folder is null) return;
        AppSettings.DownloadFolder = folder.Path;
        DownloadPathText.Text = folder.Path;
    }

    private void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        AppSettings.ClearHistory();
        _ = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "已清除",
            Content = "连接历史已清空。",
            CloseButtonText = "好"
        }.ShowAsync();
    }

    private void RefreshLogSummary()
    {
        try
        {
            var dir = Log.LogDirectory;
            if (!Directory.Exists(dir))
            {
                LogSummaryText.Text = $"目录：{dir}\n当前暂无日志文件";
                return;
            }

            var files = Directory.EnumerateFiles(dir, "*.log")
                .Select(p => new FileInfo(p))
                .ToList();
            if (files.Count == 0)
            {
                LogSummaryText.Text = $"目录：{dir}\n当前暂无日志文件";
                return;
            }

            long totalBytes = files.Sum(f => f.Length);
            LogSummaryText.Text = $"目录：{dir}\n共 {files.Count} 个日志文件，合计 {Format.FormatSize(totalBytes)}（单文件上限 5 MB，最多保留 5 个）";
        }
        catch (Exception ex)
        {
            LogSummaryText.Text = $"目录：{Log.LogDirectory}\n读取日志摘要失败：{ex.Message}";
        }
    }

    private void OpenLogFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(Log.LogDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", Log.LogDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error("SettingsPage", "打开日志文件夹失败", ex);
            _ = ShowLogStatusAsync("打开日志文件夹失败：" + ex.Message);
        }
    }

    private void CopyRecentLogs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var text = Log.ReadRecentLines(200);
            if (string.IsNullOrWhiteSpace(text))
            {
                _ = ShowLogStatusAsync("当前暂无可复制的日志");
                return;
            }

            var pkg = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            pkg.SetText(text);
            Clipboard.SetContent(pkg);
            Clipboard.Flush();
            RefreshLogSummary();
            _ = ShowLogStatusAsync("已复制最近日志到剪贴板");
        }
        catch (Exception ex)
        {
            Log.Error("SettingsPage", "复制最近日志失败", ex);
            _ = ShowLogStatusAsync("复制失败：" + ex.Message);
        }
    }

    private void ClearLogs_Click(object sender, RoutedEventArgs e)
    {
        Log.ClearLogs();
        RefreshLogSummary();
        _ = ShowLogStatusAsync("日志已清空");
    }

    private async Task ShowLogStatusAsync(string message)
    {
        var seq = ++_logStatusSeq;
        LogActionStatusText.Text = message;
        LogActionStatusText.Visibility = Visibility.Visible;
        await Task.Delay(2500);
        if (_logStatusSeq == seq)
            LogActionStatusText.Visibility = Visibility.Collapsed;
    }
}
