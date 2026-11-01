using FSendDesktop.Infrastructure;
using FSendDesktop.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace FSendDesktop.Views;

public sealed partial class SettingsPage : Page
{
    public SettingsPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            ThemeBox.SelectedIndex = AppSettings.ThemeMode switch
            {
                "light" => 1,
                "dark" => 2,
                _ => 0
            };
            DownloadPathText.Text = AppSettings.DownloadFolder;
            AutoConnectSwitch.IsOn = AppSettings.AutoConnectFavorite;
        };
    }

    private void AutoConnect_Toggled(object sender, RoutedEventArgs e)
        => AppSettings.AutoConnectFavorite = AutoConnectSwitch.IsOn;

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
}
