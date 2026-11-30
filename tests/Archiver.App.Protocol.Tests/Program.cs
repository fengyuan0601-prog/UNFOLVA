// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using Ideorin.Archiver.App;
using Ideorin.Archiver.Core;

if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "Ideorin.Archiver.Worker")
{
    // The watchdog fixture waits for the initial request, then ignores cancellation.
    if (await Console.In.ReadLineAsync() == null) return;
    using var descendant = Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Archiver.App.Protocol.Tests.exe")) { UseShellExecute = false, CreateNoWindow = true, ArgumentList = { "sleep" } })!;
    Console.WriteLine(JsonSerializer.Serialize(new WorkerEvent { Kind = "progress", Message = descendant.Id.ToString(), Bytes = 1 }, Protocol.Json)); Console.Out.Flush();
    await Task.Delay(Timeout.Infinite); return;
}
if (args.FirstOrDefault() == "sleep") { await Task.Delay(Timeout.Infinite); return; }
if (args.FirstOrDefault() == "tree")
{
    if (Console.ReadLine() != "start") return;
    using var descendant = Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, ArgumentList = { "sleep" } })!;
    Console.WriteLine(descendant.Id); Console.Out.Flush(); await Task.Delay(Timeout.Infinite); return;
}
if (args.FirstOrDefault() == "holder")
{
    using var job = new NativeJob();
    using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, ArgumentList = { "tree" } })!;
    job.Attach(child); child.StandardInput.WriteLine("start"); child.StandardInput.Flush();
    string grandchild = (await child.StandardOutput.ReadLineAsync())!;
    Console.WriteLine($"{child.Id},{grandchild}"); Console.Out.Flush(); await Task.Delay(Timeout.Infinite); return;
}
string testRoot = Path.Combine(@"E:\Codex\Temp", "Unfolva-client-tests-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(testRoot);
var results = new List<object>();
async Task Test(string name, Func<Task> run)
{
    var timer = Stopwatch.StartNew();
    try { await run(); results.Add(new { name, passed = true, elapsedMs = timer.ElapsedMilliseconds }); Console.WriteLine("PASS " + name); }
    catch (Exception e) { results.Add(new { name, passed = false, error = e.Message, elapsedMs = timer.ElapsedMilliseconds }); Console.WriteLine("FAIL " + name + " " + e.Message); Environment.ExitCode = 1; }
}
void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
string zip = Path.Combine(testRoot, "中文样本.zip");
using (var stream = File.Create(zip)) using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
{
    using (var writer = new StreamWriter(archive.CreateEntry("中文/测试.txt").Open())) writer.Write("中文内容：UNFOLVA 😀");
    using var bytes = archive.CreateEntry("large.bin", CompressionLevel.NoCompression).Open(); byte[] buffer = new byte[1024 * 1024]; Random.Shared.NextBytes(buffer);
    for (int i = 0; i < 256; i++) bytes.Write(buffer);
}
await Test("private-pipe-list-real-worker", async () =>
{
    var result = await WorkerClient.Run(new() { Archive = zip }, _ => { }, CancellationToken.None);
    Require(result.Success && result.Items?.Length == 2, "List did not return 2 entries.");
});
await Test("malformed-zip64-rejected-by-real-worker-without-cancellation", async () =>
{
    string malformed = Path.Combine(testRoot, "negative-zip64.zip");
    using (var writer = new BinaryWriter(File.Create(malformed)))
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
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var result = await WorkerClient.Run(new() { Archive = malformed, MaxEntries = 100 }, _ => { }, deadline.Token);
    Require(!result.Success && result.Code is not ("cancelled" or "worker"), "Malformed metadata did not terminate as a normal failure.");
});
await Test("private-pipe-selected-extraction", async () =>
{
    var list = await WorkerClient.Run(new() { Archive = zip }, _ => { }, CancellationToken.None);
    string output = Path.Combine(testRoot, "selected");
    var result = await WorkerClient.Run(new() { Operation = "extract", Archive = zip, Destination = output, Selected = [list.Items!.Single(x => x.Key.Contains("测试")).Id] }, _ => { }, CancellationToken.None);
    Require(result.Success, "Selected extraction failed: " + JsonSerializer.Serialize(result, Protocol.Json));
    Require(File.ReadAllText(Path.Combine(output, "中文", "测试.txt")) == "中文内容：UNFOLVA 😀", "Selected output content differed.");
    Require(!File.Exists(Path.Combine(output, "large.bin")), "Unselected entry extracted.");
});
await Test("cooperative-cancel-no-partial-commit", async () =>
{
    using var cancel = new CancellationTokenSource(); string output = Path.Combine(testRoot, "cancelled");
    var result = await WorkerClient.Run(new() { Operation = "extract", Archive = zip, Destination = output }, e => { if (e.Bytes > 0) cancel.Cancel(); }, cancel.Token);
    Require(!result.Success && result.Code == "cancelled", "Cancellation was not reported.");
    Require(!File.Exists(Path.Combine(output, "large.bin")), "Large partial file committed.");
});
await Test("ui-abrupt-exit-kills-worker-and-descendant", async () =>
{
    using var holder = Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, ArgumentList = { "holder" } })!;
    string ids = await holder.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)) ?? throw new IOException("Missing job IDs.");
    using var child = Process.GetProcessById(int.Parse(ids.Split(',')[0])); using var descendant = Process.GetProcessById(int.Parse(ids.Split(',')[1]));
    holder.Kill(); await holder.WaitForExitAsync();
    await Task.WhenAll(child.WaitForExitAsync(), descendant.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(10));
    Require(child.HasExited && descendant.HasExited, "Process job leaked a child.");
});
await Test("cancel-watchdog-kills-stalled-worker-and-child", async () =>
{
    string worker = Path.Combine(AppContext.BaseDirectory, "Ideorin.Archiver.Worker.exe"), backup = worker + ".test-original";
    if (!Path.GetPathRoot(AppContext.BaseDirectory)!.Equals(@"E:\", StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('\\')).Equals("app-protocol-tests", StringComparison.OrdinalIgnoreCase)) throw new IOException("Watchdog fixture must run in an isolated E: output directory named app-protocol-tests.");
    File.Move(worker, backup, false);
    try
    {
        File.Copy(Environment.ProcessPath!, worker, false);
        int childId = 0; using var cancel = new CancellationTokenSource(); var elapsed = Stopwatch.StartNew();
        var result = await WorkerClient.Run(new() { Archive = zip }, e => { childId = int.Parse(e.Message); cancel.Cancel(); }, cancel.Token);
        Require(result.Code == "cancelled" && !result.Success && elapsed.Elapsed < TimeSpan.FromSeconds(25), "Stalled task was not terminated within the deadline.");
        bool exited; try { using var child = Process.GetProcessById(childId); exited = child.HasExited; } catch (ArgumentException) { exited = true; }
        Require(exited, "Watchdog left a descendant alive.");
    }
    finally { File.Delete(worker); File.Move(backup, worker, false); }
});
string report = Path.Combine(testRoot, "client-protocol.json");
File.WriteAllText(report, JsonSerializer.Serialize(new { recordedAt = DateTimeOffset.Now, windows = Environment.OSVersion.ToString(), testRoot, results }, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine(report);

namespace Ideorin.Archiver.App
{
    public static class AppStorage { public static string Path => @"E:\Codex\Temp"; }
}
