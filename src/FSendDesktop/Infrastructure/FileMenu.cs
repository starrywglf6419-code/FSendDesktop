using FSendDesktop.Models;
using FSendDesktop.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FSendDesktop.Infrastructure;

/// <summary>文件右键菜单（文件页 / 图库 / 相册内容 / 搜索页共用）：预览 / 下载 / 重命名 / 删除 / 复制 / 剪切。</summary>
public static class FileMenu
{
    public static MenuFlyout Build(FileEntry entry, DeviceSession session, Page page, Action? onChanged)
    {
        var menu = new MenuFlyout();
        var owner = WindowHelper.FindOwnerWindow(page);

        if (FileIcons.IsMedia(entry.Name) && !entry.IsFolder)
        {
            var preview = new MenuFlyoutItem { Text = "预览" };
            preview.Click += async (_, _) =>
                await Views.MediaViewerWindow.LaunchAsync(session, new List<FileEntry> { entry }, entry);
            menu.Items.Add(preview);
        }

        var dl = new MenuFlyoutItem { Text = "下载" };
        dl.Click += async (_, _) => await TransferHelper.DownloadOneAsync(session, entry, page.XamlRoot!);
        menu.Items.Add(dl);

        var rn = new MenuFlyoutItem { Text = "重命名" };
        rn.Click += async (_, _) =>
        {
            var box = new TextBox { Text = entry.Name };
            var dialog = new ContentDialog
            {
                XamlRoot = page.XamlRoot!,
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
                onChanged?.Invoke();
            }
            catch (Exception ex) { await Info(page, "重命名失败", ex.Message); }
        };
        menu.Items.Add(rn);

        var cp = new MenuFlyoutItem { Text = "复制" };
        cp.Click += (_, _) =>
        {
            if (owner is { } o) { o.ClipFiles = new List<FileEntry> { entry }; o.ClipIsMove = false; }
        };
        menu.Items.Add(cp);

        var cut = new MenuFlyoutItem { Text = "剪切" };
        cut.Click += (_, _) =>
        {
            if (owner is { } o) { o.ClipFiles = new List<FileEntry> { entry }; o.ClipIsMove = true; }
        };
        menu.Items.Add(cut);

        var del = new MenuFlyoutItem { Text = "删除" };
        del.Click += async (_, _) =>
        {
            var confirm = new ContentDialog
            {
                XamlRoot = page.XamlRoot!,
                Title = "确认删除",
                Content = $"将删除手机上的「{entry.Name}」，删除后无法恢复。",
                PrimaryButtonText = "删除",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
            try
            {
                await session.Client.DeleteAsync(new List<string> { entry.AbsolutePath });
                onChanged?.Invoke();
            }
            catch (Exception ex) { await Info(page, "删除失败", ex.Message); }
        };
        menu.Items.Add(del);
        return menu;
    }

    private static async Task Info(Page page, string title, string msg)
        => await new ContentDialog { XamlRoot = page.XamlRoot!, Title = title, Content = msg, CloseButtonText = "好" }.ShowAsync();
}
