// SPDX-License-Identifier: MIT
// Isolated native pipe transport fixture. This is not the WPF application.
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

string folder = Environment.GetEnvironmentVariable("UNFOLVA_SHELL_TEST_RESULT") ?? throw new Exception("Missing isolated test directory");
if (!folder.StartsWith(@"E:\Codex\Temp\Unfolva-Shell-", StringComparison.OrdinalIgnoreCase)) throw new Exception("Invalid test directory");
if (args.Length != 2 || args[0] != "--shell-pipe" || !Guid.TryParseExact(args[1], "D", out var id)) throw new Exception("Invalid invocation");
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
using var pipe = new NamedPipeClientStream(".", "Unfolva-Shell-" + id.ToString("D"), PipeDirection.In, PipeOptions.Asynchronous);
await pipe.ConnectAsync(timeout.Token);
using var bytes = new MemoryStream(); byte[] buffer = new byte[16 * 1024]; int count;
while ((count = await pipe.ReadAsync(buffer, timeout.Token)) > 0) { if (bytes.Length + count > 32 * 1024 * 1024) throw new Exception("Oversized request"); bytes.Write(buffer, 0, count); }
string[] lines = new UnicodeEncoding(false, false, true).GetString(bytes.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
string command = lines.First();
if (command is not ("--open" or "--extract-here" or "--extract-to" or "--create" or "--create-zip")) throw new Exception("Unexpected command");
File.WriteAllText(Path.Combine(folder, command[2..] + ".json"), JsonSerializer.Serialize(new { command, paths = lines.Skip(1).ToArray(), processId = Environment.ProcessId }));
