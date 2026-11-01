using FSendDesktop.Models;
using FSendDesktop.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FSendDesktop.Infrastructure;

/// <summary>跨页面共用的单文件下载。</summary>
public static class TransferHelper
{
    internal static string UniquePath(string dir, string name)
    {
        var p = Path.Combine(dir, name);
        if (!File.Exists(p)) return p;
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (int i = 1; ; i++)
        {
            p = Path.Combine(dir, $"{stem}({i}){ext}");
            if (!File.Exists(p)) return p;
        }
    }

    public static async Task DownloadOneAsync(DeviceSession? session, FileEntry entry, XamlRoot xamlRoot)
    {
        if (session is null) return;
        var folder = AppSettings.DownloadFolder;
        Directory.CreateDirectory(folder);
        var cts = new CancellationTokenSource();
        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = "正在下载",
            Content = new StackPanel { Spacing = 10 },
            CloseButtonText = "取消"
        };
        var panel = (StackPanel)dialog.Content;
        var bar = new ProgressBar { Maximum = 100 };
        var label = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(bar);
        panel.Children.Add(label);
        dialog.Closed += (_, _) => cts.Cancel();

        var task = TransferManager.Register("下载", entry.Name, entry.Size);
        try
        {
            var target = UniquePath(folder, entry.Name);
            label.Text = $"{entry.Name} · 0%";
            var sw = System.Diagnostics.Stopwatch.StartNew();
            using var stream = await session.Client.DownloadFileStreamAsync(entry.AbsolutePath, cts.Token);
            await using var fs = File.Create(target);
            long done = 0;
            var buffer = new byte[256 * 1024];
            int read;
            while ((read = await stream.ReadAsync(buffer, cts.Token)) > 0)
            {
                await fs.WriteAsync(buffer.AsMemory(0, read), cts.Token);
                done += read;
                var pct = done * 100.0 / Math.Max(1, entry.Size);
                var mbps = done / 1024.0 / 1024 / Math.Max(0.5, sw.Elapsed.TotalSeconds);
                bar.Value = pct;
                label.Text = $"{entry.Name} · {pct:0.#}% · {mbps:0.#} MB/s";
                TransferManager.Update(task, done, sw.Elapsed.TotalSeconds, TransferState.Running);
            }
            try { dialog.Hide(); } catch { }
            task.TargetPath = target;
            TransferManager.Update(task, 0, 0, TransferState.Done);
            await new ContentDialog { XamlRoot = xamlRoot, Title = "下载完成", Content = $"已保存到 {folder}", CloseButtonText = "好" }.ShowAsync();
        }
        catch (OperationCanceledException)
        {
            try { dialog.Hide(); } catch { }
            TransferManager.Update(task, 0, 0, TransferState.Cancelled);
        }
        catch (Exception ex)
        {
            try { dialog.Hide(); } catch { }
            TransferManager.Update(task, 0, 0, TransferState.Failed, ex.Message);
            await new ContentDialog { XamlRoot = xamlRoot, Title = "下载失败", Content = ex.Message, CloseButtonText = "好" }.ShowAsync();
        }
    }
}
