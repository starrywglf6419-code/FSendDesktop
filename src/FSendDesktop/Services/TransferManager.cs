using System.Collections.ObjectModel;

namespace FSendDesktop.Services;

public enum TransferState { Running, Done, Cancelled, Failed }

/// <summary>一条传输记录（下载/上传）。</summary>
public class TransferTask
{
    public Guid Id { get; } = Guid.NewGuid();
    public string Kind { get; init; } = "下载";              // 下载 | 上传
    public string Title { get; init; } = "";
    public string Detail { get; set; } = "";
    public long TotalBytes { get; init; }
    public long DoneBytes { get; set; }
    public double SpeedMBps { get; set; }
    public TransferState State { get; set; } = TransferState.Running;
    public string Error { get; set; } = "";
    public DateTimeOffset Started { get; } = DateTimeOffset.Now;
    public string StateText => State switch
    {
        TransferState.Running => $"{DoneBytes / 1024.0 / 1024:0.##}/{Math.Max(0.01, TotalBytes / 1024.0 / 1024):0.##} MB · {SpeedMBps:0.#} MB/s",
        TransferState.Done => "已完成",
        TransferState.Cancelled => "已取消",
        _ => $"失败：{Error}"
    };

    public double PercentText => TotalBytes > 0 ? Math.Min(100, DoneBytes * 100.0 / TotalBytes) : 0;
    public bool IsIndeterminate => TotalBytes <= 0 && State == TransferState.Running;
    public string StateShort => State switch
    {
        TransferState.Running => "进行中",
        TransferState.Done => "完成",
        TransferState.Cancelled => "已取消",
        _ => "失败"
    };
}

/// <summary>传输记录中心（浏览器下载页的等价物）。跨窗口共享。</summary>
public static class TransferManager
{
    public static ObservableCollection<TransferTask> Tasks { get; } = new();
    public static event Action? Changed;

    public static TransferTask Register(string kind, string title, long totalBytes)
    {
        var t = new TransferTask { Kind = kind, Title = title, TotalBytes = totalBytes };
        App.UiQueue?.TryEnqueue(() => { Tasks.Insert(0, t); Changed?.Invoke(); });
        return t;
    }

    public static void Update(TransferTask t, long doneBytes, double elapsedSeconds, TransferState state, string detail = "")
    {
        App.UiQueue?.TryEnqueue(() =>
        {
            t.DoneBytes = doneBytes;
            t.SpeedMBps = doneBytes / 1024.0 / 1024.0 / Math.Max(0.2, elapsedSeconds);
            if (state != TransferState.Running || t.State == TransferState.Running)
                t.State = state;
            if (!string.IsNullOrEmpty(detail)) t.Detail = detail;
            Changed?.Invoke();
        });
    }
}
