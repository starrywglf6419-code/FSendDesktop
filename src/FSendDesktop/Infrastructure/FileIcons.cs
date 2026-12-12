namespace FSendDesktop.Infrastructure;

/// <summary>按扩展名给出图标与颜色（沿用官方网页的分类气质）。</summary>
public static class FileIcons
{
    public record IconInfo(string Glyph, string ColorKey);

    public static IconInfo ForName(string name, bool isFolder, bool isApplication)
    {
        if (isFolder) return new("\uE8B7", "AppAccentBrush");          // 文件夹
        if (isApplication) return new("\uE71D", "AppAccentBrush");     // 应用

        var ext = System.IO.Path.GetExtension(name ?? "").ToLowerInvariant();
        return ext switch
        {
            ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".bmp" or ".heic" or ".svg"
                => new("\uEB9F", "AppAccentBrush"),                     // 图片
            ".mp4" or ".mkv" or ".mov" or ".avi" or ".webm" or ".3gp"
                => new("\uE714", "AppAccentBrush"),                     // 视频
            ".mp3" or ".flac" or ".wav" or ".aac" or ".ogg" or ".m4a"
                => new("\uE8D6", "AppAccentBrush"),                     // 音乐
            ".zip" or ".rar" or ".7z" or ".tar" or ".gz"
                => new("\uE8B4", "AppAccentBrush"),                     // 压缩包
            ".apk" => new("\uE95A", "AppAccentBrush"),                  // 安装包
            ".doc" or ".docx" or ".wps" => new("\uE8A5", "AppAccentBrush"),
            ".xls" or ".xlsx" or ".csv" => new("\uE9F9", "AppAccentBrush"),
            ".ppt" or ".pptx" => new("\uE9F6", "AppAccentBrush"),
            ".pdf" => new("\uEA90", "AppAccentBrush"),
            ".txt" or ".md" or ".json" or ".xml" or ".log" => new("\uE8A5", "AppAccentBrush"),
            _ => new("\uE7C3", "AppInkTertiaryBrush")                   // 其他文件
        };
    }

    public static bool IsImage(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        var ext = System.IO.Path.GetExtension(name).ToLowerInvariant();
        return ext is ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".bmp" or ".heic";
    }

    /// <summary>可进媒体查看器的类型（图片/视频/音频）。</summary>
    public static bool IsMedia(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        var ext = System.IO.Path.GetExtension(name).ToLowerInvariant();
        return IsImage(name)
            || ext is ".mp4" or ".mkv" or ".mov" or ".avi" or ".webm" or ".3gp" or ".m4v"
            || ext is ".mp3" or ".flac" or ".wav" or ".aac" or ".ogg" or ".m4a";
    }
}
