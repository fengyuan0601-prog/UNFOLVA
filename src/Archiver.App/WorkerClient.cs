// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Ideorin.Archiver.Core;

namespace Ideorin.Archiver.App;

public static class WorkerClient
{
    internal static string TemporaryRoot => AppStorage.Path;
    public static Task<WorkerEvent> Run(ArchiveRequest request, Action<WorkerEvent> progress, CancellationToken token)
        => Task.Run(() => RunControlled(request, progress, token));

    private static async Task<WorkerEvent> RunControlled(ArchiveRequest request, Action<WorkerEvent> progress, CancellationToken token)
    {
        if (token.IsCancellationRequested) return Cancelled();
        string exe = Path.Combine(AppContext.BaseDirectory, "Unfolva.Public.Worker.exe");
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        start.Environment["TEMP"] = start.Environment["TMP"] = TemporaryRoot;
        using var job = new NativeJob();
        using var process = Process.Start(start) ?? throw new IOException("无法启动任务进程。");
        job.Attach(process); // The worker waits for stdin; no archive is touched before assignment.
        using var stopWatchdog = new CancellationTokenSource();
        using var inputGate = new SemaphoreSlim(1, 1);
        var exited = process.WaitForExitAsync();
        var errors = DrainErrors(process.StandardError);
        bool forced = false;
        var watchdog = WatchCancellation();
        WorkerEvent? result = null;
        List<ArchiveItem>? listed = null; // a large listing arrives in chunks before the result
        try
        {
            await inputGate.WaitAsync(token);
            try
            {
                string json = JsonSerializer.Serialize(request, Protocol.Json);
                await process.StandardInput.WriteLineAsync(json.AsMemory(), token);
                await process.StandardInput.FlushAsync(token);
            }
            finally { inputGate.Release(); }
            while (await process.StandardOutput.ReadLineAsync() is string line)
            {
                var update = JsonSerializer.Deserialize<WorkerEvent>(line, Protocol.Json);
                if (update == null) continue;
                if (update.Kind == "items") (listed ??= []).AddRange(update.Items ?? []);
                else if (update.Kind == "result") result = listed != null && update.Items == null ? update with { Items = [.. listed] } : update;
                else progress(update);
            }
            await exited; await errors;
            if (forced || token.IsCancellationRequested && result?.Success != true) return Cancelled(forced);
            // A structured result and a matching exit status are both required for success.
            if (result?.Success == true && process.ExitCode != 0) return new() { Kind = "result", Code = "worker", Message = "任务进程异常退出，未确认成功；可能达到 8 GiB 内存安全限额。" };
            return result ?? new() { Kind = "result", Code = "worker", Message = "任务进程退出，未收到完成确认；可能达到 8 GiB 内存安全限额。" };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { job.Terminate(); await exited; return Cancelled(true); }
        finally
        {
            stopWatchdog.Cancel();
            try { await watchdog; } catch (OperationCanceledException) { }
            if (!process.HasExited) { job.Terminate(); await exited; }
            await errors;
        }

        async Task WatchCancellation()
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, stopWatchdog.Token);
            try { await Task.Delay(Timeout.Infinite, linked.Token); }
            catch (OperationCanceledException) { }
            if (!token.IsCancellationRequested || stopWatchdog.IsCancellationRequested || exited.IsCompleted) return;
            // Timeout covers a blocked stdin write as well as a stalled decoder.
            Task signal = SignalCancel();
            if (await Task.WhenAny(exited, Task.Delay(TimeSpan.FromSeconds(15), stopWatchdog.Token)) != exited && !stopWatchdog.IsCancellationRequested)
            { forced = true; job.Terminate(); }
            try { await signal; } catch (Exception e) when (e is IOException or InvalidOperationException or OperationCanceledException) { }
        }
        async Task SignalCancel()
        {
            await inputGate.WaitAsync(stopWatchdog.Token);
            try { await process.StandardInput.WriteLineAsync("cancel"); await process.StandardInput.FlushAsync(); }
            finally { inputGate.Release(); }
        }
    }
    private static WorkerEvent Cancelled(bool forced = false) => new()
    {
        Kind = "result", Code = "cancelled", Message = forced ? "任务已终止，未确认全部完成。已完成文件保留；本次临时文件可能需要清理。" : "任务已取消，未确认全部完成。"
    };
    private static async Task DrainErrors(StreamReader reader)
    {
        // Never retain or display raw child diagnostics; they can contain source paths.
        char[] buffer = new char[2048];
        while (await reader.ReadAsync(buffer) != 0) { }
    }
}
