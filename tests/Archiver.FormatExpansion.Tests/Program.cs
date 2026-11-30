using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ideorin.Archiver.Core;
using SharpCompress.Compressors.ZStandard;
using SharpCompress.Compressors.ZStandard.Unsafe;

if (args.Length is < 1 or > 3)
    throw new ArgumentException("Usage: Archiver.FormatExpansion.Tests <new report directory on E:> [7za.exe] [fixed TestArchives root]");
string reportRoot = Path.GetFullPath(args[0]);
if (!reportRoot.StartsWith(@"E:\", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("All generated material must stay on E:");
string enginePath = Path.GetFullPath(args.Length > 1 ? args[1] : Path.Combine(Environment.CurrentDirectory, "third_party", "engine", "7za.exe"));
string? upstream = args.Length > 2 ? Path.GetFullPath(args[2]) : null;
string reportFile = Path.Combine(reportRoot, "format-expansion-regression.json");
if (File.Exists(reportFile)) throw new IOException("Choose a new report directory; previous results are retained.");
Directory.CreateDirectory(reportRoot);
string runRoot = Path.Combine(reportRoot, "run-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(runRoot);
string tempRoot = Path.Combine(runRoot, "temp"); Directory.CreateDirectory(tempRoot);
Environment.SetEnvironmentVariable("TEMP", tempRoot); Environment.SetEnvironmentVariable("TMP", tempRoot);
Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
var engine = new ArchiveEngine(enginePath);
var rows = new List<object>(); var externalRuns = new List<object>(); var fixtures = new List<object>();
var compressionCache = new Dictionary<(string, string), byte[]>();
int failures = 0, sequence = 0;
byte[] plain = Encoding.UTF8.GetBytes("独立文件 · UNFOLVA format expansion\n内容完整，原文件保持不变。\n");
byte[] data = Enumerable.Range(0, 4096).Select(i => (byte)((i * 37 + 19) % 251)).ToArray();
var expectedFiles = new Dictionary<string, byte[]>(StringComparer.Ordinal)
{
    ["中文/说明.txt"] = plain, ["empty.txt"] = [], ["data.bin"] = data
};
string[] expectedDirectories = ["中文", "空目录"];
var clock = Stopwatch.StartNew();
string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
string FileHash(string path) => Hash(File.ReadAllBytes(path));
void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
void Good(WorkerEvent result) => Assert(result.Success, $"{result.Code}: {result.Message}");
string Fresh(string name) => Path.Combine(runRoot, (++sequence).ToString("D4") + "-" + name);
void Check(string name, Action test)
{
    var timer = Stopwatch.StartNew();
    try { test(); rows.Add(new { name, passed = true, milliseconds = timer.ElapsedMilliseconds }); Console.WriteLine("PASS " + name); }
    catch (Exception error) { failures++; rows.Add(new { name, passed = false, milliseconds = timer.ElapsedMilliseconds, error = error.ToString() }); Console.WriteLine("FAIL " + name + ": " + error.Message); }
}
void AssertNoTemporaryFiles()
{
    string[] leaked = Directory.GetFiles(tempRoot, "*", SearchOption.AllDirectories);
    Assert(leaked.Length == 0, "Temporary files remain: " + string.Join(", ", leaked.Select(Path.GetFileName)));
}
byte[] MakeTar(Dictionary<string, byte[]> files, IEnumerable<string>? directories = null, string? link = null)
{
    using var stream = new MemoryStream();
    using (var writer = new TarWriter(stream, TarEntryFormat.Pax, true))
    {
        foreach (string directory in directories ?? []) writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, directory + "/"));
        foreach (var item in files)
        {
            using var content = new MemoryStream(item.Value, false);
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, item.Key) { DataStream = content });
        }
        if (link != null) writer.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "link") { LinkName = link });
    }
    return stream.ToArray();
}
int TarTerminator(byte[] bytes)
{
    int offset = 0;
    while (offset + 512 <= bytes.Length)
    {
        if (bytes.AsSpan(offset, 512).IndexOfAnyExcept((byte)0) < 0) return offset;
        string octal = Encoding.ASCII.GetString(bytes, offset + 124, 12).Trim('\0', ' ');
        long length = octal.Length == 0 ? 0 : Convert.ToInt64(octal, 8);
        offset = checked(offset + 512 + (int)((length + 511) / 512 * 512));
    }
    throw new InvalidOperationException("Fixture TAR has no terminator.");
}
byte[] Run7za(params string[] arguments)
{
    var start = new ProcessStartInfo(enginePath) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = runRoot, RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (string value in arguments) start.ArgumentList.Add(value);
    using var process = Process.Start(start) ?? throw new IOException("Cannot start the independent 7za tool.");
    using var output = new MemoryStream();
    Task copy = process.StandardOutput.BaseStream.CopyToAsync(output);
    Task<string> error = process.StandardError.ReadToEndAsync();
    if (!process.WaitForExit(60_000))
    {
        process.Kill(entireProcessTree: true); process.WaitForExit();
        Task.WhenAll(copy, error).GetAwaiter().GetResult();
        throw new TimeoutException("Independent fixture tool timed out.");
    }
    Task.WhenAll(copy, error).GetAwaiter().GetResult();
    externalRuns.Add(new { arguments, exitCode = process.ExitCode, outputBytes = output.Length, outputSha256 = Hash(output.ToArray()), stderr = error.Result });
    Assert(process.ExitCode == 0, "Independent 7za operation failed: " + process.ExitCode + " " + error.Result);
    return output.ToArray();
}
byte[] Compress(string kind, byte[] input)
{
    var key = (kind, Hash(input)); if (compressionCache.TryGetValue(key, out var cached)) return cached;
    byte[] result;
    if (kind == "gz" && input.Length == 0)
    {
        // A .NET GZipStream that never writes data may emit zero bytes, which is
        // not a valid empty GZip member. Use the independent encoder for this case.
        string source = Fresh("empty-source.txt"), archive = Fresh("empty-fixture.gz");
        File.WriteAllBytes(source, input);
        Run7za("a", "-tgzip", "-y", "-bd", "-bso0", archive, source);
        result = File.ReadAllBytes(archive);
        Assert(result.Length >= 20 && Run7za("x", "-so", "-bd", "-bsp0", "--", archive).Length == 0, "Invalid empty GZip fixture.");
    }
    else if (kind == "gz")
    {
        using var stream = new MemoryStream();
        using (var gzip = new GZipStream(stream, CompressionLevel.Optimal, true)) gzip.Write(input);
        result = stream.ToArray();
    }
    else if (kind == "zst")
    {
        using var compressor = new Compressor(3);
        compressor.SetParameter(ZSTD_cParameter.ZSTD_c_checksumFlag, 1);
        result = compressor.Wrap(input).ToArray();
    }
    else
    {
        string source = Fresh("fixture-source.tar"), archive = Fresh("fixture." + kind);
        File.WriteAllBytes(source, input);
        Run7za("a", kind == "bz2" ? "-tbzip2" : "-txz", "-mx=1", "-y", "-bd", "-bso0", archive, source);
        result = File.ReadAllBytes(archive);
        Assert(FileHash(source) == key.Item2, "Fixture writer changed its input.");
    }
    compressionCache.Add(key, result); return result;
}
byte[] NamedGzip(byte[] bytes, string fileName)
{
    // The byte stream is valid GZip; this deliberately untrusted header does not
    // supply an output path. The tested contract derives names from the outer file.
    var header = bytes[..10].ToList(); header[3] |= 8;
    header.AddRange(Encoding.UTF8.GetBytes(fileName)); header.Add(0); header.AddRange(bytes[10..]);
    return header.ToArray();
}
string Fixture(string name, byte[] bytes)
{
    string path = Fresh(name); File.WriteAllBytes(path, bytes);
    fixtures.Add(new { path, bytes = bytes.Length, sha256 = Hash(bytes) }); return path;
}
void VerifyTree(string destination, IReadOnlyDictionary<string, byte[]> files, IEnumerable<string> directories)
{
    string[] actualFiles = Directory.GetFiles(destination, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(destination, p).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();
    string[] actualDirs = Directory.GetDirectories(destination, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(destination, p).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();
    Assert(actualFiles.SequenceEqual(files.Keys.Order(StringComparer.Ordinal)), "Output file paths differ: " + string.Join(",", actualFiles));
    Assert(actualDirs.SequenceEqual(directories.Order(StringComparer.Ordinal)), "Output directory paths differ: " + string.Join(",", actualDirs));
    foreach (var item in files) Assert(File.ReadAllBytes(Path.Combine(destination, item.Key)).SequenceEqual(item.Value), "Output content differs: " + item.Key);
}
void Roundtrip(string archive, IReadOnlyDictionary<string, byte[]> files, IEnumerable<string> directories, int? codePage = null)
{
    string before = FileHash(archive), destination = Fresh("extract");
    var request = new ArchiveRequest { Archive = archive, MaxBytes = 32 * 1024 * 1024, CodePage = codePage };
    var listed = engine.Execute(request, _ => { }, default); Good(listed);
    Assert(listed.Items != null, "Listing omitted entries.");
    string[] fileNames = listed.Items!.Where(e => !e.Directory).Select(e => e.Key.Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();
    Assert(fileNames.SequenceEqual(files.Keys.Order(StringComparer.Ordinal)), "Listed file names differ: " + string.Join(",", fileNames));
    Good(engine.Execute(request with { Operation = "test" }, _ => { }, default));
    Good(engine.Execute(request with { Operation = "extract", Destination = destination }, _ => { }, default));
    VerifyTree(destination, files, directories);
    Assert(FileHash(archive) == before, "Source archive changed."); AssertNoTemporaryFiles();
}
void Reject(string archive, long? limit = null, bool checkList = true)
{
    string before = FileHash(archive), destination = Fresh("rejected"); Directory.CreateDirectory(destination);
    byte[] keep = Encoding.UTF8.GetBytes("pre-existing output is preserved"); File.WriteAllBytes(Path.Combine(destination, "keep.txt"), keep);
    foreach (string operation in checkList ? new[] { "list", "test", "extract" } : new[] { "test", "extract" })
    {
        var result = engine.Execute(new() { Archive = archive, Operation = operation, Destination = destination, MaxBytes = limit ?? 32 * 1024 * 1024 }, _ => { }, default);
        Assert(!result.Success, "Invalid/unsupported input incorrectly succeeded: " + operation);
        if (limit != null) Assert(result.Code == "limit", "Expected limit result, received " + result.Code);
        VerifyTree(destination, new Dictionary<string, byte[]> { ["keep.txt"] = keep }, []);
        AssertNoTemporaryFiles();
    }
    Assert(FileHash(archive) == before, "Rejected source changed.");
}

try
{
    Assert(File.Exists(enginePath), "Fixed 7za executable is missing.");
    byte[] tar = MakeTar(expectedFiles, expectedDirectories);
    var packed = new Dictionary<string, byte[]> { ["gz"] = Compress("gz", tar), ["bz2"] = Compress("bz2", tar), ["xz"] = Compress("xz", tar), ["zst"] = Compress("zst", tar) };
    foreach (var item in packed)
    {
        string kind = item.Key; byte[] bytes = item.Value;
        string archive = Fixture("normal.tar." + kind, bytes);
        Check("Independent 7za decoding matches complete PAX fixture: " + kind, () => Assert(Run7za("x", "-so", "-bd", "-bsp0", "--", archive).SequenceEqual(tar), "Independent decoded bytes differ."));
        Check("List/test/extract complete compressed TAR: " + kind, () => Roundtrip(archive, expectedFiles, expectedDirectories));
    }
    foreach (var alias in new[] { ("gz", ".tgz"), ("bz2", ".tbz"), ("bz2", ".tbz2"), ("xz", ".txz"), ("zst", ".tzst"), ("zst", ".tar.zstd"), ("zst", ".zstd"), ("xz", ".TAR.XZ") })
        Check("Real compressed TAR alias: " + alias.Item2, () => Roundtrip(Fixture("alias" + alias.Item2, packed[alias.Item1]), expectedFiles, expectedDirectories));
    foreach (string kind in new[] { "bz2", "xz", "zst" })
    {
        Check("Magic detects renamed TAR container: " + kind, () => Roundtrip(Fixture("renamed.bin", packed[kind]), expectedFiles, expectedDirectories));
        Check("Raw non-TAR compressed stream is rejected: " + kind, () => Reject(Fixture("plain." + kind, Compress(kind, plain))));
    }
    Check("Magic wins over misleading compressed TAR suffix", () => Roundtrip(Fixture("actual-zstd.tar.bz2", packed["zst"]), expectedFiles, expectedDirectories));
    Check("Single GZip uses external filename, ignoring traversal FNAME", () =>
    {
        string path = Fixture("外部文件.txt.gz", NamedGzip(Compress("gz", plain), "../../ignored.txt"));
        Roundtrip(path, new Dictionary<string, byte[]> { [Path.GetFileNameWithoutExtension(path)] = plain }, []);
    });
    Check("Single empty GZip has one empty output file", () =>
    {
        string path = Fixture("empty.txt.gz", Compress("gz", []));
        Roundtrip(path, new Dictionary<string, byte[]> { [Path.GetFileNameWithoutExtension(path)] = [] }, []);
    });
    Check("Single GZip containing TAR is not recursively extracted", () =>
    {
        string path = Fixture("opaque.gz", packed["gz"]);
        Roundtrip(path, new Dictionary<string, byte[]> { [Path.GetFileNameWithoutExtension(path)] = tar }, []);
    });
    Check("Explicit TAR.GZ rejects non-TAR text", () => Reject(Fixture("misleading.tar.gz", Compress("gz", plain))));
    Check("Explicit TAR.GZ rejects an inner ZIP", () =>
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, true)) { using var output = zip.CreateEntry("text.txt").Open(); output.Write(plain); }
        Reject(Fixture("zip-hidden.tar.gz", Compress("gz", memory.ToArray())));
    });
    foreach (var item in packed)
    {
        string kind = item.Key; byte[] bytes = item.Value;
        Check("Outer truncated footer is rejected: " + kind, () => Reject(Fixture("truncated.tar." + kind, bytes[..^3])));
        Check("Outer checksum/footer corruption is rejected: " + kind, () =>
        {
            byte[] bad = (byte[])bytes.Clone(); int offset = kind switch { "gz" => 8, "bz2" => 5, "xz" => 12, _ => 1 }; bad[^offset] ^= 0x40;
            Reject(Fixture("bad-check.tar." + kind, bad));
        });
        Check("Nonzero outer trailing data is rejected: " + kind, () => Reject(Fixture("trailing.tar." + kind, bytes.Concat(new byte[] { 0x13, 0x37, 0x42 }).ToArray())));
        Check("Concatenated members cannot silently discard second TAR: " + kind, () => Reject(Fixture("concatenated.tar." + kind, bytes.Concat(bytes).ToArray())));
        Check("Actual outer byte budget is enforced: " + kind, () => Reject(Fixture("limited.tar." + kind, bytes), 64));
    }
    Check("Legal XZ stream padding is accepted", () => Roundtrip(Fixture("padded.tar.xz", packed["xz"].Concat(new byte[4]).ToArray()), expectedFiles, expectedDirectories));
    int terminator = TarTerminator(tar);
    Check("One TAR terminator block is insufficient", () => Reject(Fixture("one-zero.tar.xz", Compress("xz", tar[..(terminator + 512)]))));
    Check("Truncated TAR member data is rejected before output", () => Reject(Fixture("inner-short.tar.bz2", Compress("bz2", tar[..(terminator - 1)]))));
    Check("Nonzero garbage after complete TAR is rejected", () => Reject(Fixture("inner-garbage.tar.zst", Compress("zst", tar.Concat(new byte[] { 0x7f }).ToArray()))));
    Check("Two TAR archives inside one frame are rejected", () => Reject(Fixture("two-tars.tar.xz", Compress("xz", tar.Concat(tar).ToArray()))));
    Check("Global PAX path cannot turn terminal zero blocks into phantom entries", () =>
    {
        using var memory = new MemoryStream();
        using (var writer = new TarWriter(memory, TarEntryFormat.Pax, true))
        {
            writer.WriteEntry(new PaxGlobalExtendedAttributesTarEntry(new Dictionary<string, string> { ["path"] = "global-name.txt" }));
            using var input = new MemoryStream(plain, false);
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "real.txt") { DataStream = input });
        }
        string archive = Fixture("global-path.tar.zst", Compress("zst", memory.ToArray()));
        string before = FileHash(archive);
        var listed = engine.Execute(new() { Archive = archive }, _ => { }, default);
        if (!listed.Success) { Reject(archive); return; }
        Assert(listed.Items is { Length: 1 } && !listed.Items[0].Directory, "A terminal zero header became a phantom entry.");
        string destination = Fresh("global-path-out");
        Good(engine.Execute(new() { Operation = "extract", Archive = archive, Destination = destination }, _ => { }, default));
        string[] output = Directory.GetFiles(destination, "*", SearchOption.AllDirectories);
        Assert(output.Length == 1 && File.ReadAllBytes(output[0]).SequenceEqual(plain), "Global PAX emitted extra or incorrect output.");
        Assert(FileHash(archive) == before, "Global PAX source changed."); AssertNoTemporaryFiles();
    });
    foreach (var policy in Enum.GetValues<ConflictPolicy>()) Check("Single GZip conflict policy: " + policy, () =>
    {
        string archive = Fixture("conflict.txt.gz", Compress("gz", plain)); string before = FileHash(archive);
        string destination = Fresh("conflict"); Directory.CreateDirectory(destination);
        string target = Path.Combine(destination, Path.GetFileNameWithoutExtension(archive)); byte[] original = Encoding.UTF8.GetBytes("user original"); File.WriteAllBytes(target, original);
        var result = engine.Execute(new() { Operation = "extract", Archive = archive, Destination = destination, Conflict = policy }, _ => { }, default); Good(result);
        string[] files = Directory.GetFiles(destination, "*", SearchOption.AllDirectories);
        if (policy == ConflictPolicy.Skip) { Assert(files.Length == 1 && File.ReadAllBytes(target).SequenceEqual(original) && result.Skipped == 1, "Skip did not preserve original."); }
        else if (policy == ConflictPolicy.Overwrite) { Assert(files.Length == 1 && File.ReadAllBytes(target).SequenceEqual(plain), "Overwrite result differs."); }
        else { Assert(files.Length == 2 && File.ReadAllBytes(target).SequenceEqual(original) && files.Count(p => File.ReadAllBytes(p).SequenceEqual(plain)) == 1, "Rename changed original or omitted new data."); }
        Assert(FileHash(archive) == before, "Conflict operation changed source."); AssertNoTemporaryFiles();
    });
    Check("Compressed TAR selected extraction keeps only selected file", () =>
    {
        string archive = Fixture("selected.tar.zst", packed["zst"]), destination = Fresh("selected"); string before = FileHash(archive);
        var list = engine.Execute(new() { Archive = archive }, _ => { }, default); Good(list);
        int id = list.Items!.Single(x => x.Key == "中文/说明.txt").Id;
        Good(engine.Execute(new() { Operation = "extract", Archive = archive, Destination = destination, Selected = [id] }, _ => { }, default));
        VerifyTree(destination, new Dictionary<string, byte[]> { ["中文/说明.txt"] = plain }, ["中文"]);
        Assert(FileHash(archive) == before, "Selected extraction changed source."); AssertNoTemporaryFiles();
    });
    foreach (string badName in new[] { "../outside.txt", "bad:stream", "CON.txt" }) Check("Compressed TAR path safety: " + badName, () =>
    {
        byte[] unsafeTar = MakeTar(new Dictionary<string, byte[]> { [badName] = plain });
        Reject(Fixture("unsafe.tar.bz2", Compress("bz2", unsafeTar)), checkList: false);
        Assert(!File.Exists(Path.Combine(runRoot, "outside.txt")), "Path traversal escaped output.");
    });
    Check("Compressed TAR symbolic link is never created", () => Reject(Fixture("link.tar.xz", Compress("xz", MakeTar(new(), link: "../outside.txt"))), checkList: false));
    byte[] large = new byte[2 * 1024 * 1024]; new Random(2601).NextBytes(large);
    byte[] largeTar = MakeTar(new Dictionary<string, byte[]> { ["large.bin"] = large });
    foreach (string kind in new[] { "gz", "bz2", "xz", "zst" }) Check("Cancellation during outer decoding leaves no output: " + kind, () =>
    {
        string archive = Fixture("cancel.tar." + kind, Compress(kind, largeTar)); string before = FileHash(archive);
        string destination = Fresh("cancelled"); Directory.CreateDirectory(destination);
        byte[] original = Encoding.UTF8.GetBytes("keep"); File.WriteAllBytes(Path.Combine(destination, "keep.txt"), original);
        using var cancellation = new CancellationTokenSource(); bool cancelledDuringProgress = false;
        var result = engine.Execute(new() { Operation = "extract", Archive = archive, Destination = destination }, e =>
        {
            if (e.Bytes > 0 && !cancellation.IsCancellationRequested) { cancelledDuringProgress = true; cancellation.Cancel(); }
        }, cancellation.Token);
        Assert(cancelledDuringProgress, "No mid-decode progress was observed; cancellation was not tested.");
        Assert(!result.Success && result.Code == "cancelled", "Cancellation did not return the cancelled terminal result: " + result.Code);
        VerifyTree(destination, new Dictionary<string, byte[]> { ["keep.txt"] = original }, []);
        Assert(FileHash(archive) == before, "Cancelled operation changed source."); AssertNoTemporaryFiles();
    });
    Check("Already-cancelled request does not create output", () =>
    {
        string archive = Fixture("pre-cancelled.tar.zst", packed["zst"]), destination = Fresh("never-created");
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        var result = engine.Execute(new() { Operation = "extract", Archive = archive, Destination = destination }, _ => { }, cancellation.Token);
        Assert(!result.Success && result.Code == "cancelled" && !Directory.Exists(destination), "Pre-cancelled request altered output."); AssertNoTemporaryFiles();
    });
    Check("Compound/alias extraction destination stems are complete", () =>
    {
        foreach (string suffix in new[] { ".tar.gz", ".tgz", ".tar.bz2", ".tbz", ".tbz2", ".tar.xz", ".txz", ".tar.zst", ".tar.zstd", ".tzst", ".TAR.XZ" })
            Assert(VolumeSet.OutputName("archive" + suffix) == "archive", "Wrong output stem: " + suffix);
        Assert(VolumeSet.OutputName("report.txt.gz") == "report.txt", "Single-file GZip lost its original extension.");
    });
    if (upstream != null) foreach (string kind in new[] { "bz2", "xz", "zst" }) Check("Fixed upstream compressed TAR and independent decoding: " + kind, () =>
    {
        string original = Path.Combine(upstream, "Archives", "Tar.tar." + kind); byte[] originalBytes = File.ReadAllBytes(original);
        string archive = Fixture("upstream.tar." + kind, originalBytes);
        byte[] reference = Run7za("x", "-so", "-bd", "-bsp0", "--", archive);
        Assert(reference.Length >= 1024, "Independent upstream decoded TAR is empty.");
        string destination = Fresh("upstream-out");
        var request = new ArchiveRequest { Archive = archive, CodePage = 866 };
        Good(engine.Execute(request, _ => { }, default)); Good(engine.Execute(request with { Operation = "test" }, _ => { }, default));
        Good(engine.Execute(request with { Operation = "extract", Destination = destination }, _ => { }, default));
        int count = 0;
        foreach (string output in Directory.GetFiles(destination, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(destination, output), expected = Path.Combine(upstream, "Original", relative);
            Assert(File.Exists(expected) && FileHash(output) == FileHash(expected), "Upstream path/content differs: " + relative); count++;
        }
        Assert(count == 3, "Expected three fixed upstream files.");
        Assert(FileHash(original) == Hash(originalBytes) && FileHash(archive) == Hash(originalBytes), "Upstream source changed."); AssertNoTemporaryFiles();
    });
}
catch (Exception fatal) { failures++; rows.Add(new { name = "Fixture setup or test orchestration", passed = false, error = fatal.ToString() }); Console.WriteLine(fatal); }
finally
{
    string core = typeof(ArchiveEngine).Assembly.Location, library = typeof(Compressor).Assembly.Location;
    string runner = System.Reflection.Assembly.GetExecutingAssembly().Location;
    var report = new
    {
        recordedAt = DateTimeOffset.Now, runRoot, failures, count = rows.Count, passed = failures == 0,
        elapsedMilliseconds = clock.ElapsedMilliseconds, corePath = core, coreSha256 = FileHash(core),
        libraryPath = library, librarySha256 = FileHash(library), enginePath, engineSha256 = File.Exists(enginePath) ? FileHash(enginePath) : null,
        runnerPath = runner, runnerSha256 = FileHash(runner),
        results = rows, externalRuns, fixtures,
        scope = "Candidate format expansion only; original ArchiveEngine public API; external 7za fixture/oracle with pinned hashes; no GUI, installer, registry or installed-program mutation.",
        optionalUpstreamFixturesRequested = upstream != null, upstreamFixtureRoot = upstream,
        gzipHeaderPolicy = "Single GZip member; ignore FNAME for output path; explicit TAR.GZ/TGZ is a complete TAR; ordinary .gz is one file and never recursively expanded.",
        compressedTarPolicy = "BZip2/XZ/Zstd by content magic; raw non-TAR streams rejected; full TAR termination and zero-only padding; no silently ignored second TAR."
    };
    File.WriteAllText(reportFile, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"{rows.Count - failures}/{rows.Count} passed; report={reportFile}");
}
return failures == 0 ? 0 : 1;
