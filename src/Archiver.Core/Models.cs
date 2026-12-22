using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Ideorin.Archiver.Core;

public enum ConflictPolicy { Skip, Rename, Overwrite }
// Settable rather than init-only: build-time JSON metadata then keeps the defaults of properties a request leaves out.
public sealed record ArchiveRequest
{
    public string Operation { get; set; } = "list";
    public string Archive { get; set; } = "";
    public string Destination { get; set; } = "";
    public string[] Sources { get; set; } = [];
    public string Format { get; set; } = "zip";
    public string? Password { get; set; }
    public int Level { get; set; } = 5;
    public bool EncryptHeaders { get; set; } = true;
    public int? CodePage { get; set; }
    public int[]? Selected { get; set; }
    // Entries an earlier attempt of the same task already wrote (needs ExpectedArchiveStamp). They are not written again,
    // so a retry under "keep both" does not add a second copy of each.
    public int[]? Done { get; set; }
    public string? ExpectedArchiveStamp { get; set; }
    public ConflictPolicy Conflict { get; set; } = ConflictPolicy.Rename;
    public long MaxBytes { get; set; } = 100L * 1024 * 1024 * 1024;
    public int MaxEntries { get; set; } = 1_000_000;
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
    // Progress of the whole task, 0-100; absent while the total is unknown.
    public int? Percent { get; init; }
    public int Completed { get; init; }
    public int Skipped { get; init; }
    public string? FailedEntry { get; init; }
    public int? FailedEntryId { get; init; }
    public int? VerifiedEntryId { get; init; }
    public int? CommittedEntryId { get; init; }
    public ArchiveItem[]? Items { get; init; }
    public string? ArchiveStamp { get; init; }
    public bool Success { get; init; }
}
public static class Protocol
{
    // Contract metadata is generated at build time, so a new worker process does not build it by reflection before
    // it can read its request. The reflection resolver stays as a fallback; the JSON text is unchanged.
    public static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter() },
        TypeInfoResolver = JsonTypeInfoResolver.Combine(ProtocolContext.Default, new DefaultJsonTypeInfoResolver())
    };
}
[JsonSerializable(typeof(ArchiveRequest))]
[JsonSerializable(typeof(WorkerEvent))]
internal sealed partial class ProtocolContext : JsonSerializerContext
{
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
    public string? Entry { get; init; }
    public int? EntryId { get; init; }
}
