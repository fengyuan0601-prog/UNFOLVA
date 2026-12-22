// SPDX-License-Identifier: MIT
using System.ComponentModel;
using Ideorin.Archiver.Core;

namespace Ideorin.Archiver.App;

public sealed class FileRow : INotifyPropertyChanged
{
    private readonly ArchiveItem? entry;
    private readonly ArchiveCatalog.DirectoryNode? directory;
    private bool expanded;
    private string checkText = "";
    private bool checkFailed;

    internal FileRow(string name, string key, ArchiveItem? entry, ArchiveCatalog.DirectoryNode? directory)
    {
        Name = name;
        Key = key;
        this.entry = entry;
        this.directory = directory;
    }

    public string Key { get; }
    public string Name { get; }
    public int Id => entry?.Id ?? -1;
    public bool Folder => directory != null;
    public bool Link => entry?.Link == true;
    public string Glyph => Folder ? "\uE8B7" : "\uE8A5";
    public long Bytes => Folder ? directory!.Bytes : entry?.Size ?? -1;
    public DateTime? Timestamp => entry?.Modified;
    public string Size => Folder || Bytes < 0 ? "—" : Display.Bytes(Bytes);
    public string Type => Folder ? "文件夹" : entry!.Link ? "链接条目" : Path.GetExtension(Key).TrimStart('.') is { Length: > 0 } extension ? extension.ToUpperInvariant() + " 文件" : "文件";
    public string Modified => entry?.ModifiedText ?? "—";
    public string SizeDetail => Folder
        ? $"{directory!.FileCount:N0} 个文件 · {(directory.UnknownSizes == 0 ? Display.Bytes(Bytes) : $"{Display.Bytes(Bytes)} 已知大小")}"
        : Bytes < 0 ? "未提供" : $"{Bytes:N0} 字节";
    public string PackedDetail => Folder ? "不适用" : entry!.SharedPacking ? "固实块共享" : entry.PackedSize < 0 ? "未提供" : $"{entry.PackedSize:N0} 字节";
    public string Checksum => entry?.Crc32 is uint crc ? $"CRC32 {crc:X8}" : "未提供校验值";
    public string Access => entry?.Link == true ? "链接条目 · 不可解压" : entry?.Encrypted == true ? "已加密" : "";
    public string CheckText => checkText;
    public bool CheckFailed => checkFailed;
    public string DetailsName => $"{(expanded ? "收起" : "展开")} {Name} 的详情";
    public bool Expanded
    {
        get => expanded;
        set
        {
            if (expanded == value) return;
            expanded = value;
            Notify(nameof(Expanded));
            Notify(nameof(DetailsName));
        }
    }

    internal void SetCheck(string text, bool failed = false)
    {
        if (checkText != text) { checkText = text; Notify(nameof(CheckText)); }
        if (checkFailed != failed) { checkFailed = failed; Notify(nameof(CheckFailed)); }
    }

    private void Notify(string property) => PropertyChanged?.Invoke(this, new(property));
    public event PropertyChangedEventHandler? PropertyChanged;
}
