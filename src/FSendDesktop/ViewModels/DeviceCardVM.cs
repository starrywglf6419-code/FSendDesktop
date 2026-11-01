using System.ComponentModel;
using FSendDesktop.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace FSendDesktop.ViewModels;

/// <summary>连接页设备卡片（INPC：实时在线状态）。</summary>
public class DeviceCardVM : INotifyPropertyChanged
{
    public DeviceCandidate Device { get; }

    private bool _online;
    public bool Online
    {
        get => _online;
        set
        {
            if (_online != value)
            {
                _online = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Online)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(OnlineBrush)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusText)));
            }
        }
    }

    public bool IsFavorite { get; set; }

    public string StatusText => Online ? "在线" : "探测中…";

    public Brush OnlineBrush => Online
        ? Application.Current.Resources.TryGetValue("AppSuccessBrush", out var v) ? (Brush)v : new SolidColorBrush(Microsoft.UI.Colors.Green)
        : Application.Current.Resources.TryGetValue("AppInkTertiaryBrush", out var v2) ? (Brush)v2 : new SolidColorBrush(Microsoft.UI.Colors.Gray);

    public event PropertyChangedEventHandler? PropertyChanged;

    public DeviceCardVM(DeviceCandidate device) => Device = device;
}
