using CommunityToolkit.Mvvm.ComponentModel;
using FSendDesktop.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace FSendDesktop.ViewModels;

/// <summary>连接页设备卡片（基于 CommunityToolkit.Mvvm ObservableObject：实时在线/已连接状态 / 探测转圈 / 收藏角标）。</summary>
public class DeviceCardVM : ObservableObject
{
    public DeviceCandidate Device { get; }

    private bool _isConnected;
    /// <summary>是否为当前窗口（或活动窗口）正在保持连接的设备。</summary>
    public bool IsConnected
    {
        get => _isConnected;
        set
        {
            if (SetProperty(ref _isConnected, value))
            {
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(OnlineBrush));
                OnPropertyChanged(nameof(BorderBrush));
                OnPropertyChanged(nameof(BorderThickness));
                OnPropertyChanged(nameof(CardBackground));
            }
        }
    }

    private bool _online;
    /// <summary>探测后的实时在线状态。</summary>
    public bool Online
    {
        get => _online;
        set
        {
            if (SetProperty(ref _online, value))
            {
                OnPropertyChanged(nameof(OnlineBrush));
                OnPropertyChanged(nameof(StatusText));
            }
        }
    }

    private bool _isChecking;
    /// <summary>正在探测/重扫：卡片右下角转圈。</summary>
    public bool IsChecking
    {
        get => _isChecking;
        set => SetProperty(ref _isChecking, value);
    }

    private bool _isFavorite;
    public bool IsFavorite
    {
        get => _isFavorite;
        set
        {
            if (SetProperty(ref _isFavorite, value))
            {
                OnPropertyChanged(nameof(StarVisible));
            }
        }
    }

    /// <summary>探测中显示"检测中…"，已连接显示"已连接"，否则显示在线/离线。</summary>
    public string StatusText => IsConnected ? "已连接" : !Probed ? "检测中…" : Online ? "在线" : "离线";

    /// <summary>是否已完成至少一次探测（决定状态文案）。</summary>
    public bool Probed { get; private set; }

    public Brush OnlineBrush => IsConnected
        ? Application.Current.Resources.TryGetValue("AppAccentBrush", out var vAcc) ? (Brush)vAcc : new SolidColorBrush(new Windows.UI.Color { A = 255, R = 201, G = 100, B = 66 })
        : Online
            ? Application.Current.Resources.TryGetValue("AppSuccessBrush", out var v) ? (Brush)v : new SolidColorBrush(Microsoft.UI.Colors.Green)
            : Application.Current.Resources.TryGetValue("AppInkTertiaryBrush", out var v2) ? (Brush)v2 : new SolidColorBrush(Microsoft.UI.Colors.Gray);

    public Brush BorderBrush => IsConnected
        ? Application.Current.Resources.TryGetValue("AppAccentBrush", out var v) ? (Brush)v : new SolidColorBrush(Microsoft.UI.Colors.Orange)
        : Application.Current.Resources.TryGetValue("AppStrokeBrush", out var v2) ? (Brush)v2 : new SolidColorBrush(Microsoft.UI.Colors.Transparent);

    public Thickness BorderThickness => IsConnected ? new Thickness(2) : new Thickness(1);

    public Brush CardBackground => IsConnected
        ? Application.Current.Resources.TryGetValue("AppAccentSoftBrush", out var v) ? (Brush)v : new SolidColorBrush(new Windows.UI.Color { A = 32, R = 201, G = 100, B = 66 })
        : Application.Current.Resources.TryGetValue("AppSurfaceBrush", out var v2) ? (Brush)v2 : new SolidColorBrush(Microsoft.UI.Colors.Transparent);

    public Visibility StarVisible => IsFavorite ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>探测结束：更新在线状态并点亮状态文案。</summary>
    public void SetProbeResult(bool online)
    {
        Probed = true;
        IsChecking = false;
        Online = online;
        OnPropertyChanged(nameof(StatusText));
    }

    public DeviceCardVM(DeviceCandidate device) => Device = device;
}
