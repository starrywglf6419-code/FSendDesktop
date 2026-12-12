namespace FSendDesktop.Infrastructure;

public static class Format
{
    public static string FormatSize(long size)
    {
        if (size <= 0) return "0 B";
        if (size < 1024) return $"{size} B";
        if (size < 1024L * 1024) return $"{size / 1024.0:0.#} KB";
        if (size < 1024L * 1024 * 1024) return $"{size / 1024.0 / 1024:0.##} MB";
        if (size < 1024L * 1024 * 1024 * 1024) return $"{size / 1024.0 / 1024 / 1024:0.##} GB";
        return $"{size / 1024.0 / 1024 / 1024 / 1024:0.##} TB";
    }
}
