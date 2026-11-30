using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using Ideorin.Archiver.Core;

// Regression for the audited in-place junction race. No hostile reparse point is
// created: obtaining the required writer handle must already fail while pinned.
string root = Path.Combine(@"E:\Codex\Temp", "UnfolvaSecurity-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var checks = new List<object>(); int failures = 0;
void Case(string name, Action test)
{
    try { test(); checks.Add(new { name, passed = true }); Console.WriteLine("PASS " + name); }
    catch (Exception ex) { failures++; checks.Add(new { name, passed = false, detail = ex.ToString() }); Console.WriteLine("FAIL " + name + ": " + ex); }
}
void Assert(bool value, string message) { if (!value) throw new Exception(message); }
Case("Pinned directory denies new write handle required by FSCTL_SET_REPARSE_POINT", () =>
{
    string path = Path.Combine(root, "new-writer");
    using var guard = new SafeOutput(path);
    using var attacker = Native.Open(path, 0x40000000);
    int error = Marshal.GetLastWin32Error();
    Assert(attacker.IsInvalid && error == 32, $"Writer accepted or unexpected result: invalid={attacker.IsInvalid}, error={error}");
});
Case("Pre-existing directory write handle prevents unsafe pin", () =>
{
    string path = Path.Combine(root, "existing-writer"); Directory.CreateDirectory(path);
    using var attacker = Native.Open(path, 0x40000000);
    Assert(!attacker.IsInvalid, "Cannot create synthetic writer fixture");
    bool rejected = false;
    try { using var guard = new SafeOutput(path); }
    catch (IOException) { rejected = true; }
    Assert(rejected, "Pin succeeded while an attacker retained a write handle");
});
Case("Pinned directory denies delete and rename handle", () =>
{
    string path = Path.Combine(root, "delete-writer");
    using var guard = new SafeOutput(path);
    using var attacker = Native.Open(path, 0x00010000);
    int error = Marshal.GetLastWin32Error();
    Assert(attacker.IsInvalid && error == 32, $"Delete handle accepted or unexpected error={error}");
});
Case("Pinned directories allow ordinary child file creation and atomic replacement", () =>
{
    string path = Path.Combine(root, "normal-writes");
    using var guard = new SafeOutput(path);
    string child = Path.Combine(path, "中文目录"); guard.PinDirectory(child);
    string temp = Path.Combine(child, "part.tmp"), target = Path.Combine(child, "item.txt");
    File.WriteAllText(target, "old"); File.WriteAllText(temp, "new");
    guard.CommitFile(temp, target, true, new DateTime(2020, 1, 2, 3, 4, 5));
    Assert(File.ReadAllText(target) == "new", "Child file commit failed");
    Assert(File.GetLastWriteTime(target).Year == 2020, "Safe timestamp assignment failed");
});
Case("All ancestor directory pins deny in-place mutation", () =>
{
    string path = Path.Combine(root, "ancestor", "nested", "leaf");
    using var guard = new SafeOutput(path);
    foreach (string dir in new[] { path, Path.GetDirectoryName(path)!, Path.GetDirectoryName(Path.GetDirectoryName(path)!)! })
    {
        using var attacker = Native.Open(dir, 0x40000000);
        Assert(attacker.IsInvalid && Marshal.GetLastWin32Error() == 32, "Ancestor remains writable: " + dir);
    }
});
Case("Metadata-only handles cannot reparse a guarded output directory", () =>
{
    string path = Path.Combine(root, "metadata-writer"), outside = Path.Combine(root, "outside"); Directory.CreateDirectory(outside);
    using var guard = new SafeOutput(path);
    using var attacker = Native.Open(path, 0x100);
    Assert(!attacker.IsInvalid, "Metadata-only fixture handle unavailable");
    bool changed = Native.SetJunction(attacker, outside);
    int error = Marshal.GetLastWin32Error();
    Assert(!changed && error == 145, $"Reparse was not refused as nonempty: changed={changed}, error={error}");
    File.WriteAllText(guard.Resolve("inside.txt"), "inside");
    Assert(!File.Exists(Path.Combine(outside, "inside.txt")), "Write escaped output");
});
Case("Commit without replacement preserves original content", () =>
{
    using var guard = new SafeOutput(Path.Combine(root, "no-overwrite"));
    string source = guard.Resolve("source.tmp"), target = guard.Resolve("target.txt");
    File.WriteAllText(source, "new"); File.WriteAllText(target, "old");
    bool rejected = false;
    try { guard.CommitFile(source, target, false); } catch (IOException) { rejected = true; }
    Assert(rejected && File.ReadAllText(target) == "old" && File.ReadAllText(source) == "new", "Original content changed");
});
Case("Read-only source pin does not introduce marker files", () =>
{
    string source = Path.Combine(root, "source-directory"); Directory.CreateDirectory(source);
    using var guard = new SafeOutput(Path.Combine(root, "output-for-source"));
    guard.PinDirectory(source, protectContents: false);
    Assert(!Directory.EnumerateFileSystemEntries(source).Any(), "Source was modified");
});
Case("Guard files disappear when a task closes normally", () =>
{
    string path = Path.Combine(root, "guard-cleanup");
    using (var guard = new SafeOutput(path)) { Assert(Directory.EnumerateFiles(path, ".unfolva-guard-*.tmp").Any(), "Guard missing"); }
    Assert(!Directory.EnumerateFileSystemEntries(path).Any(), "Guard survived disposal");
});
Case("Existing junction is rejected and constructor failure releases ancestor locks", () =>
{
    string path = Path.Combine(root, "existing-junction"), outside = Path.Combine(root, "junction-outside");
    Directory.CreateDirectory(path); Directory.CreateDirectory(outside);
    using (var fixture = Native.Open(path, 0x100)) Assert(Native.SetJunction(fixture, outside), "Cannot create synthetic junction fixture");
    bool rejected = false;
    try { using var guard = new SafeOutput(path); } catch (ArchiveProblem ex) when (ex.Code == "unsafe-link") { rejected = true; }
    Assert(rejected, "Existing junction accepted");
    using var ancestorDelete = Native.Open(root, 0x10000);
    Assert(!ancestorDelete.IsInvalid, "Constructor failure leaked an ancestor lock");
    Assert(!Directory.EnumerateFileSystemEntries(outside).Any(), "Junction target was modified");
});
Case("Hard-linked temporary source is rejected without modifying original timestamp", () =>
{
    string path = Path.Combine(root, "hardlink-source"), original = Path.Combine(root, "original.txt"); Directory.CreateDirectory(path);
    File.WriteAllText(original, "original"); File.SetLastWriteTime(original, new DateTime(2019, 1, 2));
    string source = Path.Combine(path, "part.tmp"); Assert(Native.CreateHardLinkW(source, original, IntPtr.Zero), "Hard-link fixture creation failed");
    using var guard = new SafeOutput(path); bool rejected = false;
    try { guard.CommitFile(source, Path.Combine(path, "out.txt"), true, new DateTime(2023, 1, 1)); }
    catch (ArchiveProblem ex) when (ex.Code == "unsafe-link") { rejected = true; }
    Assert(rejected && File.ReadAllText(original) == "original" && File.GetLastWriteTime(original).Year == 2019, "Original content or metadata changed");
});
Case("Replacing a hard-linked destination preserves the other link", () =>
{
    string path = Path.Combine(root, "hardlink-target"), original = Path.Combine(root, "another-original.txt"); Directory.CreateDirectory(path);
    File.WriteAllText(original, "original");
    string target = Path.Combine(path, "out.txt"); Assert(Native.CreateHardLinkW(target, original, IntPtr.Zero), "Hard-link fixture creation failed");
    using var guard = new SafeOutput(path); string source = Path.Combine(path, "part.tmp"); File.WriteAllText(source, "new");
    guard.CommitFile(source, target, true);
    Assert(File.ReadAllText(original) == "original" && File.ReadAllText(target) == "new", "Hard-link destination was written through");
});
Case("Commit refuses cross-directory moves", () =>
{
    using var guard = new SafeOutput(Path.Combine(root, "cross-directory"));
    string source = Path.Combine(root, "cross-source.tmp"); File.WriteAllText(source, "source"); bool rejected = false;
    try { guard.CommitFile(source, guard.Resolve("target.txt"), false); }
    catch (ArchiveProblem ex) when (ex.Code == "unsafe-path") { rejected = true; }
    Assert(rejected && File.Exists(source), "Cross-directory commit accepted");
});
Case("Extraction temporary handle stays exclusive through verified commit", () =>
{
    using var guard = new SafeOutput(Path.Combine(root, "continuous-handle"));
    string source = guard.Resolve("part.tmp"), target = guard.Resolve("verified.txt");
    using (var stream = guard.CreateTemporaryFile(source))
    {
        stream.Write(Encoding.UTF8.GetBytes("verified payload")); stream.Flush();
        using (var writer = Native.Open(source, 0x40000000)) Assert(writer.IsInvalid && Marshal.GetLastWin32Error() == 32, "Concurrent writer accepted");
        using (var deleter = Native.Open(source, 0x10000)) Assert(deleter.IsInvalid && Marshal.GetLastWin32Error() == 32, "Concurrent replace accepted");
        Assert(stream.Length == 16, "Length check did not inspect same file");
        guard.CommitFile(stream, source, target, false);
    }
    Assert(File.ReadAllText(target) == "verified payload" && !File.Exists(source), "Committed content mismatch");
});
Case("Commit refuses a handle from a different directory even with a forged source path", () =>
{
    using var guard = new SafeOutput(Path.Combine(root, "forged-handle"));
    string outside = Path.Combine(root, "outside-handle.tmp"); File.WriteAllText(outside, "original");
    using var stream = new FileStream(outside, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    bool rejected = false;
    try { guard.CommitFile(stream, guard.Resolve("outside-handle.tmp"), guard.Resolve("bad.txt"), true); }
    catch (ArchiveProblem ex) when (ex.Code == "unsafe-path") { rejected = true; }
    Assert(rejected && File.Exists(outside) && !File.Exists(guard.Resolve("bad.txt")), "Forged source handle accepted");
});
Case("Read-only source pin rejects metadata-only junction mutation before reading", () =>
{
    string source = Path.Combine(root, "mutated-source"), outside = Path.Combine(root, "unselected-source");
    Directory.CreateDirectory(source); Directory.CreateDirectory(outside); File.WriteAllText(Path.Combine(outside, "private.txt"), "unselected content");
    using var guard = new SafeOutput(Path.Combine(root, "source-read-guard"));
    guard.PinDirectory(source, protectContents: false);
    using (var mutation = Native.Open(source, 0x100)) Assert(Native.SetJunction(mutation, outside), "Cannot establish metadata mutation fixture");
    bool rejected = false;
    try { using var stream = guard.OpenSourceFile(Path.Combine(source, "private.txt")); }
    catch (ArchiveProblem ex) when (ex.Code is "unsafe-link" or "unsafe-path") { rejected = true; }
    Assert(rejected, "Read followed mutated source directory outside selection");
});
Case("Source read handle blocks data replacement and leaves source untouched", () =>
{
    string source = Path.Combine(root, "read-source.txt"); File.WriteAllText(source, "original");
    using var guard = new SafeOutput(Path.Combine(root, "read-source-guard"));
    using (var stream = guard.OpenSourceFile(source))
    {
        using var writer = Native.Open(source, 0x40000000); Assert(writer.IsInvalid && Marshal.GetLastWin32Error() == 32, "Source remained writable");
        using var reader = new StreamReader(stream); Assert(reader.ReadToEnd() == "original", "Source content mismatch");
    }
    Assert(File.ReadAllText(source) == "original", "Source changed");
});
string core = typeof(SafeOutput).Assembly.Location;
string report = JsonSerializer.Serialize(new { date = DateTimeOffset.Now, root, core, coreSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(core))), runtimeVersion = Environment.Version.ToString(), os = RuntimeInformation.OSDescription, passed = failures == 0, checks }, new JsonSerializerOptions { WriteIndented = true });
if (args.Length == 1)
{
    string file = Path.GetFullPath(args[0]);
    if (!file.StartsWith(@"E:\", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Test reports must stay on E:");
    Directory.CreateDirectory(Path.GetDirectoryName(file)!); File.WriteAllText(file, report);
}
Console.WriteLine(report);
return failures == 0 ? 0 : 1;

static class Native
{
    public static SafeFileHandle Open(string path, uint access) => CreateFileW(path, access, 1 | 2 | 4, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CreateHardLinkW(string name, string existing, IntPtr security);
    public static bool SetJunction(SafeFileHandle handle, string target)
    {
        byte[] sub = Encoding.Unicode.GetBytes(@"\??\" + target), print = Encoding.Unicode.GetBytes(target);
        byte[] data = new byte[16 + sub.Length + 2 + print.Length + 2];
        BitConverter.GetBytes(0xA0000003u).CopyTo(data, 0); BitConverter.GetBytes((ushort)(data.Length - 8)).CopyTo(data, 4);
        BitConverter.GetBytes((ushort)sub.Length).CopyTo(data, 10); BitConverter.GetBytes((ushort)(sub.Length + 2)).CopyTo(data, 12); BitConverter.GetBytes((ushort)print.Length).CopyTo(data, 14);
        sub.CopyTo(data, 16); print.CopyTo(data, 18 + sub.Length);
        return DeviceIoControl(handle, 0x000900A4, data, data.Length, IntPtr.Zero, 0, out _, IntPtr.Zero);
    }
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[] input, int inputSize, IntPtr output, int outputSize, out int returned, IntPtr overlapped);
}
