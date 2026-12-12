using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;

namespace FSendDesktop.Services;

public enum TransferState { Running, Done, Cancelled, Failed }

/// <summary>一条传输记录（下载/上传）。继承 ObservableObject 以支持 XAML 高效增量绑定并消除 WMC1506。</summary>
public class TransferTask : ObservableObject
{
    public Guid Id { get; } = Guid.NewGuid();
    public string Kind { get; init; } = "下载";              // 下载 | 上传
    public string Title { get; init; } = "";
    public long TotalBytes { get; init; }
    public DateTimeOffset Started { get; } = DateTimeOffset.Now;

    private string _detail = "";
    public string Detail
    {
        get => _detail;
        set => SetProperty(ref _detail, value);
    }

    private long _doneBytes;
    public long DoneBytes
    {
        get => _doneBytes;
        set
        {
            if (SetProperty(ref _doneBytes, value))
            {
                OnPropertyChanged(nameof(PercentText));
                OnPropertyChanged(nameof(StateText));
            }
        }
    }

    private double _speedMBps;
    public double SpeedMBps
    {
        get => _speedMBps;
        set
        {
            if (SetProperty(ref _speedMBps, value))
            {
                OnPropertyChanged(nameof(StateText));
            }
        }
    }

    private TransferState _state = TransferState.Running;
    public TransferState State
    {
        get => _state;
        set
        {
            if (SetProperty(ref _state, value))
            {
                OnPropertyChanged(nameof(StateText));
                OnPropertyChanged(nameof(StateShort));
                OnPropertyChanged(nameof(IsIndeterminate));
                OnPropertyChanged(nameof(FileMissing));
                OnPropertyChanged(nameof(TitleOpacity));
            }
        }
    }

    private string _error = "";
    public string Error
    {
        get => _error;
        set
        {
            if (SetProperty(ref _error, value))
            {
                OnPropertyChanged(nameof(StateText));
                OnPropertyChanged(nameof(StateShort));
            }
        }
    }

    private string? _targetPath;
    public string? TargetPath
    {
        get => _targetPath;
        set
        {
            if (SetProperty(ref _targetPath, value))
            {
                OnPropertyChanged(nameof(FileMissing));
                OnPropertyChanged(nameof(TitleOpacity));
                OnPropertyChanged(nameof(StateShort));
            }
        }
    }

    public bool FileMissing => State == TransferState.Done && (TargetPath is null || !File.Exists(TargetPath));
    public string StateText => State switch
    {
        TransferState.Running when TotalBytes <= 0 => string.Equals(Kind, "上传", StringComparison.Ordinal)
            ? $"已上传 {DoneBytes / 1024.0 / 1024:0.##} MB · {SpeedMBps:0.#} MB/s"
            : $"已下载 {DoneBytes / 1024.0 / 1024:0.##} MB · {SpeedMBps:0.#} MB/s · 正在打包下载",
        TransferState.Running => $"{DoneBytes / 1024.0 / 1024:0.##}/{TotalBytes / 1024.0 / 1024:0.##} MB · {SpeedMBps:0.#} MB/s",
        TransferState.Done => TotalBytes > 0
            ? $"已完成 · {DoneBytes / 1024.0 / 1024:0.##} MB"
            : (DoneBytes > 0 ? $"已完成 · {DoneBytes / 1024.0 / 1024:0.##} MB" : "已完成"),
        TransferState.Cancelled => "已取消",
        _ => $"失败：{Error}"
    };

    public double PercentText => TotalBytes > 0
        ? Math.Min(100, DoneBytes * 100.0 / TotalBytes)
        : (State == TransferState.Done ? 100 : 0);
    public bool IsIndeterminate => TotalBytes <= 0 && State == TransferState.Running;
    public double TitleOpacity => FileMissing ? 0.45 : 1.0;
    public string StateShort => State switch
    {
        TransferState.Running => "进行中",
        TransferState.Done => FileMissing ? "文件已删除" : "完成",
        TransferState.Cancelled => "已取消",
        _ => "失败"
    };

    // 节流与合并字段（仅供 TransferManager 内部使用）
    internal long LastNotifyTick;
    internal long LastLogTick;
    internal int UiPending;
    internal long PendingDoneBytes;
    internal double PendingElapsedSeconds;
    internal TransferState PendingState = TransferState.Running;
    internal string PendingDetail = "";

    public void NotifyFileMissing()
    {
        OnPropertyChanged(nameof(FileMissing));
        OnPropertyChanged(nameof(TitleOpacity));
        OnPropertyChanged(nameof(StateShort));
    }

    public void UpdateProgress(long doneBytes, double speedMBps, TransferState state, string detail = "", string error = "")
    {
        var prevState = _state;
        if (doneBytes > 0 || state == TransferState.Running)
            _doneBytes = doneBytes;
        _speedMBps = speedMBps;
        if (state != TransferState.Running || _state == TransferState.Running)
            _state = state;
        if (!string.IsNullOrEmpty(detail))
            _detail = detail;
        if (!string.IsNullOrEmpty(error))
            _error = error;

        OnPropertyChanged(nameof(DoneBytes));
        OnPropertyChanged(nameof(SpeedMBps));
        OnPropertyChanged(nameof(PercentText));
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(StateShort));
        if (!string.IsNullOrEmpty(detail))
            OnPropertyChanged(nameof(Detail));
        if (!string.IsNullOrEmpty(error))
            OnPropertyChanged(nameof(Error));

        // 仅在状态发生变化时才通知状态/文件存在性属性，避免每次进度刷新都触发 File.Exists
        if (prevState != _state)
        {
            OnPropertyChanged(nameof(State));
            OnPropertyChanged(nameof(IsIndeterminate));
            OnPropertyChanged(nameof(FileMissing));
            OnPropertyChanged(nameof(TitleOpacity));
        }
    }
}

/// <summary>传输记录中心（浏览器下载页的等价物）。跨窗口共享。</summary>
public static class TransferManager
{
    private const long ProgressThrottleMs = 200;
    private const long LogHeartbeatMs = 15_000;

    public static ObservableCollection<TransferTask> Tasks { get; } = new();
    public static event Action? Changed;

    public static TransferTask Register(string kind, string title, long totalBytes)
    {
        var now = Environment.TickCount64;
        var t = new TransferTask
        {
            Kind = kind,
            Title = title,
            TotalBytes = totalBytes,
            LastLogTick = now
        };
        Infrastructure.Log.Write("Transfer", $"Start {kind}: {title} (total={(totalBytes > 0 ? $"{totalBytes / 1024.0 / 1024:0.##} MB" : "unknown")})");
        if (App.UiQueue is { } q) q.TryEnqueue(() => { Tasks.Insert(0, t); Changed?.Invoke(); });
        else { Tasks.Insert(0, t); Changed?.Invoke(); }
        return t;
    }

    public static void Update(TransferTask t, long doneBytes, double elapsedSeconds, TransferState state, string detail = "")
    {
        var now = Environment.TickCount64;
        if (state == TransferState.Running)
        {
            if (t.PendingState != TransferState.Running)
                return;
            var last = Interlocked.Read(ref t.LastNotifyTick);
            if (now - last < ProgressThrottleMs)
                return;
            if (Interlocked.CompareExchange(ref t.LastNotifyTick, now, last) != last)
                return;

            // 每 ~15s 记录一次传输心跳日志
            var lastLog = Interlocked.Read(ref t.LastLogTick);
            if (now - lastLog >= LogHeartbeatMs &&
                Interlocked.CompareExchange(ref t.LastLogTick, now, lastLog) == lastLog)
            {
                var mb = doneBytes / 1024.0 / 1024.0;
                var speed = mb / Math.Max(0.2, elapsedSeconds);
                Infrastructure.Log.Write("Transfer", $"Progress {t.Kind} [{t.Title}]: {mb:0.##} MB @ {speed:0.##} MB/s ({elapsedSeconds:0.#}s)");
            }

            Volatile.Write(ref t.PendingDoneBytes, doneBytes);
            Volatile.Write(ref t.PendingElapsedSeconds, elapsedSeconds);
            t.PendingState = TransferState.Running;
            t.PendingDetail = detail;

            // 若 UI 线程已有待执行的刷新回调，则合并跳过，避免 DispatcherQueue 积压
            if (Interlocked.CompareExchange(ref t.UiPending, 1, 0) != 0)
                return;
        }
        else
        {
            // 终态（Done / Cancelled / Failed）立即记录日志并强制推送 UI
            var finalBytes = doneBytes > 0 ? doneBytes : Volatile.Read(ref t.PendingDoneBytes);
            if (finalBytes <= 0) finalBytes = t.DoneBytes;
            var mb = finalBytes / 1024.0 / 1024.0;
            var speed = elapsedSeconds > 0 ? mb / Math.Max(0.2, elapsedSeconds) : t.SpeedMBps;

            switch (state)
            {
                case TransferState.Done:
                    Infrastructure.Log.Write("Transfer", $"Done {t.Kind} [{t.Title}]: {mb:0.##} MB in {elapsedSeconds:0.#}s (avg {speed:0.##} MB/s) -> {t.TargetPath ?? "(no path)"}");
                    break;
                case TransferState.Cancelled:
                    Infrastructure.Log.Write("Transfer", $"Cancelled {t.Kind} [{t.Title}]: at {mb:0.##} MB ({elapsedSeconds:0.#}s)");
                    break;
                default:
                    if (string.IsNullOrWhiteSpace(detail))
                        detail = "未知错误";
                    Infrastructure.Log.Write("Transfer", $"Failed {t.Kind} [{t.Title}]: {detail} (at {mb:0.##} MB, {elapsedSeconds:0.#}s)");
                    break;
            }

            if (doneBytes > 0)
                Volatile.Write(ref t.PendingDoneBytes, doneBytes);
            if (elapsedSeconds > 0)
                Volatile.Write(ref t.PendingElapsedSeconds, elapsedSeconds);
            t.PendingState = state;
            t.PendingDetail = detail;
            Interlocked.Exchange(ref t.UiPending, 1);
        }

        void Apply()
        {
            Interlocked.Exchange(ref t.UiPending, 0);
            var bytes = Volatile.Read(ref t.PendingDoneBytes);
            var elapsed = Volatile.Read(ref t.PendingElapsedSeconds);
            var st = t.PendingState;
            var det = t.PendingDetail;
            var speed = elapsed > 0 ? bytes / 1024.0 / 1024.0 / Math.Max(0.2, elapsed) : t.SpeedMBps;
            var err = st == TransferState.Failed ? det : "";
            t.UpdateProgress(bytes, speed, st, st == TransferState.Failed ? "" : det, err);
            // 仅在状态到达终态时才通知集合监听者，进度刷新由 ObservableObject 属性绑定增量完成
            if (st != TransferState.Running)
                Changed?.Invoke();
        }

        if (App.UiQueue is { } q)
        {
            if (!q.TryEnqueue(Apply))
                Interlocked.Exchange(ref t.UiPending, 0);
        }
        else
        {
            Apply();
        }
    }

    public static void NotifyCollectionChanged() => Changed?.Invoke();
}
