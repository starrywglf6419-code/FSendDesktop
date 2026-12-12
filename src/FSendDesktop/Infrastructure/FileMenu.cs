using System.Diagnostics;
using FSendDesktop.Models;
using FSendDesktop.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FSendDesktop.Infrastructure;

/// <summary>文件右键菜单（文件页 / 图库 / 相册内容 / 搜索页共用）：预览 / 下载 / 重命名 / 移动(图库与相册) / 复制 / 剪切 / 删除。</summary>
public static class FileMenu
{
    public static MenuFlyout Build(
        FileEntry entry,
        DeviceSession session,
        Page page,
        Action? onChanged,
        bool enableAlbumMove = false,
        string? currentAlbumPath = null,
        IReadOnlyList<FileEntry>? selectedEntries = null,
        Action<IReadOnlyList<FileEntry>, string>? onMoved = null)
    {
        var menu = new MenuFlyout();
        var owner = WindowHelper.FindOwnerWindow(page);

        var targets = selectedEntries is { Count: > 0 }
            ? selectedEntries
                .Where(t => t is not null && !string.IsNullOrWhiteSpace(t.AbsolutePath))
                .DistinctBy(t => t.AbsolutePath, StringComparer.OrdinalIgnoreCase)
                .ToList()
            : new List<FileEntry> { entry };
        if (!targets.Any(t => string.Equals(t.AbsolutePath, entry.AbsolutePath, StringComparison.OrdinalIgnoreCase)))
            targets = new List<FileEntry> { entry };

        bool multi = targets.Count > 1;

        if (!multi && FileIcons.IsMedia(entry.Name) && !entry.IsFolder)
        {
            var preview = new MenuFlyoutItem
            {
                Text = "预览",
                Icon = new FontIcon { Glyph = "\uE890" }
            };
            preview.Click += async (_, _) =>
                await Views.MediaViewerWindow.LaunchAsync(session, new List<FileEntry> { entry }, entry);
            menu.Items.Add(preview);
        }

        var dl = new MenuFlyoutItem
        {
            Text = multi ? $"下载 ({targets.Count} 项)" : "下载",
            Icon = new FontIcon { Glyph = "\uE896" }
        };
        dl.Click += async (_, _) =>
        {
            if (page.XamlRoot is not { } xr) return;
            if (!multi && !targets[0].IsFolder)
                await TransferHelper.DownloadOneAsync(session, targets[0], xr);
            else
                await DownloadManyAsync(session, targets, xr);
        };
        menu.Items.Add(dl);

        if (!multi)
        {
            var rn = new MenuFlyoutItem
            {
                Text = "重命名",
                Icon = new FontIcon { Glyph = "\uE8AC" }
            };
            rn.Click += async (_, _) =>
            {
                if (page.XamlRoot is not { } xr) return;
                var box = new TextBox { Text = entry.Name };
                var dialog = new ContentDialog
                {
                    XamlRoot = xr,
                    Title = "重命名",
                    Content = box,
                    PrimaryButtonText = "确定",
                    CloseButtonText = "取消"
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
                var newName = box.Text.Trim();
                if (newName.Length == 0 || newName == entry.Name) return;
                try
                {
                    await session.Client.RenameAsync(entry.AbsolutePath, newName);
                    ThumbLoader.Instance.Invalidate(entry.AbsolutePath);
                    onChanged?.Invoke();
                }
                catch (Exception ex) { await Info(xr, "重命名失败", ex.Message); }
            };
            menu.Items.Add(rn);
        }

        if (enableAlbumMove)
        {
            var move = new MenuFlyoutItem
            {
                Text = multi ? $"移动 ({targets.Count} 项)" : "移动",
                Icon = new FontIcon { Glyph = "\uE8DE" }
            };
            move.Click += async (_, _) =>
            {
                if (page.XamlRoot is not { } xr) return;
                await AlbumMoveDialog.ShowAsync(targets, session, xr, currentAlbumPath, onChanged, onMoved);
            };
            menu.Items.Add(move);
        }

        var cp = new MenuFlyoutItem
        {
            Text = multi ? $"复制 ({targets.Count} 项)" : "复制",
            Icon = new FontIcon { Glyph = "\uE8C8" }
        };
        cp.Click += (_, _) =>
        {
            if (owner is { } o) { o.ClipFiles = targets.ToList(); o.ClipIsMove = false; }
        };
        menu.Items.Add(cp);

        var cut = new MenuFlyoutItem
        {
            Text = multi ? $"剪切 ({targets.Count} 项)" : "剪切",
            Icon = new FontIcon { Glyph = "\uE8C6" }
        };
        cut.Click += (_, _) =>
        {
            if (owner is { } o) { o.ClipFiles = targets.ToList(); o.ClipIsMove = true; }
        };
        menu.Items.Add(cut);

        var del = new MenuFlyoutItem
        {
            Text = multi ? $"删除 ({targets.Count} 项)" : "删除",
            Icon = new FontIcon { Glyph = "\uE74D" }
        };
        del.Click += async (_, _) =>
        {
            if (page.XamlRoot is not { } xr) return;
            var confirm = new ContentDialog
            {
                XamlRoot = xr,
                Title = "确认删除",
                Content = multi
                    ? $"将删除手机上的 {targets.Count} 项，删除后无法恢复。"
                    : $"将删除手机上的「{entry.Name}」，删除后无法恢复。",
                PrimaryButtonText = "删除",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
            try
            {
                await session.Client.DeleteAsync(targets.Select(t => t.AbsolutePath).ToList());
                foreach (var t in targets) ThumbLoader.Instance.Invalidate(t.AbsolutePath);
                onChanged?.Invoke();
            }
            catch (Exception ex) { await Info(xr, "删除失败", ex.Message); }
        };
        menu.Items.Add(del);
        return menu;
    }

    private static async Task DownloadManyAsync(DeviceSession session, IReadOnlyList<FileEntry> entries, XamlRoot xamlRoot)
    {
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
        var bar = new ProgressBar { Maximum = 100, IsIndeterminate = true };
        var label = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Text = $"正在打包 {entries.Count} 项…"
        };
        panel.Children.Add(bar);
        panel.Children.Add(label);
        dialog.Closed += (_, _) => cts.Cancel();

        var client = session.Client;
        var uiQueue = bar.DispatcherQueue;
        var task = TransferManager.Register("下载", $"打包 {entries.Count} 项", 0);
        var sw = Stopwatch.StartNew();
        long lastDone = 0;

        try
        {
            _ = dialog.ShowAsync();
            var zipName = $"文件闪传_{DateTime.Now:yyyyMMdd_HHmmss}.zip";
            var targetPath = TransferHelper.UniquePath(folder, zipName);
            var paths = entries.Select(e => e.AbsolutePath).ToList();

            lastDone = await Task.Run(async () =>
            {
                var id = await client.CreateZipDownloadAsync(paths, cts.Token).ConfigureAwait(false);
                await using var stream = await client.DownloadZipStreamAsync(id, cts.Token).ConfigureAwait(false);
                return await TransferHelper.SaveStreamWithTempAsync(stream, targetPath, (done, elapsed) =>
                {
                    lastDone = done;
                    var mbps = done / 1024.0 / 1024 / Math.Max(0.5, elapsed);
                    uiQueue.TryEnqueue(() =>
                    {
                        label.Text = $"打包下载 · 已下载 {done / 1024.0 / 1024:0.##} MB · {mbps:0.#} MB/s";
                    });
                    TransferManager.Update(task, done, elapsed, TransferState.Running);
                }, cts.Token).ConfigureAwait(false);
            }, cts.Token);

            try { dialog.Hide(); } catch { }
            await Task.Delay(40);
            task.TargetPath = targetPath;
            TransferManager.Update(task, lastDone, sw.Elapsed.TotalSeconds, TransferState.Done);
            await Info(xamlRoot, "下载完成", $"已保存到 {folder}");
        }
        catch (OperationCanceledException)
        {
            try { dialog.Hide(); } catch { }
            TransferManager.Update(task, lastDone, sw.Elapsed.TotalSeconds, TransferState.Cancelled);
        }
        catch (Exception ex)
        {
            try { dialog.Hide(); } catch { }
            await Task.Delay(40);
            var errMsg = TransferHelper.FormatError(ex);
            Log.Error("Transfer", $"FileMenu batch download failed [{task.Title}]", ex);
            TransferManager.Update(task, lastDone, sw.Elapsed.TotalSeconds, TransferState.Failed, errMsg);
            await Info(xamlRoot, "下载失败", errMsg);
        }
    }

    private static async Task Info(XamlRoot xamlRoot, string title, string msg)
        => await new ContentDialog { XamlRoot = xamlRoot, Title = title, Content = msg, CloseButtonText = "好" }.ShowAsync();
}
