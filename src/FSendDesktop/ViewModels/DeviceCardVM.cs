using System.ComponentModel;
using FSendDesktop.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace FSendDesktop.ViewModels;

/// <summary>连接页设备卡片（INPC：实时在线状态 / 探测转圈 / 收藏角标）。</summary>
public class DeviceCardVM : INotifyPropertyChanged
{
    public DeviceCandidate Device { get; }

    private bool _online;
    /// <summary>探测后的实时在线状态。</summary>
    public bool Online
    {
        get => _online;
        set
        {
            if (_online == value) return;
            _online = value;
            Fire(nameof(Online));
            Fire(nameof(OnlineBrush));
            Fire(nameof(StatusText));
        }
    }

    private bool _isChecking;
    /// <summary>正在探测/重扫：卡片右下角转圈。</summary>
    public bool IsChecking
    {
        get => _isChecking;
        set
        {
            if (_isChecking == value) return;
            _isChecking = value;
            Fire(nameof(IsChecking));
        }
    }

    private bool _isFavorite;
    public bool IsFavorite
    {
        get => _isFavorite;
        set
        {
            if (_isFavorite == value) return;
            _isFavorite = value;
            Fire(nameof(IsFavorite));
            Fire(nameof(StarVisible));
        }
    }

    /// <summary>探测中显示"检测中…"，探测完显示在线/离线。</summary>
    public string StatusText => !Probed ? "检测中…" : Online ? "在线" : "离线";

    /// <summary>是否已完成至少一次探测（决定状态文案）。</summary>
    public bool Probed { get; private set; }

    public Brush OnlineBrush => Online
        ? Application.Current.Resources.TryGetValue("AppSuccessBrush", out var v) ? (Brush)v : new SolidColorBrush(Microsoft.UI.Colors.Green)
        : Application.Current.Resources.TryGetValue("AppInkTertiaryBrush", out var v2) ? (Brush)v2 : new SolidColorBrush(Microsoft.UI.Colors.Gray);

    public Visibility StarVisible => IsFavorite ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>探测结束：更新在线状态并点亮状态文案。</summary>
    public void SetProbeResult(bool online)
    {
        Probed = true;
        IsChecking = false;
        Online = online;
        if (!online) Fire(nameof(StatusText));   // Probed 变化后确保刷新
        else Fire(nameof(StatusText));
    }

    public DeviceCardVM(DeviceCandidate device) => Device = device;

    private void Fire(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public event PropertyChangedEventHandler? PropertyChanged;
}
