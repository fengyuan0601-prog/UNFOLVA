using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ideorin.Archiver.Core;

if (args.Length == 2 && args[0] == "--recovery-only") return RecoveryChecks.Run(args[1]);
if (args.Length == 4 && args[0] == "--recovery-child") return RecoveryChecks.RunChild(args[1], args[2], args[3]);

string project = Path.GetFullPath(args.Length > 0 ? args[0] : Environment.CurrentDirectory);
string testRoot = Path.Combine(@"E:\Codex\Temp\Archiver", "tests-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
Directory.CreateDirectory(testRoot);
Environment.SetEnvironmentVariable("TEMP", testRoot);
Environment.SetEnvironmentVariable("TMP", testRoot);
string recoveryRoot = Path.Combine(testRoot, "Unfolva-Recovery");
var engine = new ArchiveEngine(Path.Combine(project, "third_party", "engine", "7za.exe"));
var results = new List<object>(); int failed = 0;
var metrics = new Dictionary<string, long>();
void Assert(bool value, string message) { if (!value) throw new Exception(message); }
WorkerEvent Run(ArchiveRequest r, Action<WorkerEvent>? progress = null, CancellationToken ct = default) => engine.Execute(r, progress ?? (_ => { }), ct);
void Good(WorkerEvent r) => Assert(r.Success, r.Code + ":" + r.Message);
void Case(string name, Action action)
{
    var clock = Stopwatch.StartNew();
    try { action(); results.Add(new { name, passed = true, milliseconds = clock.ElapsedMilliseconds }); Console.WriteLine("PASS " + name); }
    catch (Exception ex) { failed++; results.Add(new { name, passed = false, milliseconds = clock.ElapsedMilliseconds, error = ex.Message }); Console.WriteLine("FAIL " + name + " " + ex.Message); }
}
string Zip(string name, params (string Path, byte[] Content)[] items)
{
    string file = Path.Combine(testRoot, name + ".zip");
    using var z = ZipFile.Open(file, ZipArchiveMode.Create);
    foreach (var item in items) { var e = z.CreateEntry(item.Path, CompressionLevel.NoCompression); using var s = e.Open(); s.Write(item.Content); }
    return file;
}
WorkerEvent Bounded(ArchiveRequest request)
{
    var task = Task.Run(() => Run(request));
    Assert(task.Wait(TimeSpan.FromSeconds(5)), "Malformed archive did not terminate within five seconds.");
    return task.GetAwaiter().GetResult();
}
Case("ZIP64 negative compressed size is rejected without looping", () =>
{
    string path = Path.Combine(testRoot, "negative-zip64.zip");
    using (var writer = new BinaryWriter(File.Create(path)))
    {
        writer.Write(0x04034b50u);
        foreach (ushort field in new ushort[] { 20, 0, 0, 0, 0x21 }) writer.Write(field);
        writer.Write(0u); writer.Write(uint.MaxValue); writer.Write(0u);
        writer.Write((ushort)1); writer.Write((ushort)12); writer.Write((byte)'a');
        writer.Write((ushort)1); writer.Write((ushort)8); writer.Write(-43L);
        writer.Write(0x06054b50u);
        foreach (ushort field in new ushort[] { 0, 0, 1, 1 }) writer.Write(field);
        writer.Write(0u); writer.Write(0u); writer.Write((ushort)0);
    }
    Assert(!Bounded(new() { Archive = path, MaxEntries = 100 }).Success, "Negative ZIP64 size accepted.");
});
foreach (byte[] invalid in new byte[][] { [0x03, 0x02, 0x00], [0x73, 0x04, 0x62, 0x27, 0x00] })
Case("Deflate rejects a reference before available output history " + invalid.Length, () =>
{
    using var input = new MemoryStream(invalid);
    using var decoder = new SharpCompress.Compressors.Deflate.DeflateStream(input, SharpCompress.Compressors.CompressionMode.Decompress);
    using var output = new MemoryStream();
    bool rejected = false;
    try { decoder.CopyTo(output); }
    catch (SharpCompress.Compressors.Deflate.ZlibException) { rejected = true; }
    Assert(rejected && output.Length == 0, "Invalid history produced output.");
});
Case("RAR5 excessive dictionary is refused with a memory-limit result", () =>
{
    // Minimal bounded fixture shape from SharpCompress 0.50.12 RAR dictionary regressions (MIT).
    string path = Path.Combine(testRoot, "excessive-dictionary.rar");
    File.WriteAllBytes(path, Convert.FromHexString("526172211a070100b28180510c01050800070101c496868000c63c6d612a02030b8080000480e00220c809b1cf8059000c6578652f746573742e6578650a03020058a2ce32ffc101"));
    long before = GC.GetTotalAllocatedBytes(true);
    var result = Bounded(new() { Operation = "test", Archive = path, MaxBytes = 1_048_576 });
    Assert(!result.Success && result.Code == "memory-limit", "Dictionary limit was disguised as a password or archive failure.");
    Assert(GC.GetTotalAllocatedBytes(true) - before < 32L * 1024 * 1024, "Excessive dictionary allocated before rejection.");
});
Case("TAR negative base-256 size is refused before output", () =>
{
    byte[] header = new byte[512];
    header[0] = (byte)'x'; header[124] = 0x80; header[156] = (byte)'0';
    System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(header.AsSpan(128, 8), -512);
    Encoding.ASCII.GetBytes("ustar\0" + "00").CopyTo(header, 257);
    header.AsSpan(148, 8).Fill((byte)' ');
    long checksum = header.Sum(value => (long)value);
    Encoding.ASCII.GetBytes(Convert.ToString(checksum, 8).PadLeft(6, '0') + "\0 ").CopyTo(header, 148);
    string path = Path.Combine(testRoot, "negative-size.tar");
    using (var file = File.Create(path)) { file.Write(header); file.Write(new byte[1024]); }
    string output = Path.Combine(testRoot, "negative-tar-output");
    Assert(!Bounded(new() { Operation = "extract", Archive = path, Destination = output, MaxEntries = 100 }).Success, "Negative TAR size accepted.");
    Assert(!Directory.Exists(output), "Malformed TAR created an output directory.");
});
foreach ((int offset, byte expected, byte replacement) in new (int, byte, byte)[] { (240, 0x8d, 0x5a), (11318, 0x35, 0xa8), (41884, 0x12, 0x89) })
Case("Corrupted BZip2 ZIP terminates at offset " + offset, () =>
{
    string fixtures = Environment.GetEnvironmentVariable("UNFOLVA_TEST_FIXTURES") ?? @"E:\Codex\Temp\Archiver\sharpcompress-0.50.7\tests\TestArchives";
    byte[] contents = File.ReadAllBytes(Path.Combine(fixtures, "Archives", "Zip.bzip2.dd.zip"));
    Assert(contents[offset] == expected, "Pinned BZip2 fixture differs.");
    contents[offset] = replacement;
    string path = Path.Combine(testRoot, "corrupt-bzip-" + offset + ".zip");
    File.WriteAllBytes(path, contents);
    Assert(!Bounded(new() { Operation = "test", Archive = path }).Success, "Corrupted BZip2 data accepted.");
});
Case("7z high compression round-trips more than the default dictionary budget", () =>
{
    string input = Path.Combine(testRoot, "high-level-source.bin");
    using (var file = File.Create(input))
    {
        byte[] block = new byte[1_048_576];
        Random.Shared.NextBytes(block);
        for (int index = 0; index < 80; index++) file.Write(block);
    }
    string package = Path.Combine(testRoot, "high-level.7z"), output = Path.Combine(testRoot, "high-level-output");
    Good(Run(new() { Operation = "create", Sources = [input], Destination = package, Format = "7z", Level = 9 }));
    Good(Run(new() { Operation = "extract", Archive = package, Destination = output }));
    using var source = File.OpenRead(input);
    using var extracted = File.OpenRead(Path.Combine(output, Path.GetFileName(input)));
    Assert(SHA256.HashData(source).SequenceEqual(SHA256.HashData(extracted)), "High-level 7z content differs.");
});
byte[] data = Encoding.UTF8.GetBytes("中文路径校验 / Unicode 😀\n" + new string('A', 200_000));
string normal = Zip("基础-中文😀", ("资料/说明😀.txt", data), ("空文件.txt", []), ("空目录/", []));
Case("ZIP Unicode + empty file + empty directory roundtrip", () =>
{
    var listing = Run(new() { Archive = normal }); Good(listing); Assert(listing.Items!.Length == 3, "count");
    string dest = Path.Combine(testRoot, "基础输出"); Good(Run(new() { Operation = "extract", Archive = normal, Destination = dest }));
    Assert(File.ReadAllBytes(Path.Combine(dest, "资料/说明😀.txt")).SequenceEqual(data), "content");
    Assert(Directory.Exists(Path.Combine(dest, "空目录")), "empty directory"); Assert(File.Exists(normal), "source kept");
});
Case("Selected item preserves path", () =>
{
    var list = Run(new() { Archive = normal }); int id = list.Items!.Single(e => e.Key == "资料/说明😀.txt").Id;
    string dest = Path.Combine(testRoot, "selected"); Good(Run(new() { Operation = "extract", Archive = normal, Destination = dest, Selected = [id] }));
    Assert(File.Exists(Path.Combine(dest, "资料/说明😀.txt")) && !File.Exists(Path.Combine(dest, "空文件.txt")), "selection");
});
Case("Selected extraction rejects a replaced archive before writing", () =>
{
    string path = Zip("selection-source", ("wanted.txt", data), ("other.txt", []));
    var list = Run(new() { Archive = path }); Good(list);
    Assert(!string.IsNullOrEmpty(list.ArchiveStamp), "listing must return a source stamp");
    int id = list.Items!.Single(e => e.Key == "wanted.txt").Id;
    string unchanged = Path.Combine(testRoot, "selection-unchanged");
    Good(Run(new() { Operation = "extract", Archive = path, Destination = unchanged, Selected = [id], ExpectedArchiveStamp = list.ArchiveStamp }));
    string replacement = Zip("selection-replacement", ("other.txt", []), ("wanted.txt", data));
    File.SetLastWriteTimeUtc(replacement, File.GetLastWriteTimeUtc(path));
    File.Move(replacement, path, overwrite: true);
    string changed = Path.Combine(testRoot, "selection-changed");
    var result = Run(new() { Operation = "extract", Archive = path, Destination = changed, Selected = [id], ExpectedArchiveStamp = list.ArchiveStamp });
    Assert(!result.Success && result.Code == "archive-changed" && !Directory.Exists(changed), "changed archive extracted content");
});
Case("NTFS zone marker travels with extracted files and atomic overwrite", () =>
{
    string path = Zip("marked-source", ("report.txt", data), ("empty.txt", []));
    const string marker = "[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=https://example.invalid/marked.zip\r\n";
    File.WriteAllText(path + ":Zone.Identifier", marker);
    var list = Run(new() { Archive = path }); Good(list);
    string output = Path.Combine(testRoot, "marked-output");
    Directory.CreateDirectory(output);
    string target = Path.Combine(output, "report.txt");
    File.WriteAllText(target, "old data");
    Good(Run(new() { Operation = "extract", Archive = path, Destination = output,
        ExpectedArchiveStamp = list.ArchiveStamp, Conflict = ConflictPolicy.Overwrite }));
    Assert(File.ReadAllBytes(target).SequenceEqual(data), "overwritten content differs");
    Assert(File.ReadAllText(target + ":Zone.Identifier") == marker, "marked source lost its zone");
    Assert(File.ReadAllText(Path.Combine(output, "empty.txt:Zone.Identifier")) == marker, "empty output lost its zone");
});
Case("TAR dot-relative paths are listed and extracted without accepting traversal", () =>
{
    string path = Path.Combine(testRoot, "dot-paths.tar");
    using (var writer = new TarWriter(File.Create(path)))
    {
        writer.WriteEntry(new UstarTarEntry(TarEntryType.Directory, "./"));
        writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "./folder/content.txt") { DataStream = new MemoryStream(data) });
    }
    var list = Run(new() { Archive = path }); Good(list);
    var entry = list.Items!.Single();
    Assert(entry.Key == "folder/content.txt" && entry.Id == 1, "root or dot prefix shown to the user");
    string output = Path.Combine(testRoot, "dot-paths");
    Good(Run(new() { Operation = "extract", Archive = path, Destination = output, Selected = [entry.Id], ExpectedArchiveStamp = list.ArchiveStamp }));
    Assert(File.ReadAllBytes(Path.Combine(output, "folder", "content.txt")).SequenceEqual(data), "dot-relative content differs");

    string unsafePath = Path.Combine(testRoot, "dot-traversal.tar");
    using (var writer = new TarWriter(File.Create(unsafePath)))
        writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "./../outside.txt") { DataStream = new MemoryStream(data) });
    string rejected = Path.Combine(testRoot, "dot-traversal");
    var result = Run(new() { Operation = "extract", Archive = unsafePath, Destination = rejected });
    Assert(!result.Success && result.Code == "unsafe-path" && !Directory.Exists(rejected), "traversal escaped validation");
});
Case("Selected small ZIP entry is not blocked by unrelated large entry", () =>
{
    byte[] small = Encoding.UTF8.GetBytes("small");
    string path = Zip("selected-limit", ("small.txt", small), ("large.txt", new byte[128]));
    var listed = Run(new() { Archive = path }); Good(listed);
    int id = listed.Items!.Single(x => x.Key == "small.txt").Id;
    string dest = Path.Combine(testRoot, "selected-limit-output");
    var selected = Run(new() { Operation = "extract", Archive = path, Destination = dest, Selected = [id], MaxBytes = 16 });
    Good(selected); Assert(File.ReadAllBytes(Path.Combine(dest, "small.txt")).SequenceEqual(small), "selected content differs");
    Assert(!File.Exists(Path.Combine(dest, "large.txt")), "unselected file extracted");
    var all = Run(new() { Operation = "extract", Archive = path, Destination = Path.Combine(testRoot, "all-limit-output"), MaxBytes = 16 });
    Assert(!all.Success && all.Code == "limit", "full archive must still be limited");
});
Case("Selected small TAR entry is not blocked by unrelated large entry", () =>
{
    string path = Path.Combine(testRoot, "selected-limit.tar");
    using (var writer = new TarWriter(File.Create(path)))
    {
        writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "small.txt") { DataStream = new MemoryStream(Encoding.UTF8.GetBytes("small")) });
        writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "large.txt") { DataStream = new MemoryStream(new byte[128]) });
    }
    var listed = Run(new() { Archive = path }); Good(listed);
    int id = listed.Items!.Single(x => x.Key == "small.txt").Id;
    string dest = Path.Combine(testRoot, "selected-tar-limit-output");
    Good(Run(new() { Operation = "extract", Archive = path, Destination = dest, Selected = [id], MaxBytes = 16 }));
    Assert(File.ReadAllText(Path.Combine(dest, "small.txt")) == "small", "selected TAR content differs");
    Assert(!File.Exists(Path.Combine(dest, "large.txt")), "unselected TAR file extracted");
});
foreach (string scheme in new[] { "7z", "rar", "oldrar" }) Case("Batch isolates missing " + scheme + " volume set", () =>
{
    string missingFirst = Path.Combine(testRoot, "batch-" + scheme + (scheme == "7z" ? ".7z.001" : scheme == "rar" ? ".part01.rar" : ".rar"));
    string second = Path.Combine(testRoot, "batch-" + scheme + (scheme == "7z" ? ".7z.002" : scheme == "rar" ? ".part02.rar" : ".r00"));
    string third = Path.Combine(testRoot, "batch-" + scheme + (scheme == "7z" ? ".7z.003" : scheme == "rar" ? ".part03.rar" : ".r01"));
    File.WriteAllBytes(second, []); File.WriteAllBytes(third, []);
    var groups = VolumeSet.GroupForBatch([second, normal, third]);
    Assert(groups.Length == 2 && groups[0] == second && groups[1] == Path.GetFullPath(normal), "batch grouping did not preserve both tasks");
    var missing = Run(new() { Operation = "test", Archive = groups[0] });
    Assert(!missing.Success && missing.Code == "missing-volume", "missing first volume was not reported");
    Good(Run(new() { Operation = "test", Archive = groups[1] }));
    Assert(!File.Exists(missingFirst), "test unexpectedly created first volume");
});
foreach (var conflict in Enum.GetValues<ConflictPolicy>()) Case("Conflict " + conflict, () =>
{
    string dest = Path.Combine(testRoot, "conflict-" + conflict); Directory.CreateDirectory(dest); File.WriteAllText(Path.Combine(dest, "空文件.txt"), "original");
    Good(Run(new() { Operation = "extract", Archive = normal, Destination = dest, Conflict = conflict }));
    string original = File.ReadAllText(Path.Combine(dest, "空文件.txt")); Assert(conflict == ConflictPolicy.Overwrite ? original == "" : original == "original", "original protection");
    if (conflict == ConflictPolicy.Rename) Assert(File.Exists(Path.Combine(dest, "空文件 (2).txt")), "renamed");
});
foreach (string key in new[] { "../escaped.txt", "a/../../escaped.txt", "/absolute.txt", "C:/absolute.txt", "file:stream", "CON.txt", "dir./file", "COM¹.txt", "a//file" })
    Case("Reject path " + key, () => { string a = Zip("unsafe-" + Guid.NewGuid().ToString("N"), (key, data)); var r = Run(new() { Operation = "extract", Archive = a, Destination = Path.Combine(testRoot, "unsafe-output") }); Assert(!r.Success && r.Code == "unsafe-path", r.Message); Assert(!File.Exists(Path.Combine(testRoot, "escaped.txt")), "escaped"); });
Case("CRC error preserves existing output", () =>
{
    byte[] marker = Encoding.ASCII.GetBytes("CRC_PAYLOAD_" + new string('q', 1024)); string a = Zip("crc", ("keep.txt", marker));
    byte[] content = File.ReadAllBytes(a); int index = content.AsSpan().IndexOf(marker); Assert(index >= 0, "payload"); content[index] ^= 0x10; File.WriteAllBytes(a, content);
    string dest = Path.Combine(testRoot, "crc-output"); Directory.CreateDirectory(dest); File.WriteAllText(Path.Combine(dest, "keep.txt"), "original");
    var r = Run(new() { Operation = "extract", Archive = a, Destination = dest, Conflict = ConflictPolicy.Overwrite });
    Assert(!r.Success, "corruption reported success"); Assert(r.FailedEntry == "keep.txt", "failed entry not reported"); Assert(File.ReadAllText(Path.Combine(dest, "keep.txt")) == "original", "original changed"); Assert(!Directory.EnumerateFiles(dest, "*.partial").Any(), "partial remains");
});
Case("Cancellation cleans partial and protects original", () =>
{
    byte[] big = new byte[20 * 1024 * 1024]; RandomNumberGenerator.Fill(big); string a = Zip("cancel", ("keep.bin", big));
    string dest = Path.Combine(testRoot, "cancel-output"); Directory.CreateDirectory(dest); File.WriteAllText(Path.Combine(dest, "keep.bin"), "original");
    using var cancel = new CancellationTokenSource();
    var r = Run(new() { Operation = "extract", Archive = a, Destination = dest, Conflict = ConflictPolicy.Overwrite }, _ => cancel.Cancel(), cancel.Token);
    Assert(r.Code == "cancelled" && !r.Success, "cancel status"); Assert(File.ReadAllText(Path.Combine(dest, "keep.bin")) == "original", "original changed"); Assert(!Directory.EnumerateFiles(dest, "*.partial").Any(), "partial remains");
});
Case("Declared size safety limit", () => Assert(Run(new() { Operation = "extract", Archive = normal, Destination = Path.Combine(testRoot, "limit"), MaxBytes = 5 }).Code == "limit", "limit"));
Case("Junction output rejected", () =>
{
    string outside = Path.Combine(testRoot, "junction-outside"), dest = Path.Combine(testRoot, "junction-output"); Directory.CreateDirectory(outside); Directory.CreateDirectory(dest);
    var start = new ProcessStartInfo("cmd.exe") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, ArgumentList = { "/d", "/c", "mklink", "/J", Path.Combine(dest, "资料"), outside } };
    using var p = Process.Start(start)!; p.WaitForExit(); Assert(p.ExitCode == 0, "fixture creation failed");
    var r = Run(new() { Operation = "extract", Archive = normal, Destination = dest }); Assert(!r.Success && r.Code == "unsafe-link", r.Message);
    Assert(!Directory.EnumerateFiles(outside).Any(), "junction escaped");
});
Case("Case collision defaults to preserve both", () =>
{
    string a = Zip("case", ("A.txt", Encoding.UTF8.GetBytes("A")), ("a.txt", Encoding.UTF8.GetBytes("a")));
    string dest = Path.Combine(testRoot, "case-output"); Good(Run(new() { Operation = "extract", Archive = a, Destination = dest })); Assert(Directory.GetFiles(dest).Length == 2, "collision");
});
string source = Path.Combine(testRoot, "创建源"); Directory.CreateDirectory(source); File.WriteAllBytes(Path.Combine(source, "中文😀.txt"), data); Directory.CreateDirectory(Path.Combine(source, "空目录")); File.WriteAllBytes(Path.Combine(source, "empty.bin"), []);
foreach (string format in new[] { "zip", "7z" }) foreach (bool encrypted in new[] { false, true }) Case("Create " + format + " " + (encrypted ? "AES password" : "plain") + " independent read", () =>
{
    string file = Path.Combine(testRoot, "created-" + encrypted + "." + format); string? pwd = encrypted ? (format == "zip" ? "Test-Password-42" : "测试-Password-42😀") : null;
    Good(Run(new() { Operation = "create", Sources = [source], Destination = file, Format = format, Password = pwd }));
    var list = Run(new() { Archive = file, Password = pwd }); Good(list); Assert(list.Items!.Any(e => e.Key.Contains("中文😀")), "Unicode");
    string dest = Path.Combine(testRoot, "read-" + format + "-" + encrypted); Good(Run(new() { Operation = "extract", Archive = file, Password = pwd, Destination = dest }));
    Assert(File.ReadAllBytes(Path.Combine(dest, "创建源", "中文😀.txt")).SequenceEqual(data), "cross-engine content");
    Assert(Directory.Exists(Path.Combine(dest, "创建源", "空目录")), "empty dir");
    if (!encrypted && format == "zip") { using var independent = ZipFile.OpenRead(file); Assert(independent.Entries.Count >= 3, "dotnet ZIP read"); }
    if (encrypted) Assert(!Run(new() { Operation = "test", Archive = file, Password = "wrong" }).Success, "wrong password success");
});
foreach (bool encrypted in new[] { false, true }) Case("ZIP pure Chinese names UTF8 " + (encrypted ? "AES" : "plain"), () =>
{
    string input = Path.Combine(testRoot, "纯中文源"); Directory.CreateDirectory(input);
    File.WriteAllBytes(Path.Combine(input, "开发任务书.txt"), data);
    Directory.CreateDirectory(Path.Combine(input, "空文件夹"));
    string file = Path.Combine(testRoot, "pure-chinese-" + encrypted + ".zip");
    string? password = encrypted ? "Chinese-ZIP-42" : null;
    Good(Run(new() { Operation = "create", Sources = [input], Destination = file, Format = "zip", Password = password }));
    using (var independent = ZipFile.OpenRead(file))
    {
        var entry = independent.GetEntry("纯中文源/开发任务书.txt");
        Assert(entry != null, "dotnet ZIP decoded Chinese file name incorrectly");
        Assert(independent.GetEntry("纯中文源/空文件夹/") != null, "dotnet ZIP decoded Chinese directory name incorrectly");
        if (!encrypted) { using var s = entry!.Open(); using var m = new MemoryStream(); s.CopyTo(m); Assert(m.ToArray().SequenceEqual(data), "independent content"); }
    }
    string dest = Path.Combine(testRoot, "pure-chinese-read-" + encrypted);
    Good(Run(new() { Operation = "extract", Archive = file, Destination = dest, Password = password }));
    Assert(File.ReadAllBytes(Path.Combine(dest, "纯中文源", "开发任务书.txt")).SequenceEqual(data), "Chinese roundtrip content");
});
Case("7z volumes + deduplicate + missing middle", () =>
{
    string original = Path.Combine(testRoot, "created-True.7z"); byte[] all = File.ReadAllBytes(original); int chunk = (all.Length + 2) / 3;
    var volumes = new List<string>();
    for (int i = 0; i * chunk < all.Length; i++) { string p = Path.Combine(testRoot, "分卷.7z." + (i + 1).ToString("000")); File.WriteAllBytes(p, all.Skip(i * chunk).Take(chunk).ToArray()); volumes.Add(p); }
    Assert(VolumeSet.Distinct(volumes).Length == 1, "dedup");
    const string marker = "[ZoneTransfer]\r\nZoneId=4\r\n";
    File.WriteAllText(volumes[1] + ":Zone.Identifier", marker);
    var list = Run(new() { Archive = volumes.Last(), Password = "测试-Password-42😀" }); Good(list);
    string output = Path.Combine(testRoot, "volume-output");
    Good(Run(new() { Operation = "extract", Archive = volumes.Last(), Password = "测试-Password-42😀",
        Destination = output, ExpectedArchiveStamp = list.ArchiveStamp }));
    Assert(Directory.GetFiles(output, "*", SearchOption.AllDirectories).All(file =>
        File.ReadAllText(file + ":Zone.Identifier") == marker), "mark on a later volume was not retained");

    string replacement = volumes[1] + ".replacement";
    File.Copy(volumes[1], replacement);
    File.SetLastWriteTimeUtc(replacement, File.GetLastWriteTimeUtc(volumes[1]));
    File.Move(replacement, volumes[1], overwrite: true);
    string rejected = Path.Combine(testRoot, "changed-volume-output");
    var changed = Run(new() { Operation = "extract", Archive = volumes[0], Password = "测试-Password-42😀", Destination = rejected,
        ExpectedArchiveStamp = list.ArchiveStamp });
    Assert(!changed.Success && changed.Code == "archive-changed" && !Directory.Exists(rejected), "changed later volume was accepted");
    File.Move(volumes[1], volumes[1] + ".bak"); Assert(Run(new() { Archive = volumes[0] }).Code == "missing-volume", "missing middle");
});
string upstream = Path.Combine(Environment.GetEnvironmentVariable("UNFOLVA_TEST_FIXTURES") ?? @"E:\Codex\Temp\Archiver\sharpcompress-0.50.7\tests\TestArchives", "Archives");
if (Directory.Exists(upstream))
{
    foreach (string sample in new[] { "Rar.rar", "Rar.solid.rar", "Rar.encrypted_filesAndHeader.rar", "Rar.EncryptedParts.part01.rar", "Rar.multi.solid.part01.rar", "Rar5.rar", "Rar5.solid.rar", "Rar5.encrypted_filesAndHeader.rar", "Rar5.encrypted_filesOnly.rar", "Rar5.multi.part01.rar" })
    {
        string path = Path.Combine(upstream, sample); if (!File.Exists(path)) continue;
        Case("Upstream fixture " + sample + " CRC + original SHA256", () =>
        {
            var r = Run(new() { Operation = "extract", Archive = path, Password = "test", Destination = Path.Combine(testRoot, "fixture-" + sample) });
            Good(r); Assert(r.Completed > 0, "no data");
            var manifest = Directory.EnumerateFiles(Path.Combine(testRoot, "fixture-" + sample), "*", SearchOption.AllDirectories).Select(p => new { path = Path.GetRelativePath(Path.Combine(testRoot, "fixture-" + sample), p), sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p))) }).ToArray();
            foreach (var item in manifest)
            {
                string expected = Path.Combine(Path.GetDirectoryName(upstream)!, "Original", item.path);
                if (!File.Exists(expected))
                {
                    var matches = Directory.EnumerateFiles(Path.Combine(Path.GetDirectoryName(upstream)!, "Original"), "*", SearchOption.AllDirectories).Where(p => Path.GetFileName(p) == Path.GetFileName(item.path)).ToArray();
                    if (matches.Length == 1) expected = matches[0];
                }
                Assert(File.Exists(expected), "no original for " + item.path);
                Assert(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(expected))) == item.sha256, "original hash mismatch " + item.path);
            }
            File.WriteAllText(Path.Combine(testRoot, sample + ".manifest.json"), JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
        });
    }
}
Case("Creation snapshot remains read-locked through engine completion", () =>
{
    string area = Path.Combine(testRoot, "snapshot-lock"); Directory.CreateDirectory(area);
    string source = Path.Combine(area, "selected.txt"), target = Path.Combine(area, "result.zip");
    File.WriteAllText(source, "selected original"); bool protectedSnapshot = false;
    Good(Run(new() { Operation = "create", Sources = [source], Destination = target }, update =>
    {
        if (!update.Message.StartsWith("正在压缩；")) return;
        string snapshot = Directory.GetFiles(recoveryRoot, "selected.txt", SearchOption.AllDirectories).Single();
        try { File.WriteAllText(snapshot, "unexpected replacement"); }
        catch (IOException) { protectedSnapshot = true; }
        catch (UnauthorizedAccessException) { protectedSnapshot = true; }
    }));
    Assert(protectedSnapshot, "snapshot was writable during compression");
    using var result = ZipFile.OpenRead(target); using var reader = new StreamReader(result.GetEntry("selected.txt")!.Open());
    Assert(reader.ReadToEnd() == "selected original" && File.ReadAllText(source) == "selected original", "content changed");
});
Case("Created archive must match source manifest before commit", () =>
{
    string area = Path.Combine(testRoot, "output-verify"); Directory.CreateDirectory(area);
    string source = Path.Combine(area, "selected.txt"), target = Path.Combine(area, "result.zip");
    File.WriteAllText(source, "selected original");
    var result = Run(new() { Operation = "create", Sources = [source], Destination = target }, update =>
    {
        if (update.Message != "正在校验生成的压缩包") return;
        string temporary = Directory.GetFiles(recoveryRoot, "encoded.zip", SearchOption.AllDirectories).Single();
        using var file = File.Create(temporary); using var zip = new ZipArchive(file, ZipArchiveMode.Create);
        using var writer = new StreamWriter(zip.CreateEntry("selected.txt").Open()); writer.Write("different payload");
    });
    Assert(!result.Success && result.Code == "integrity" && !File.Exists(target), "unverified output committed");
    Assert(File.ReadAllText(source) == "selected original", "source changed");
});
Case("Cancellation between entries does not label a completed entry as failed", () =>
{
    string path = Zip("between-entry-cancel", ("first.txt", data), ("second.txt", data));
    using var cancel = new CancellationTokenSource(); string target = Path.Combine(testRoot, "between-entry-cancel-output");
    var result = Run(new() { Operation = "extract", Archive = path, Destination = target }, update => { if (update.Completed == 1 && update.Path != null) cancel.Cancel(); }, cancel.Token);
    Assert(result.Code == "cancelled" && result.Completed == 1 && result.FailedEntry == null, "completed entry mislabeled");
    Assert(File.Exists(Path.Combine(target, "first.txt")) && !File.Exists(Path.Combine(target, "second.txt")), "unexpected commit after cancellation");
});
Case("Ten thousand held snapshot files use bounded shared buffering", () =>
{
    string area = Path.Combine(testRoot, "many-snapshots"), source = Path.Combine(area, "input"); Directory.CreateDirectory(source);
    for (int i = 0; i < 10000; i++) File.WriteAllBytes(Path.Combine(source, $"file-{i:D5}.txt"), [(byte)(i % 251)]);
    long baseline = GC.GetTotalMemory(true);
    long? retained = null;
    Good(Run(new() { Operation = "create", Sources = [source], Destination = Path.Combine(area, "many.zip") }, update =>
    {
        if (update.Message.StartsWith("正在压缩；")) retained = GC.GetTotalMemory(true) - baseline;
    }));
    long measured = retained ?? throw new InvalidOperationException("snapshot memory measurement was not reached");
    metrics["snapshot10000ManagedMemoryDelta"] = measured;
    metrics["snapshot10000RetainedManagedBytes"] = Math.Max(0, measured);
    // A previous decoder's pooled buffers can be released during this measurement.
    Assert(measured < 192L * 1024 * 1024, "snapshot buffers scale excessively: " + measured);
});
Case("Creation cleanup failure still releases snapshot directory handles", () =>
{
    string area = Path.Combine(testRoot, "cleanup-release"); Directory.CreateDirectory(area);
    string source = Path.Combine(area, "input.txt"); File.WriteAllText(source, "original"); FileStream? held = null;
    try
    {
        var result = Run(new() { Operation = "create", Sources = [source], Destination = Path.Combine(area, "result.zip") }, update =>
        {
            if (update.Message == "正在校验生成的压缩包") held = new FileStream(Directory.GetFiles(recoveryRoot, "encoded.zip", SearchOption.AllDirectories).Single(), FileMode.Open, FileAccess.Read, FileShare.Read);
        });
        Assert(!result.Success, "held temporary archive should prevent commit");
    }
    finally { held?.Dispose(); }
    Assert(TaskRecovery.RecoverPending(testRoot) == 0, "task was not recoverable after the held archive closed");
    Assert(!Directory.GetDirectories(recoveryRoot, "work-*", SearchOption.AllDirectories).Any(), "snapshot or guard handle leaked");
});
Case("No-RAR engine binary format inventory", () =>
{
    var start = new ProcessStartInfo(Path.Combine(project, "third_party", "engine", "7za.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, ArgumentList = { "i" } };
    using var p = Process.Start(start)!; string text = p.StandardOutput.ReadToEnd(); p.WaitForExit(); Assert(!text.Contains("Rar", StringComparison.OrdinalIgnoreCase), "RAR decoder included");
});
Directory.CreateDirectory(Path.Combine(project, "docs", "test-results"));
File.WriteAllText(Path.Combine(project, "docs", "test-results", "automated.json"), JsonSerializer.Serialize(new { runAt = DateTimeOffset.Now, os = Environment.OSVersion.VersionString, sdk = Environment.Version.ToString(), engine = "SharpCompress 0.50.12-unfolva.1 + 7-Zip Alone 26.06", testRoot, failed, metrics, results }, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"{results.Count - failed}/{results.Count} passed. Artifacts: {testRoot}");
return failed == 0 ? 0 : 1;
