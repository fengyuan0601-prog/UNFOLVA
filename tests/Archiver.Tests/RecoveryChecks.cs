using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using Ideorin.Archiver.Core;

internal static class RecoveryChecks
{
    public static int Run(string project)
    {
        string root = Path.Combine(@"E:\Codex\Temp", "Unfolva-Recovery-Test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string scratch = Path.Combine(root, "scratch");
        Directory.CreateDirectory(scratch);
        var engine = Path.Combine(project, "third_party", "engine", "7za.exe");
        string source = Path.Combine(root, "private.txt");
        File.WriteAllText(source, "synthetic worker cleanup fixture");
        string sourceHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(source)));
        string zip = Path.Combine(root, "ordinary.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        using (var entry = archive.CreateEntry("ordinary.txt", CompressionLevel.NoCompression).Open())
            entry.Write(new byte[1024 * 1024]);
        string gzip = Path.Combine(root, "ordinary.txt.gz");
        using (var stream = File.Create(gzip))
        using (var archive = new GZipStream(stream, CompressionMode.Compress))
            archive.Write(System.Text.Encoding.UTF8.GetBytes("synthetic GZip source"));

        string recoveryRoot = Path.Combine(scratch, "Unfolva-Recovery");
        List<object> results = [];
        int Workspaces() => Directory.GetDirectories(recoveryRoot, "work-*", SearchOption.AllDirectories).Length;
        int Journals() => Directory.GetFiles(recoveryRoot, "*.jsonl", SearchOption.AllDirectories).Length;
        void Record(string name, bool result)
        {
            if (!result) throw new InvalidOperationException(name);
            results.Add(new { name, passed = true });
        }

        using (var child = Start("create", root, scratch, engine))
        {
            ReachCheckpoint(child);
            Record("Active lease protects private snapshot and staged archive",
                Directory.GetFiles(recoveryRoot, "private.txt", SearchOption.AllDirectories).Length == 1
                && Directory.GetFiles(recoveryRoot, "encoded.zip", SearchOption.AllDirectories).Length == 1
                && !Directory.EnumerateDirectories(root, ".ideorin-input-*", SearchOption.TopDirectoryOnly).Any()
                && TaskRecovery.RecoverPending(scratch) == 0 && Workspaces() == 1);
        }
        Record("Killed create task recovers plaintext snapshot and encoder output",
            TaskRecovery.RecoverPending(scratch) == 0 && Workspaces() == 0 && Journals() == 0
            && Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(source))) == sourceHash
            && !File.Exists(Path.Combine(root, "result.zip")));

        using (var child = Start("gzip", root, scratch, engine)) ReachCheckpoint(child);
        Record("Killed outer decode recovers materialized bytes",
            Directory.GetFiles(recoveryRoot, "*.decoded", SearchOption.AllDirectories).Length == 1
            && TaskRecovery.RecoverPending(scratch) == 0 && Workspaces() == 0 && Journals() == 0);

        string output = Path.Combine(root, "output");
        using (var child = Start("extract", root, scratch, engine)) ReachCheckpoint(child);
        Record("Killed extract removes the recorded partial without committing the file",
            Directory.GetFiles(output, "*.partial").Length == 1
            && TaskRecovery.RecoverPending(scratch) == 0 && Directory.GetFiles(output).Length == 0 && Journals() == 0);

        using (var child = Start("extract", root, scratch, engine)) ReachCheckpoint(child);
        string old = Directory.GetFiles(output, "*.partial").Single();
        string moved = Path.Combine(output, "moved-original.txt");
        File.Move(old, moved);
        File.WriteAllText(old, "unrelated replacement");
        Record("Recovery preserves an unrelated same-name replacement and a moved file",
            TaskRecovery.RecoverPending(scratch) == 0 && Journals() == 0
            && File.ReadAllText(old) == "unrelated replacement" && File.Exists(moved));

        Console.WriteLine(JsonSerializer.Serialize(new { passed = true, root, results }));
        return 0;
    }

    private sealed class Child(Process process) : IDisposable
    {
        public Process Process { get; } = process;
        public void Dispose()
        {
            if (!Process.HasExited) { Process.Kill(entireProcessTree: true); Process.WaitForExit(); }
            Process.Dispose();
        }
    }

    private static Child Start(string mode, string root, string scratch, string engine)
    {
        var command = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true
        };
        if (Path.GetFileNameWithoutExtension(command.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            command.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
        foreach (var arg in new[] { "--recovery-child", mode, root, engine }) command.ArgumentList.Add(arg);
        command.Environment["TEMP"] = command.Environment["TMP"] = scratch;
        return new Child(Process.Start(command)!);
    }

    private static void ReachCheckpoint(Child child)
    {
        string? line = child.Process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(35)).GetAwaiter().GetResult();
        if (line != "checkpoint") throw new IOException("Recovery fixture worker exited before writing temporary data: " + line);
    }

    public static int RunChild(string mode, string root, string engine)
    {
        var request = mode switch
        {
            "create" => new ArchiveRequest { Operation = "create", Sources = [Path.Combine(root, "private.txt")], Destination = Path.Combine(root, "result.zip") },
            "gzip" => new ArchiveRequest { Operation = "list", Archive = Path.Combine(root, "ordinary.txt.gz") },
            "extract" => new ArchiveRequest { Operation = "extract", Archive = Path.Combine(root, "ordinary.zip"), Destination = Path.Combine(root, "output") },
            _ => throw new ArgumentException(nameof(mode))
        };
        var result = new ArchiveEngine(engine).Execute(request, progress =>
        {
            bool checkpoint = mode switch
            {
                "create" => progress.Message == "正在校验生成的压缩包",
                "gzip" => progress.Message == "正在读取并校验压缩内容",
                _ => progress.Bytes > 0 && progress.Completed == 0
            };
            if (!checkpoint) return;
            Console.WriteLine("checkpoint");
            Console.Out.Flush();
            Thread.Sleep(Timeout.Infinite);
        }, CancellationToken.None);
        Console.WriteLine(JsonSerializer.Serialize(result));
        return 1;
    }
}
