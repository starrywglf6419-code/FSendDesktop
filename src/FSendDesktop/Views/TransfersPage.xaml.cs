using FSendDesktop.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FSendDesktop.Views;

public sealed partial class TransfersPage : Page
{
    public TransfersPage()
    {
        InitializeComponent();
        TaskList.ItemsSource = TransferManager.Tasks;
        Loaded += (_, _) => TransferManager.Changed += Refresh;
        Unloaded += (_, _) => TransferManager.Changed -= Refresh;
    }

    private void Refresh()
    {
        // ObservableCollection 已双向绑定；进度字段是 OneWay 绑定，需要重置 item 容器触发刷新
        TaskList.ItemsPanel = TaskList.ItemsPanel; // no-op 触发
        TaskList.ItemsSource = null;
        TaskList.ItemsSource = TransferManager.Tasks;
    }
}
