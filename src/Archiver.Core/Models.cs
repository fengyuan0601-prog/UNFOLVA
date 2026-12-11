using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ideorin.Archiver.Core;

public enum ConflictPolicy { Skip, Rename, Overwrite }
public sealed record ArchiveRequest
{
    public string Operation { get; init; } = "list";
    public string Archive { get; init; } = "";
    public string Destination { get; init; } = "";
    public string[] Sources { get; init; } = [];
    public string Format { get; init; } = "zip";
    public string? Password { get; init; }
    public int Level { get; init; } = 5;
    public bool EncryptHeaders { get; init; } = true;
    public int? CodePage { get; init; }
    public int[]? Selected { get; init; }
    public string? ExpectedArchiveStamp { get; init; }
    public ConflictPolicy Conflict { get; init; } = ConflictPolicy.Rename;
    public long MaxBytes { get; init; } = 100L * 1024 * 1024 * 1024;
    public int MaxEntries { get; init; } = 1_000_000;
}
public sealed record ArchiveItem(int Id, string Key, long Size, long PackedSize, bool Directory,
    bool Encrypted, DateTime? Modified, bool Link)
{
    public uint? Crc32 { get; init; }
    public bool SharedPacking { get; init; }
    // Display helpers are derived on each side of the pipe and are not sent over it.
    [JsonIgnore] public string Name => Key.TrimEnd('/').Split('/').Last();
    [JsonIgnore] public string SizeText => Directory ? "—" : Display.Bytes(Size);
    [JsonIgnore] public string TypeText => Directory ? "文件夹" : (Link ? "链接（不提取）" : Path.GetExtension(Name).TrimStart('.').ToUpperInvariant() + " 文件");
    // Archive times are stored as UTC; show them in the user's time zone.
    [JsonIgnore] public string ModifiedText => Modified is DateTime m
        ? (m.Kind == DateTimeKind.Local ? m : DateTime.SpecifyKind(m, DateTimeKind.Utc).ToLocalTime()).ToString("yyyy-MM-dd HH:mm") : "—";
}
public sealed record WorkerEvent
{
    public string Kind { get; init; } = "progress";
    public string Message { get; init; } = "";
    public string? Code { get; init; }
    public string? Path { get; init; }
    public long Bytes { get; init; }
    public long? TotalBytes { get; init; }
    public int Completed { get; init; }
    public int Skipped { get; init; }
    public string? FailedEntry { get; init; }
    public int? FailedEntryId { get; init; }
    public int? VerifiedEntryId { get; init; }
    public ArchiveItem[]? Items { get; init; }
    public string? ArchiveStamp { get; init; }
    public bool Success { get; init; }
}
public static class Protocol
{
    public static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };
}
public static class Display
{
    public static string Bytes(long size)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double n = size; int i = 0;
        while (n >= 1024 && i < units.Length - 1) { n /= 1024; i++; }
        return $"{n:0.##} {units[i]}";
    }
}
public sealed class ArchiveProblem(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
