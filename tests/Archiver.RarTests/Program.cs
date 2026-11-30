using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;
using Ideorin.Archiver.Core;

Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
string project = Path.GetFullPath(args.Length > 0 ? args[0] : Environment.CurrentDirectory);
string fixtures = args.Length > 1 ? args[1] : @"E:\Codex\Temp\Archiver\sharpcompress-0.50.7\tests\TestArchives";
var results = new List<object>();
int failures = 0;
var names = new[] { "Rar.rar", "Rar.solid.rar", "Rar.encrypted_filesAndHeader.rar", "Rar.encrypted_filesOnly.rar", "Rar.EncryptedParts.part01.rar", "Rar.multi.solid.part01.rar", "Rar4.multi.part01.rar", "Rar5.rar", "Rar5.solid.rar", "Rar5.encrypted_filesAndHeader.rar", "Rar5.encrypted_filesOnly.rar", "Rar5.multi.part01.rar", "Rar5.crc_blake2.rar", "Rar5.solid.encrypted_headers.rar" };
foreach (var name in names)
{
    var timer = Stopwatch.StartNew();
    try
    {
        using var archive = ArchiveFactory.OpenArchive(Path.Combine(fixtures, "Archives", name), new ReaderOptions { Password = "test" });
        var entries = new List<object>();
        foreach (var entry in archive.Entries.Where(e => !e.IsDirectory))
        {
            using var data = new MemoryStream();
            entry.WriteTo(data, new ExtractionOptions { CheckCrc = true });
            string hash = Convert.ToHexString(SHA256.HashData(data.ToArray()));
            if (name == "Rar5.solid.encrypted_headers.rar")
            {
                if (Encoding.UTF8.GetString(data.ToArray()) != "Solid encrypted header regression test.\n") throw new Exception("Solid fixture content mismatch");
                entries.Add(new { name = entry.Key, hash, size = data.Length });
                continue;
            }
            string expected = Path.Combine(fixtures, "Original", entry.Key!);
            if (!File.Exists(expected))
            {
                var candidates = Directory.EnumerateFiles(Path.Combine(fixtures, "Original"), "*", SearchOption.AllDirectories).Where(p => Path.GetFileName(p) == Path.GetFileName(entry.Key)).ToArray();
                if (candidates.Length != 1) throw new Exception("No unique original: " + entry.Key);
                expected = candidates[0];
            }
            if (hash != Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(expected)))) throw new Exception("SHA256 mismatch: " + entry.Key);
            entries.Add(new { name = entry.Key, hash, size = data.Length });
        }
        if (entries.Count == 0) throw new Exception("No files");
        results.Add(new { name, passed = true, milliseconds = timer.ElapsedMilliseconds, entries });
        Console.WriteLine("PASS " + name);
    }
    catch (Exception ex)
    {
        failures++;
        results.Add(new { name, passed = false, milliseconds = timer.ElapsedMilliseconds, error = ex.ToString() });
        Console.WriteLine("FAIL " + name + " " + ex.Message);
    }
}
string scratch = Path.Combine(@"E:\Codex\Temp\Archiver", "rar-patch-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(scratch);
var engine = new ArchiveEngine(Path.Combine(project, "third_party", "engine", "7za.exe"));
void Case(string name, Action test)
{
    var timer = Stopwatch.StartNew();
    try { test(); results.Add(new { name, passed = true, milliseconds = timer.ElapsedMilliseconds }); Console.WriteLine("PASS " + name); }
    catch (Exception ex) { failures++; results.Add(new { name, passed = false, error = ex.ToString() }); Console.WriteLine("FAIL " + name + " " + ex.Message); }
}
void Good(WorkerEvent result) { if (!result.Success) throw new Exception(result.Code + ": " + result.Message); }
string Fixture(string name) => Path.Combine(fixtures, "Archives", name);
string Hash(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
Case("Reader cancellation interrupts synchronous SkipEntry after current read", () =>
{
    using var archive = ArchiveFactory.OpenArchive(Fixture("Rar.solid.rar"));
    using var reader = archive.ExtractAllEntries();
    using var source = new CancelDuringReadStream(reader);
    using var entry = (EntryStream)Activator.CreateInstance(typeof(EntryStream), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance, null, [reader, source, true], null)!;
    bool rejected = false;
    try { entry.SkipEntry(); }
    catch (ReaderCancelledException) { rejected = true; }
    if (!rejected || source.Reads != 1) throw new Exception("Skip continued after cancellation");
});
Case("Reader output failure cancels before entry disposal", () =>
{
    using var archive = ArchiveFactory.OpenArchive(Fixture("Rar.solid.rar"));
    using var reader = archive.ExtractAllEntries();
    while (reader.MoveToNextEntry() && reader.Entry.IsDirectory) { }
    using var output = new RejectingWriteStream();
    bool rejected = false;
    try { reader.WriteEntryTo(output, new ExtractionOptions { CheckCrc = true, BufferSize = 16 }); }
    catch (IOException) { rejected = true; }
    if (!rejected || !reader.Cancelled) throw new Exception("Output failure did not cancel reader");
});
Case("RAR5 encrypted CBC crosses unaligned volume boundary", () =>
{
    string split = Rar5VolumeFixture.Build(Fixture("Rar5.encrypted_filesOnly.rar"), Path.Combine(scratch, "rar5-split"), "test");
    using var archive = ArchiveFactory.OpenArchive(split, new ReaderOptions { Password = "test" });
    var entry = archive.Entries.Single(e => !e.IsDirectory);
    using var output = new MemoryStream(); entry.WriteTo(output, new ExtractionOptions { CheckCrc = true });
    string expected = Path.Combine(fixtures, "Original", entry.Key!);
    if (Convert.ToHexString(SHA256.HashData(output.ToArray())) != Hash(expected)) throw new Exception("Ciphertext concatenation content mismatch");
});
Case("RAR5 valid ciphertext with altered keyed final checksum is rejected", () =>
{
    string split = Rar5VolumeFixture.Build(Fixture("Rar5.encrypted_filesOnly.rar"), Path.Combine(scratch, "rar5-checksum-corrupt"), "test", tamperFinalChecksum: true);
    bool rejected = false;
    try
    {
        using var archive = ArchiveFactory.OpenArchive(split, new ReaderOptions { Password = "test" });
        foreach (var entry in archive.Entries.Where(e => !e.IsDirectory)) entry.WriteTo(Stream.Null, new ExtractionOptions { CheckCrc = true });
    }
    catch (InvalidFormatException ex) when (ex.Message.Contains("crc", StringComparison.OrdinalIgnoreCase)) { rejected = true; }
    if (!rejected) throw new Exception("Altered keyed checksum accepted");
});
Case("Product encrypted RAR4 multipart SHA256", () =>
{
    string destination = Path.Combine(scratch, "encrypted-parts");
    var result = engine.Execute(new() { Operation = "extract", Archive = Fixture("Rar.EncryptedParts.part01.rar"), Password = "test", Destination = destination }, _ => { }, default);
    Good(result);
    foreach (var path in Directory.EnumerateFiles(destination, "*", SearchOption.AllDirectories))
    {
        string expected = Path.Combine(fixtures, "Original", Path.GetRelativePath(destination, path));
        if (Hash(path) != Hash(expected)) throw new Exception("Original mismatch");
    }
});
foreach (var name in new[] { "Rar.multi.solid.part01.rar", "Rar5.solid.rar", "Rar5.solid.encrypted_headers.rar" })
{
    Case("Product solid selected middle " + name, () =>
    {
        var listing = engine.Execute(new() { Archive = Fixture(name), Password = "test" }, _ => { }, default); Good(listing);
        var files = listing.Items!.Where(e => !e.Directory).ToArray(); var item = files[1];
        string destination = Path.Combine(scratch, "selected-" + name);
        Good(engine.Execute(new() { Operation = "extract", Archive = Fixture(name), Password = "test", Destination = destination, Selected = [item.Id] }, _ => { }, default));
        if (Directory.EnumerateFiles(destination, "*", SearchOption.AllDirectories).Count() != 1) throw new Exception("Selection wrote extra files");
        string output = Path.Combine(destination, item.Key);
        if (name.Contains("encrypted_headers"))
        {
            if (File.ReadAllText(output) != "Solid encrypted header regression test.\n") throw new Exception("Content mismatch");
        }
        else
        {
            var expected = Directory.EnumerateFiles(Path.Combine(fixtures, "Original"), "*", SearchOption.AllDirectories).Single(p => Path.GetFileName(p) == Path.GetFileName(item.Key));
            if (Hash(output) != Hash(expected)) throw new Exception("Content mismatch");
        }
    });
}
Case("Product solid conflict skip preserves dictionary", () =>
{
    string name = "Rar5.solid.encrypted_headers.rar", destination = Path.Combine(scratch, "solid-skip");
    Directory.CreateDirectory(destination); File.WriteAllText(Path.Combine(destination, "f000.txt"), "original");
    var r = engine.Execute(new() { Operation = "extract", Archive = Fixture(name), Password = "test", Destination = destination, Conflict = ConflictPolicy.Skip }, _ => { }, default);
    Good(r);
    if (r.Skipped != 1 || File.ReadAllText(Path.Combine(destination, "f000.txt")) != "original" || File.ReadAllText(Path.Combine(destination, "f002.txt")) != "Solid encrypted header regression test.\n") throw new Exception("Skip regression");
});
foreach (var name in new[] { "Rar.encrypted_filesOnly.rar", "Rar5.encrypted_filesOnly.rar", "Rar.EncryptedParts.part01.rar" })
{
    Case("Library rejects wrong password " + name, () =>
    {
        bool rejected = false;
        try
        {
            using var archive = ArchiveFactory.OpenArchive(Fixture(name), new ReaderOptions { Password = "incorrect" });
            foreach (var entry in archive.Entries.Where(e => !e.IsDirectory)) entry.WriteTo(Stream.Null, new ExtractionOptions { CheckCrc = true });
        }
        catch (Exception ex) when (ex is SharpCompress.Common.CryptographicException or InvalidFormatException or ArchiveOperationException) { rejected = true; }
        if (!rejected) throw new Exception("Wrong password succeeded");
    });
}
foreach (var name in new[] { "Rar.encrypted_filesOnly.rar", "Rar5.encrypted_filesOnly.rar" })
{
    Case("Library encrypted corruption rejected " + name, () =>
    {
        long payload;
        using (var archive = ArchiveFactory.OpenArchive(Fixture(name), new ReaderOptions { Password = "test" }))
        {
            var entry = archive.Entries.First(e => !e.IsDirectory && e.CompressedSize > 128);
            var property = entry.GetType().GetProperty("FileHeader", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var header = property.GetValue(entry)!;
            payload = (long)header.GetType().GetProperty("DataStartPosition", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(header)!;
        }
        byte[] data = File.ReadAllBytes(Fixture(name)); data[payload + 48] ^= 0x80;
        string bad = Path.Combine(scratch, name); File.WriteAllBytes(bad, data);
        bool rejected = false;
        try
        {
            using var archive = ArchiveFactory.OpenArchive(bad, new ReaderOptions { Password = "test" });
            foreach (var entry in archive.Entries.Where(e => !e.IsDirectory)) entry.WriteTo(Stream.Null, new ExtractionOptions { CheckCrc = true });
        }
        catch (Exception ex) when (ex is InvalidFormatException or ArchiveOperationException) { rejected = true; }
        if (!rejected) throw new Exception("Corrupt encrypted content succeeded");
    });
}
foreach (var name in new[] { "Rar.EncryptedParts.part01.rar", "Rar5.encrypted_filesOnly.rar", "Rar5.crc_blake2.rar" })
{
    Case("Async entry checksum and SHA256 " + name, () =>
    {
        using var archive = ArchiveFactory.OpenArchive(Fixture(name), new ReaderOptions { Password = "test" });
        foreach (var entry in archive.Entries.Where(e => !e.IsDirectory))
        {
            using var output = new MemoryStream();
            entry.WriteToAsync(output, new ExtractionOptions { CheckCrc = true }).AsTask().GetAwaiter().GetResult();
            if (Convert.ToHexString(SHA256.HashData(output.ToArray())) != Hash(Path.Combine(fixtures, "Original", entry.Key!))) throw new Exception("Async content mismatch");
        }
    });
}
Directory.CreateDirectory(Path.Combine(project, "docs", "test-results"));
File.WriteAllText(Path.Combine(project, "docs", "test-results", "rar-patched.json"), JsonSerializer.Serialize(new { runAt = DateTimeOffset.Now, environment = Environment.OSVersion.VersionString, engine = "SharpCompress 0.50.12-unfolva.1", librarySha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(SharpCompress.Archives.IArchive).Assembly.Location))), failures, results }, new JsonSerializerOptions { WriteIndented = true }));
return failures == 0 ? 0 : 1;
