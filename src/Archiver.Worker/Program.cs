using System.Text;
using System.Text.Json;
using Ideorin.Archiver.Core;

Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);
// The process accepts exactly one request on redirected stdin. No secrets in arguments or disk files.
var line = await Console.In.ReadLineAsync();
if (line == null) return 2;
ArchiveRequest? request;
try { request = JsonSerializer.Deserialize<ArchiveRequest>(line, Protocol.Json); }
catch (JsonException) { return 2; }
line = null;
if (request == null) return 2;
using var cancel = new CancellationTokenSource();
_ = Task.Run(async () => { try { while (await Console.In.ReadLineAsync() is string command) if (command == "cancel") cancel.Cancel(); cancel.Cancel(); } catch (IOException) { cancel.Cancel(); } });
var gate = new object();
void Emit(WorkerEvent e) { lock (gate) { Console.WriteLine(JsonSerializer.Serialize(e, Protocol.Json)); Console.Out.Flush(); } }
var engine = new ArchiveEngine(Path.Combine(AppContext.BaseDirectory, "engine", "7z.exe"));
int pending = TaskRecovery.RecoverPending(Path.GetTempPath());
if (pending > 0) Emit(new() { Message = $"有 {pending} 项临时文件恢复尚待完成，后续会再次检查。" });
var result = await Task.Run(() => engine.Execute(request, Emit, cancel.Token));
request = null;
// A large listing goes in chunks, so neither process holds the whole directory as one JSON text.
const int ItemsPerEvent = 2000;
if (result.Items is { Length: > ItemsPerEvent } items)
{
    for (int start = 0; start < items.Length; start += ItemsPerEvent)
        Emit(new() { Kind = "items", Items = items[start..Math.Min(start + ItemsPerEvent, items.Length)] });
    result = result with { Items = null };
}
Emit(result);
return result.Success ? 0 : 1;
