using System.Buffers;
using System.Diagnostics;
using FSendDesktop.Models;
using FSendDesktop.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FSendDesktop.Infrastructure;

/// <summary>跨页面共用的流式下载与临时文件原子落盘工具。</summary>
public static class TransferHelper
{
    private const int StreamBufferSize = 512 * 1024;
    private const long UiThrottleMs = 200;

    internal static string UniquePath(string dir, string name)
    {
        var p = Path.Combine(dir, name);
        if (!File.Exists(p) && !File.Exists(p + ".part")) return p;
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (int i = 1; ; i++)
        {
            p = Path.Combine(dir, $"{stem}({i}){ext}");
            if (!File.Exists(p) && !File.Exists(p + ".part")) return p;
        }
    }

    /// <summary>
    /// 将输入流以 256KB 异步缓冲写入 <c>targetPath.part</c>，完全写完并关闭句柄后原子重命名为 <c>targetPath</c>；
    /// 取消或失败时确保关闭流并清理残缺的 <c>.part</c> 文件，避免文件锁死或残留损坏文件。
    /// </summary>
    public static async Task<long> SaveStreamWithTempAsync(
        Stream sourceStream,
        string targetPath,
        Action<long, double>? onThrottledProgress = null,
        CancellationToken ct = default)
    {
        var partPath = targetPath + ".part";
        var completed = false;
        var buffer = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
        var sw = Stopwatch.StartNew();
        long done = 0;
        long lastUiTick = 0;

        try
        {
            await using (var fs = new FileStream(
                partPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: StreamBufferSize,
                useAsync: true))
            {
                int read;
                while ((read = await sourceStream.ReadAsync(buffer.AsMemory(0, StreamBufferSize), ct).ConfigureAwait(false)) > 0)
                {
                    await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    done += read;

                    if (onThrottledProgress is not null)
                    {
                        var now = Environment.TickCount64;
                        if (now - lastUiTick >= UiThrottleMs)
                        {
                            lastUiTick = now;
                            onThrottledProgress(done, sw.Elapsed.TotalSeconds);
                        }
                    }
                }

                await fs.FlushAsync(ct).ConfigureAwait(false);
            }

            File.Move(partPath, targetPath, overwrite: true);
            completed = true;
            return done;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (!completed)
            {
                try
                {
                    if (File.Exists(partPath)) File.Delete(partPath);
                }
                catch { /* 忽略清理残留临时文件时的次生异常 */ }
            }
        }
    }

    public static string FormatError(Exception ex)
        => string.IsNullOrWhiteSpace(ex.Message)
            ? $"{ex.GetType().Name} (0x{ex.HResult:X8})"
            : ex.Message;

    public static async Task DownloadOneAsync(DeviceSession? session, FileEntry entry, XamlRoot xamlRoot)
    {
        if (session is null) return;
        var folder = AppSettings.DownloadFolder;
        Directory.CreateDirectory(folder);
        using var cts = new CancellationTokenSource();
        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = "正在下载",
            Content = new StackPanel { Spacing = 10 },
            CloseButtonText = "取消"
        };
        var panel = (StackPanel)dialog.Content;
        var bar = new ProgressBar { Maximum = 100, IsIndeterminate = entry.Size <= 0 };
        var label = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(bar);
        panel.Children.Add(label);
        dialog.Closed += (_, _) => cts.Cancel();

        var target = UniquePath(folder, entry.Name);
        var uiQueue = bar.DispatcherQueue;
        var client = session.Client;
        var task = TransferManager.Register("下载", entry.Name, entry.Size);
        var sw = Stopwatch.StartNew();
        long lastDone = 0;

        try
        {
            label.Text = $"{entry.Name} · 0%";
            lastDone = await Task.Run(async () =>
            {
                await using var stream = await client.DownloadFileStreamAsync(entry.AbsolutePath, cts.Token).ConfigureAwait(false);
                return await SaveStreamWithTempAsync(stream, target, (done, elapsed) =>
                {
                    lastDone = done;
                    var mbps = done / 1024.0 / 1024 / Math.Max(0.5, elapsed);
                    uiQueue.TryEnqueue(() =>
                    {
                        if (entry.Size > 0)
                        {
                            var pct = Math.Min(100, done * 100.0 / entry.Size);
                            bar.Value = pct;
                            label.Text = $"{entry.Name} · {pct:0.#}% · {mbps:0.#} MB/s";
                        }
                        else
                        {
                            label.Text = $"{entry.Name} · 已下载 {done / 1024.0 / 1024:0.##} MB · {mbps:0.#} MB/s";
                        }
                    });
                    TransferManager.Update(task, done, elapsed, TransferState.Running);
                }, cts.Token).ConfigureAwait(false);
            }, cts.Token);

            try { dialog.Hide(); } catch { }
            task.TargetPath = target;
            TransferManager.Update(task, lastDone, sw.Elapsed.TotalSeconds, TransferState.Done);
            await new ContentDialog { XamlRoot = xamlRoot, Title = "下载完成", Content = $"已保存到 {folder}", CloseButtonText = "好" }.ShowAsync();
        }
        catch (OperationCanceledException)
        {
            try { dialog.Hide(); } catch { }
            TransferManager.Update(task, lastDone, sw.Elapsed.TotalSeconds, TransferState.Cancelled);
        }
        catch (Exception ex)
        {
            try { dialog.Hide(); } catch { }
            var errMsg = FormatError(ex);
            Log.Error("Transfer", $"DownloadOneAsync failed [{entry.Name}]", ex);
            TransferManager.Update(task, lastDone, sw.Elapsed.TotalSeconds, TransferState.Failed, errMsg);
            await new ContentDialog { XamlRoot = xamlRoot, Title = "下载失败", Content = errMsg, CloseButtonText = "好" }.ShowAsync();
        }
    }
}
