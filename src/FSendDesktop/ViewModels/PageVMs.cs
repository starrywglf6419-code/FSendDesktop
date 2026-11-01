using FSendDesktop.Infrastructure;
using FSendDesktop.Models;

namespace FSendDesktop.ViewModels;

/// <summary>侧栏条目（位置 / 分类）。</summary>
public class SideEntryVM
{
    public string Title { get; set; } = "";
    public string Glyph { get; set; } = "\uE7C3";
    /// <summary>位置模式：目标路径；分类模式：分类键。</summary>
    public string? Path { get; set; }
    public string? Category { get; set; }
}

/// <summary>面包屑条目。</summary>
public class CrumbVM
{
    public string Title { get; set; } = "";
    /// <summary>目标路径；null 表示当前层级（不可点）。</summary>
    public string? Path { get; set; }
}

/// <summary>图库时间线分组（年/月/日）——继承 List 以满足 CollectionViewSource 分组约定。</summary>
public class PhotoGroupVM : List<FSendDesktop.Models.FileEntry>
{
    public string Label { get; set; } = "";
}

/// <summary>文件条目视图模型。</summary>
public class FileItemVM
{
    public FileEntry Entry { get; }

    public FileItemVM(FileEntry e) => Entry = e;

    public string Name => Entry.Name;
    public bool IsFolder => Entry.IsFolder;
    public string Glyph => FileIcons.ForName(Entry.Name, Entry.IsFolder, Entry.IsApplication).Glyph;
    public string SizeText => Entry.IsFolder
        ? (Entry.FileCount > 0 ? $"{Entry.FileCount} 项" : "")
        : FormatSize(Entry.Size);
    public string DateText => Entry.UpdateTimestamp > 0
        ? DateTimeOffset.FromUnixTimeMilliseconds(Entry.UpdateTimestamp).LocalDateTime.ToString("yyyy/M/d HH:mm")
        : "";

    public static string FormatSize(long size) => Infrastructure.Format.FormatSize(size);
}
