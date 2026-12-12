using CommunityToolkit.Mvvm.ComponentModel;
using FSendDesktop.Infrastructure;
using FSendDesktop.Models;

namespace FSendDesktop.ViewModels;

/// <summary>侧栏条目（位置 / 分类）。</summary>
public class SideEntryVM : ObservableObject
{
    private string _title = "";
    public string Title
    {
        get => _title;
        set => SetProperty(ref _title, value);
    }

    private string _glyph = "\uE7C3";
    public string Glyph
    {
        get => _glyph;
        set => SetProperty(ref _glyph, value);
    }

    /// <summary>位置模式：目标路径；分类模式：分类键。</summary>
    private string? _path;
    public string? Path
    {
        get => _path;
        set => SetProperty(ref _path, value);
    }

    private string? _category;
    public string? Category
    {
        get => _category;
        set => SetProperty(ref _category, value);
    }
}

/// <summary>面包屑条目。</summary>
public class CrumbVM : ObservableObject
{
    private string _title = "";
    public string Title
    {
        get => _title;
        set => SetProperty(ref _title, value);
    }

    /// <summary>目标路径；null 表示当前层级（不可点）。</summary>
    private string? _path;
    public string? Path
    {
        get => _path;
        set => SetProperty(ref _path, value);
    }
}

/// <summary>图库时间线分组（年/月/日）——继承 List 以满足 CollectionViewSource 分组约定。</summary>
public class PhotoGroupVM : List<FSendDesktop.Models.FileEntry>
{
    public string Label { get; set; } = "";
}

/// <summary>文件条目视图模型。</summary>
public class FileItemVM : ObservableObject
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
