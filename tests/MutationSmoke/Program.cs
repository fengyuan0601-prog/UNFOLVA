using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

if (args.Length != 2) throw new ArgumentException("Usage: MutationSmoke <actual worker.exe> <report.json>");
string worker = Path.GetFullPath(args[0]), reportPath = Path.GetFullPath(args[1]);
if (!reportPath.StartsWith(@"E:\", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Reports must stay on E:");
string root = Path.Combine(@"E:\Codex\Temp", "UnfolvaMutation-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
byte[] payload = Encoding.UTF8.GetBytes("Known archive content 中文😀\n" + new string('a', 4000)), original = Encoding.UTF8.GetBytes("user original");
byte[] zip;
using (var memory = new MemoryStream())
{
    using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, true)) { using var item = archive.CreateEntry("sentinel.txt", CompressionLevel.NoCompression).Open(); item.Write(payload); }
    zip = memory.ToArray();
}
byte[] tar;
using (var memory = new MemoryStream())
{
    using (var writer = new TarWriter(memory, TarEntryFormat.Ustar, true)) writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "sentinel.txt") { DataStream = new MemoryStream(payload, false) });
    tar = memory.ToArray();
}
byte[] gzip;
using (var memory = new MemoryStream()) { using (var stream = new GZipStream(memory, CompressionLevel.SmallestSize, true)) stream.Write(tar); gzip = memory.ToArray(); }
var samples = new List<(string Name, string Extension, byte[] Bytes, bool? ExpectedSuccess)>();
samples.Add(("zip-valid", ".zip", zip, true));
samples.Add(("zip-readonly-target", ".zip", zip, false));
var corrupt = (byte[])zip.Clone(); corrupt[corrupt.AsSpan().IndexOf(payload)] ^= 0x01; samples.Add(("zip-data-crc", ".zip", corrupt, false));
samples.Add(("zip-truncated-half", ".zip", zip[..(zip.Length / 2)], false));
samples.Add(("tar-valid", ".tar", tar, true));
// Declare more bytes than the real destination drive has available. No large data
// is allocated or written; this deterministically exercises the disk preflight.
ulong unavailable = checked((ulong)new DriveInfo("E").TotalSize + 1);
using (var memory = new MemoryStream())
{
    using var writer = new BinaryWriter(memory, Encoding.UTF8, true); byte[] name = Encoding.UTF8.GetBytes("sentinel.txt");
    void Extra() { writer.Write((ushort)1); writer.Write((ushort)16); writer.Write(unavailable); writer.Write((ulong)0); }
    writer.Write(0x04034b50u); writer.Write((ushort)45); for (int i = 0; i < 4; i++) writer.Write((ushort)0);
    writer.Write(0u); writer.Write(uint.MaxValue); writer.Write(uint.MaxValue); writer.Write((ushort)name.Length); writer.Write((ushort)20); writer.Write(name); Extra();
    uint offset = (uint)memory.Position;
    writer.Write(0x02014b50u); writer.Write((ushort)45); writer.Write((ushort)45); for (int i = 0; i < 4; i++) writer.Write((ushort)0);
    writer.Write(0u); writer.Write(uint.MaxValue); writer.Write(uint.MaxValue); writer.Write((ushort)name.Length); writer.Write((ushort)20);
    for (int i = 0; i < 3; i++) writer.Write((ushort)0); writer.Write(0u); writer.Write(0u); writer.Write(name); Extra();
    uint size = (uint)memory.Position - offset;
    writer.Write(0x06054b50u); writer.Write((ushort)0); writer.Write((ushort)0); writer.Write((ushort)1); writer.Write((ushort)1); writer.Write(size); writer.Write(offset); writer.Write((ushort)0);
    samples.Add(("zip-disk-space-preflight", ".zip", memory.ToArray(), false));
}
corrupt = (byte[])tar.Clone(); corrupt[10] ^= 1; samples.Add(("tar-header-checksum", ".tar", corrupt, false));
using (var memory = new MemoryStream())
{
    using (var writer = new TarWriter(memory, TarEntryFormat.Ustar, true)) writer.WriteEntry(new UstarTarEntry(TarEntryType.SymbolicLink, "unsafe") { LinkName = "../../outside.txt" });
    samples.Add(("tar-symbolic-link", ".tar", memory.ToArray(), false));
}
samples.Add(("tgz-valid", ".tar.gz", gzip, true));
corrupt = (byte[])gzip.Clone(); corrupt[^8] ^= 1; samples.Add(("tgz-footer-crc", ".tar.gz", corrupt, false));
corrupt = (byte[])gzip.Clone(); corrupt[^4] ^= 1; samples.Add(("tgz-footer-size", ".tar.gz", corrupt, false));
samples.Add(("tgz-truncated-footer-1", ".tar.gz", gzip[..^1], false));
samples.Add(("tgz-truncated-footer-8", ".tar.gz", gzip[..^8], false));
samples.Add(("tgz-truncated-half", ".tar.gz", gzip[..(gzip.Length / 2)], false));
samples.Add(("tgz-concatenated-members-rejected", ".tar.gz", gzip.Concat(gzip).ToArray(), false));
samples.Add(("tgz-trailing-bytes-rejected", ".tar.gz", gzip.Concat(new byte[] { 1, 2, 3 }).ToArray(), false));
var random = new Random(20261028);
for (int i = 0; i < 24; i++)
{
    corrupt = (byte[])zip.Clone(); int offset = random.Next(corrupt.Length); corrupt[offset] ^= (byte)(1 << random.Next(8));
    samples.Add(($"zip-mutation-{i:00}-offset-{offset}", ".zip", corrupt, null));
    corrupt = (byte[])tar.Clone(); offset = random.Next(512); corrupt[offset] ^= (byte)(1 << random.Next(8));
    samples.Add(($"tar-header-mutation-{i:00}-offset-{offset}", ".tar", corrupt, false));
}
var results = new List<object>(); int failures = 0;
foreach (var sample in samples)
{
    string file = Path.Combine(root, sample.Name + sample.Extension), destination = Path.Combine(root, sample.Name + "-output");
    File.WriteAllBytes(file, sample.Bytes); Directory.CreateDirectory(destination); File.WriteAllBytes(Path.Combine(destination, "sentinel.txt"), original);
    if (sample.Name == "zip-readonly-target") File.SetAttributes(Path.Combine(destination, "sentinel.txt"), FileAttributes.ReadOnly);
    var start = new ProcessStartInfo(worker) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8 };
    start.Environment["TEMP"] = @"E:\Codex\Temp"; start.Environment["TMP"] = @"E:\Codex\Temp";
    var watch = Stopwatch.StartNew(); using var process = Process.Start(start)!;
    Task<string> stdout = process.StandardOutput.ReadToEndAsync(), stderr = process.StandardError.ReadToEndAsync();
    long maxBytes = sample.Name == "zip-disk-space-preflight" ? long.MaxValue : 1_048_576;
    await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { Operation = "extract", Archive = file, Destination = destination, Conflict = "Overwrite", MaxBytes = maxBytes, MaxEntries = 128 })); await process.StandardInput.FlushAsync();
    Task exited = process.WaitForExitAsync();
    bool timeout = await Task.WhenAny(exited, Task.Delay(TimeSpan.FromSeconds(10))) != exited;
    if (timeout) { process.Kill(true); await process.WaitForExitAsync(); }
    string raw = await stdout; await stderr;
    JsonElement? outcome = null;
    foreach (string line in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries))
    {
        using var document = JsonDocument.Parse(line); if (document.RootElement.GetProperty("Kind").GetString() == "result") outcome = document.RootElement.Clone();
    }
    bool success = outcome?.GetProperty("Success").GetBoolean() ?? false;
    string? code = outcome?.TryGetProperty("Code", out var value) == true ? value.GetString() : null;
    bool bytesIntact = File.ReadAllBytes(file).SequenceEqual(sample.Bytes), safeOutput = true;
    foreach (string output in Directory.EnumerateFiles(destination, "*", SearchOption.AllDirectories))
    {
        byte[] content = File.ReadAllBytes(output);
        if (!content.SequenceEqual(payload) && !content.SequenceEqual(original)) safeOutput = false;
        if (output.EndsWith(".partial", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(output).StartsWith(".unfolva-guard-", StringComparison.Ordinal)) safeOutput = false;
    }
    bool passed = !timeout && outcome != null && bytesIntact && safeOutput && (sample.ExpectedSuccess == null || success == sample.ExpectedSuccess) && (success ? process.ExitCode == 0 : process.ExitCode != 0);
    if (sample.Name == "zip-disk-space-preflight" && code != "disk-full") passed = false;
    if (!passed) failures++;
    results.Add(new { sample.Name, passed, success, code, process.ExitCode, timeout, bytesIntact, safeOutput, milliseconds = watch.ElapsedMilliseconds, archiveSha256 = Convert.ToHexString(SHA256.HashData(sample.Bytes)) });
    Console.WriteLine($"{(passed ? "PASS" : "FAIL")} {sample.Name} success={success} code={code} timeout={timeout}");
}
var binaries = new[] { Path.GetFileName(worker), "Ideorin.Archiver.Worker.dll", "Archiver.Core.dll", "SharpCompress.dll", "Ideorin.Archiver.Worker.runtimeconfig.json" }
    .ToDictionary(name => name, name => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(worker)!, name)))));
string report = JsonSerializer.Serialize(new { date = DateTimeOffset.Now, seed = 20261028, worker, binaries, root, count = results.Count, failures, results }, new JsonSerializerOptions { WriteIndented = true });
Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!); File.WriteAllText(reportPath, report);
Console.WriteLine($"{results.Count - failures}/{results.Count} passed; report={reportPath}");
return failures == 0 ? 0 : 1;
