using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ideorin.Archiver.Core;

string project = Path.GetFullPath(args[0]);
string root = Path.Combine(@"E:\Codex\Temp", "UnfolvaExtended-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root); Environment.SetEnvironmentVariable("TEMP", @"E:\Codex\Temp");
Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
var engine = new ArchiveEngine(Path.Combine(project, "third_party", "engine", "7za.exe"), ex => Console.WriteLine(ex.ToString()));
var results = new List<object>(); int failures = 0;
void Assert(bool value, string message) { if (!value) throw new Exception(message); }
void Case(string name, Action test)
{
    var watch = Stopwatch.StartNew();
    try { test(); results.Add(new { name, passed = true, elapsedMs = watch.ElapsedMilliseconds }); Console.WriteLine("PASS " + name); }
    catch (Exception ex) { failures++; results.Add(new { name, passed = false, elapsedMs = watch.ElapsedMilliseconds, detail = ex.ToString() }); Console.WriteLine("FAIL " + name + ": " + ex); }
}
WorkerEvent Run(ArchiveRequest r, Action<WorkerEvent>? progress = null, CancellationToken token = default) => engine.Execute(r, progress ?? (_ => { }), token);
void Good(WorkerEvent result) => Assert(result.Success, result.Code + ": " + result.Message);
string Zip(string name, string key, byte[] data, Encoding? encoding = null)
{
    string path = Path.Combine(root, name);
    using var file = File.Create(path); using var zip = new ZipArchive(file, ZipArchiveMode.Create, false, encoding);
    using var stream = zip.CreateEntry(key).Open(); stream.Write(data); return path;
}
string Tar(string name, bool gzip)
{
    string path = Path.Combine(root, name);
    using var file = File.Create(path); using Stream compressed = gzip ? new GZipStream(file, CompressionLevel.Optimal, true) : new MemoryStream();
    using var writer = new TarWriter(gzip ? compressed : file, TarEntryFormat.Pax, true);
    writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "空目录/"));
    writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "资料/中文😀.txt") { DataStream = new MemoryStream(Encoding.UTF8.GetBytes("known tar content\n")) });
    return path;
}
foreach (bool gzip in new[] { false, true }) Case(gzip ? "TAR.GZ lists inner TAR and preserves Unicode + empty directory" : "TAR Unicode + empty directory", () =>
{
    string archive = Tar(gzip ? "样本.tar.gz" : "样本.tar", gzip), target = Path.Combine(root, "tar-" + gzip);
    var list = Run(new() { Archive = archive }); Good(list);
    Assert(list.Items!.Any(x => x.Key == "资料/中文😀.txt"), "inner TAR entries unavailable");
    Good(Run(new() { Operation = "extract", Archive = archive, Destination = target }));
    Assert(File.ReadAllText(Path.Combine(target, "资料/中文😀.txt")) == "known tar content\n", "TAR content mismatch");
    Assert(Directory.Exists(Path.Combine(target, "空目录")), "empty directory lost");
});
Case("Corrupt GZip trailer cannot report success", () =>
{
    string path = Tar("bad.tar.gz", true); byte[] bytes = File.ReadAllBytes(path); bytes[^8] ^= 0x80; File.WriteAllBytes(path, bytes);
    Assert(!Run(new() { Operation = "extract", Archive = path, Destination = Path.Combine(root, "bad-gzip") }).Success, "GZip corruption succeeded");
});
foreach (var type in new[] { TarEntryType.SymbolicLink, TarEntryType.HardLink }) Case("TAR refuses " + type, () =>
{
    string path = Path.Combine(root, type + ".tar");
    using (var writer = new TarWriter(File.Create(path))) writer.WriteEntry(new PaxTarEntry(type, "link") { LinkName = "../outside" });
    var result = Run(new() { Operation = "extract", Archive = path, Destination = Path.Combine(root, "link-" + type) });
    Assert(!result.Success && result.Code == "unsafe-link", result.Code + result.Message);
});
foreach (int codepage in new[] { 936, 932 }) Case("Legacy ZIP encoding preview + extraction " + codepage, () =>
{
    string name = codepage == 936 ? "旧编码中文.txt" : "日本語.txt";
    string path = Zip("legacy-" + codepage + ".zip", name, [10, 20, 30], Encoding.GetEncoding(codepage));
    var list = Run(new() { Archive = path, CodePage = codepage }); Good(list); Assert(list.Items!.Single().Key == name, "filename decoding failed");
    string target = Path.Combine(root, "legacy-" + codepage); Good(Run(new() { Operation = "extract", Archive = path, Destination = target, CodePage = codepage }));
    Assert(File.ReadAllBytes(Path.Combine(target, name)).SequenceEqual(new byte[] { 10, 20, 30 }), "content mismatch");
});
Case("UTF-8 ZIP flag wins over selected legacy encoding", () =>
{
    string path = Zip("utf.zip", "中文😀.txt", [1, 2], Encoding.UTF8);
    var list = Run(new() { Archive = path, CodePage = 932 }); Good(list); Assert(list.Items!.Single().Key == "中文😀.txt", "UTF metadata ignored");
});
Case("Read-only conflict fails without changing original", () =>
{
    string path = Zip("readonly.zip", "keep.txt", Encoding.UTF8.GetBytes("replacement")), target = Path.Combine(root, "readonly");
    Directory.CreateDirectory(target); string keep = Path.Combine(target, "keep.txt"); File.WriteAllText(keep, "original"); File.SetAttributes(keep, FileAttributes.ReadOnly);
    try { Assert(!Run(new() { Operation = "extract", Archive = path, Destination = target, Conflict = ConflictPolicy.Overwrite }).Success, "read-only overwrite reported success"); Assert(File.ReadAllText(keep) == "original", "original changed"); }
    finally { File.SetAttributes(keep, FileAttributes.Normal); }
});
Case("ZIP64 65,540 entries list and selected extraction", () =>
{
    string path = Path.Combine(root, "many-zip64.zip");
    using (var file = File.Create(path)) using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
        for (int i = 0; i < 65540; i++) { using var stream = zip.CreateEntry($"item-{i:D6}.txt").Open(); stream.WriteByte((byte)(i % 251)); }
    var list = Run(new() { Archive = path }); Good(list); Assert(list.Items!.Length == 65540, "ZIP64 count overflow");
    string target = Path.Combine(root, "many-select"); Good(Run(new() { Operation = "extract", Archive = path, Destination = target, Selected = [0, 65539] }));
    Assert(Directory.GetFiles(target).Length == 2 && File.ReadAllBytes(Path.Combine(target, "item-065539.txt"))[0] == 65539 % 251, "selected output mismatch");
    Assert(Run(new() { Archive = path, MaxEntries = 10 }).Code == "limit", "entry limit absent");
});
Case("ZIP64 file above 4 GiB: stream creation, extraction, independent SHA256", () =>
{
    const long length = (1L << 32) + 12345;
    Assert(new DriveInfo("E").AvailableFreeSpace > length * 2, "insufficient controlled-test disk space");
    string path = Path.Combine(root, "large-zip64.zip"), target = Path.Combine(root, "large");
    byte[] buffer = new byte[1024 * 1024]; using var expected = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    using (var file = File.Create(path)) using (var zip = new ZipArchive(file, ZipArchiveMode.Create)) using (var stream = zip.CreateEntry("大文件.bin", CompressionLevel.Fastest).Open())
        for (long offset = 0; offset < length;) { int size = (int)Math.Min(buffer.Length, length - offset); stream.Write(buffer, 0, size); expected.AppendData(buffer, 0, size); offset += size; }
    var list = Run(new() { Archive = path }); Good(list); Assert(list.Items!.Single().Size == length, "64-bit size lost");
    Good(Run(new() { Operation = "extract", Archive = path, Destination = target }));
    using var output = File.OpenRead(Path.Combine(target, "大文件.bin")); Assert(output.Length == length, "length mismatch");
    Assert(SHA256.HashData(output).SequenceEqual(expected.GetHashAndReset()), "large SHA256 mismatch");
});
string fixtures = Path.Combine(Environment.GetEnvironmentVariable("UNFOLVA_TEST_FIXTURES") ?? @"E:\Codex\Temp\Archiver\sharpcompress-0.50.7\tests\TestArchives", "Archives");
foreach (string fixture in new[] { "Zip.deflate.pkware.zip", "Zip.deflate.WinzipAES.zip" })
    Case("Encrypted ZIP content + wrong password " + fixture, () =>
    {
        string path = Path.Combine(fixtures, fixture), target = Path.Combine(root, fixture + "-out");
        bool pkware = fixture.Contains("pkware");
        // Public fixture passwords are documented by upstream extraction tests.
        Good(Run(new() { Operation = "extract", Archive = path, Destination = target, Password = pkware ? "12345678" : "test" }));
        string original = Path.Combine(Path.GetDirectoryName(fixtures)!, "Original");
        var files = Directory.GetFiles(target, "*", SearchOption.AllDirectories);
        Assert(files.Length > 0, "no output");
        foreach (string file in files)
        {
            using var actual = File.OpenRead(file);
            byte[] expectedHash;
            if (pkware)
            {
                Assert(files.Length == 1, "public PKWARE fixture changed");
                var start = new ProcessStartInfo(Path.Combine(project, "third_party", "engine", "7za.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, ArgumentList = { "x", "-so", "-p12345678", path } };
                using var independent = Process.Start(start)!; var error = independent.StandardError.ReadToEndAsync();
                using var expected = new MemoryStream(); independent.StandardOutput.BaseStream.CopyTo(expected); independent.WaitForExit(); error.GetAwaiter().GetResult();
                Assert(independent.ExitCode == 0, "independent PKWARE extraction failed");
                expectedHash = SHA256.HashData(expected.ToArray());
            }
            else { using var expected = File.OpenRead(Path.Combine(original, Path.GetRelativePath(target, file))); expectedHash = SHA256.HashData(expected); }
            Assert(SHA256.HashData(actual).SequenceEqual(expectedHash), "encrypted content mismatch");
        }
        Assert(!Run(new() { Operation = "test", Archive = path, Password = "deliberately-wrong" }).Success, "wrong password reported success");
    });
// Upstream's encryptedFiles fixture only tests encrypted-flag detection and has
// no documented password. Do not turn a guessed password into an engine failure.
foreach (string fixture in new[] { "7Zip.solid.7z", "7Zip.LZMA.Aes.7z", "7Zip.LZMA2.Aes.7z" })
    Case("7z upstream fixture integrity " + fixture, () => Good(Run(new() { Operation = "test", Archive = Path.Combine(fixtures, fixture), Password = "testpassword" })));
Case("Solid 7z selected middle entry matches full extraction", () =>
{
    string path = Path.Combine(fixtures, "7Zip.solid.7z"); var list = Run(new() { Archive = path }); Good(list);
    var files = list.Items!.Where(x => !x.Directory).ToArray(); var entry = files[files.Length / 2];
    string all = Path.Combine(root, "solid-all"), selected = Path.Combine(root, "solid-middle");
    Good(Run(new() { Operation = "extract", Archive = path, Destination = all }));
    Good(Run(new() { Operation = "extract", Archive = path, Destination = selected, Selected = [entry.Id] }));
    using var first = File.OpenRead(Path.Combine(all, entry.Key)); using var second = File.OpenRead(Path.Combine(selected, entry.Key));
    Assert(SHA256.HashData(first).SequenceEqual(SHA256.HashData(second)), "solid selection changed bytes");
    using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
    Assert(Run(new() { Operation = "test", Archive = path }, null, cancellation.Token).Code == "cancelled", "pre-cancel ignored");
});
var report = new { runAt = DateTimeOffset.Now, environment = Environment.OSVersion.VersionString, root, failures,
    peakWorkingSetBytes = Process.GetCurrentProcess().PeakWorkingSet64,
    notExecuted = new[] { "7Zip.encryptedFiles.7z extraction: upstream provides no password; covered encryption combinations use independently known-password fixtures instead." }, results };
File.WriteAllText(Path.Combine(project, "docs", "test-results", "extended.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"{results.Count - failures}/{results.Count} extended checks passed. {root}");
return failures == 0 ? 0 : 1;
