using System.Diagnostics;
using System.Text;
using System.Security.Cryptography;

namespace Ideorin.Archiver.Core;

/// <summary>A finished, verified file waiting in a commit group, with the pinned parent it is committed in.</summary>
internal sealed record GroupFile(int Id, FileStream Stream, string Temp, string Target, DateTime? Modified, string Key, long Size,
    Microsoft.Win32.SafeHandles.SafeFileHandle ParentDirectory, string ParentPath);

public sealed class ArchiveEngine(string enginePath, Action<Exception>? diagnostic = null)
{
    public WorkerEvent Execute(ArchiveRequest request, Action<WorkerEvent> emit, CancellationToken ct)
    {
        int completed = 0, skipped = 0; long bytes = 0;
        string? currentEntry = null;
        int? currentEntryId = null;
        WorkerEvent Failure(string code, string message) => Failed(code, message, completed, skipped, bytes) with { FailedEntry = currentEntry, FailedEntryId = currentEntryId };
        try
        {
            using var recovery = new TaskRecovery();
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            if (request.MaxBytes <= 0 || request.MaxEntries <= 0) throw new ArchiveProblem("limit", "安全限额必须大于零。");
            if (request.Operation == "create") return Create(request, emit, ct, recovery);
            var path = VolumeSet.Resolve(request.Archive);
            // Integrity tests always decode the source again rather than reuse an earlier decoding.
            using var source = ArchiveSource.Open(path, request.MaxBytes, request.MaxEntries, enginePath, emit, ct, recovery, reuseDecoded: request.Operation != "test");
            using var archive = source.SingleFile is null ? source.OpenArchive(request, enginePath, ct) : null;
            string? stamp = request.Operation is "list" or "extract" || request.ExpectedArchiveStamp != null ? source.GetStamp() : null;
            if (request.ExpectedArchiveStamp != null && !string.Equals(stamp, request.ExpectedArchiveStamp, StringComparison.Ordinal))
                throw new ArchiveProblem("archive-changed", "压缩包或分卷自浏览后已更改。请重新打开压缩包，核对内容后重试。");
            int count = archive?.Count ?? 1;
            if (count > request.MaxEntries) throw new ArchiveProblem("limit", "压缩包条目数超过本次安全限额。");
            if (source.TarEntries is { } expectedEntries && count != expectedEntries)
                throw new ArchiveProblem("integrity", "TAR 元数据与实际条目边界不一致。");
            var entries = new ArchiveItem[count];
            long declared = 0;
            for (int id = 0; id < count; ++id)
            {
                var item = source.SingleFile ?? archive!.GetItem(id);
                if (source.TarEntries.HasValue)
                {
                    string key = item.Key;
                    int offset = 0;
                    while (key.Length - offset > 2 && key.AsSpan(offset).StartsWith("./", StringComparison.Ordinal)) offset += 2;
                    item = item with { Key = key[offset..] };
                }
                entries[id] = item;
                declared = checked(declared + Math.Max(0, item.Size));
            }
            bool IsRoot(ArchiveItem entry) => source.TarEntries.HasValue && entry.Directory && !entry.Link && entry.Key is "." or "./";
            if (request.Operation == "list")
            {
                var visible = entries.Where(e => !IsRoot(e)).ToArray();
                return new() { Kind = "result", Success = true, Path = path, ArchiveStamp = stamp, Items = visible,
                    Message = $"{visible.Length:N0} 个条目 · {Display.Bytes(declared)}" };
            }
            if (request.Operation is not ("extract" or "test")) throw new ArchiveProblem("request", "未知操作。");
            bool testing = request.Operation == "test";
            string root = testing ? recovery.Workspace : request.Destination;
            var selected = request.Selected?.ToHashSet();
            if (selected != null && (selected.Count == 0 || selected.Any(i => i < 0 || i >= entries.Length || IsRoot(entries[i]))))
                throw new ArchiveProblem("selection", "请选择压缩包中的有效条目。");
            var items = entries.Where(e => !IsRoot(e) && (selected == null || selected.Contains(e.Id))).ToArray();
            var done = request.Done?.ToHashSet();
            if (done != null && (testing || request.ExpectedArchiveStamp == null || done.Any(i => i < 0 || i >= entries.Length)))
                throw new ArchiveProblem("request", "续做请求无效。");
            long declaredForOperation = archive?.Solid == true
                ? declared : items.Aggregate(0L, (sum, e) => checked(sum + Math.Max(0, e.Size)));
            if (declaredForOperation > request.MaxBytes) throw new ArchiveProblem("limit", "声明的解压体积超过本次安全限额，可在解压对话框调整。");
            int renamedEntries = 0;
            for (int i = 0; i < items.Length; i++)
            {
                var item = items[i];
                currentEntry = item.Key; currentEntryId = item.Id;
                if (item.Link) throw new ArchiveProblem("unsafe-link", "压缩包包含链接或特殊条目，普通解压拒绝此条目：" + item.Key);
                string mapped = SafeOutput.MapEntryKey(item.Key, out bool changed);
                if (changed) { renamedEntries++; items[i] = entries[item.Id] = item with { Key = mapped }; }
            }
            currentEntry = null; currentEntryId = null;
            // The stamp lets a retry of this task skip what this attempt writes.
            if (!testing) emit(new() { Message = "正在解压…", ArchiveStamp = stamp });
            byte[]? zoneIdentifier = testing ? null : source.GetZoneIdentifier();
            using var output = new SafeOutput(root);
            foreach (var directory in items.Where(e => e.Directory))
            {
                ct.ThrowIfCancellationRequested();
                currentEntry = directory.Key; currentEntryId = directory.Id;
                if (!testing) output.PinDirectory(output.Resolve(directory.Key));
                completed++;
            }
            currentEntry = null; currentEntryId = null;
            FileStream? tempStream = null;
            string? target = null, temp = null, resolved = null;
            long current = 0, lastReport = 0;
            ArchiveItem active = default!;
            bool skip = false;
            // Group commit, pipelined. Temporary names for a group's files are reserved in a recovery journal with one
            // durable write before any of them is created, so recovery still finds every temporary file after a crash.
            // A finished group is committed on a background thread while the next group is extracted: its files are
            // checked, made durable together with one storage cache flush, and only then renamed in archive order, so
            // a committed name never points at unflushed contents. Two journals alternate between the group being
            // collected and the group being committed, so each journal is truncated once its own group is committed.
            // The committing thread touches neither journal nor the pinned-directory table.
            const int GroupFiles = 256;
            const long GroupMilliseconds = 1000; // keeps the completed count and cancellation responsive
            const long GroupBytes = 64L * 1024 * 1024;
            int[] order = items.Where(e => !e.Directory && done?.Contains(e.Id) != true).Select(e => e.Id).ToArray();
            completed += items.Count(e => !e.Directory && done?.Contains(e.Id) == true); // written by an earlier attempt
            var position = new Dictionary<int, int>(order.Length);
            for (int k = 0; k < order.Length; k++) position[order[k]] = k;
            var gate = new object(); // guards bytes, completed and skipped, and orders events
            using var spareJournal = new TaskRecovery();
            var journals = new[] { recovery, spareJournal };
            var planOffsets = new long?[2];
            int journalIndex = 0;
            var planned = new Dictionary<int, string>();
            var pending = new List<GroupFile>();
            var pendingNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long pendingBytes = 0, groupStarted = 0, queuedBytes = 0; // main thread only
            Task? inFlight = null;
            int inFlightJournal = -1;
            var inFlightNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // Free space is read once per group; files written since are subtracted, and a low reading is rechecked.
            long freeSpace = -1, writtenSinceFree = 0;
            bool HasRoom(string path, long need)
            {
                if (freeSpace >= 0 && freeSpace - writtenSinceFree >= need) return true;
                freeSpace = new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace; writtenSinceFree = 0;
                return freeSpace >= need;
            }
            bool overwrite = request.Conflict == ConflictPolicy.Overwrite;
            void Plan(int id)
            {
                planned.Clear();
                var names = new List<string>();
                int start = position.TryGetValue(id, out int found) ? found : -1;
                for (int k = Math.Max(start, 0); names.Count < GroupFiles && (start < 0 ? names.Count == 0 : k < order.Length); k++)
                {
                    int next = start < 0 ? id : order[k];
                    string name = Path.Combine(Path.GetDirectoryName(output.Resolve(entries[next].Key))!, ".ideorin-" + Guid.NewGuid().ToString("N") + ".partial");
                    planned[next] = name; names.Add(name);
                }
                long offset = journals[journalIndex].PlanFiles(names);
                planOffsets[journalIndex] ??= offset;
            }
            // Runs on the committing thread (or the main thread when settling). Uses only what the group carries.
            void CommitGroup(List<GroupFile> group)
            {
                int index = 0;
                try
                {
                    try { SafeOutput.FlushGroup(group.Select(p => (p.Stream, p.Temp, p.Target, p.Modified, p.ParentDirectory, p.ParentPath)).ToList(), zoneIdentifier); }
                    catch (AggregateException ex) when (ex.InnerExceptions.Count > 0)
                    {
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerExceptions.FirstOrDefault(e => e is ArchiveProblem) ?? ex.InnerExceptions[0]).Throw();
                    }
                    for (; index < group.Count; index++)
                    {
                        var p = group[index];
                        // Without overwrite the rename refuses any existing name, so only overwrite needs this check.
                        if (overwrite && File.Exists(p.Target)) SafeOutput.RejectReparse(p.Target);
                        SafeOutput.CommitGroupFile(p.Stream, p.Target, overwrite);
                        p.Stream.Dispose();
                        lock (gate)
                        {
                            bytes = checked(bytes + p.Size);
                            completed++;
                            emit(new() { Message = p.Key, Bytes = Math.Max(bytes, Interlocked.Read(ref queuedBytes)), Completed = completed, Skipped = skipped, Path = p.Target, CommittedEntryId = p.Id });
                        }
                    }
                }
                finally
                {
                    for (; index < group.Count; index++) group[index].Stream.Dispose(); // left for recovery cleanup
                }
            }
            // Waits for the group being committed. On success its journal records go: every name in them is committed
            // or was never created.
            void AwaitInFlight(bool releaseJournal = true)
            {
                if (inFlight == null) return;
                var task = inFlight; inFlight = null;
                try { task.GetAwaiter().GetResult(); }
                finally { inFlightNames.Clear(); freeSpace = -1; }
                if (releaseJournal && planOffsets[inFlightJournal] is long first) { journals[inFlightJournal].MarkCommitted(first); planOffsets[inFlightJournal] = null; }
            }
            // Hands the collected group to the committing thread and starts the next group in the other journal.
            void Dispatch()
            {
                if (pending.Count == 0) return;
                AwaitInFlight();
                var group = pending;
                pending = new List<GroupFile>();
                (inFlightNames, pendingNames) = (pendingNames, inFlightNames);
                pendingBytes = 0;
                planned.Clear(); // names reserved but not used belong to the dispatched group's journal
                inFlightJournal = journalIndex;
                journalIndex ^= 1;
                inFlight = Task.Run(() => CommitGroup(group));
            }
            // Commits everything finished so far before returning: used when a later name depends on what is on disk.
            void Settle(bool releaseJournal = true)
            {
                AwaitInFlight(releaseJournal);
                if (pending.Count == 0) return;
                var group = pending;
                pending = new List<GroupFile>(); pendingNames.Clear(); pendingBytes = 0;
                planned.Clear();
                try { CommitGroup(group); }
                finally { freeSpace = -1; }
                if (releaseJournal && planOffsets[journalIndex] is long first) { journals[journalIndex].MarkCommitted(first); planOffsets[journalIndex] = null; }
            }
            bool Waiting(string name) => pendingNames.Contains(name) || inFlightNames.Contains(name);
            void Begin(int id)
            {
                active = entries[id];
                currentEntry = active.Key; currentEntryId = active.Id;
                current = 0;
                skip = false;
                if (testing) return;
                target = resolved = output.Resolve(active.Key);
                output.PinDirectory(Path.GetDirectoryName(target)!);
                // A name a waiting file will take must exist on disk before the usual conflict checks run.
                if (Waiting(resolved)) Settle();
                if (SafeOutput.PathExists(target))
                {
                    SafeOutput.RejectReparse(target);
                    if (request.Conflict == ConflictPolicy.Skip) { skip = true; return; }
                    if (request.Conflict == ConflictPolicy.Rename)
                    {
                        target = SafeOutput.Rename(target);
                        if (Waiting(target)) { Settle(); target = SafeOutput.Rename(resolved); }
                    }
                    else if (Directory.Exists(target)) throw new IOException("同名目录不能被文件覆盖。");
                }
                if (!HasRoom(target, Math.Max(1_048_576, active.Size)))
                    throw new ArchiveProblem("disk-full", "目标磁盘剩余空间不足。");
                if (!planned.Remove(id, out temp) ||
                    !string.Equals(Path.GetDirectoryName(temp), Path.GetDirectoryName(target), StringComparison.OrdinalIgnoreCase))
                {
                    Plan(id);
                    planned.Remove(id, out temp);
                }
                tempStream = output.CreateTemporaryFile(temp!);
            }
            void Write(ReadOnlySpan<byte> chunk)
            {
                ct.ThrowIfCancellationRequested();
                current = checked(current + chunk.Length);
                if (active.Size >= 0 && current > active.Size)
                    throw new ArchiveProblem("integrity", "解压数据超过条目声明的长度。");
                if (checked(queuedBytes + current) > request.MaxBytes)
                    throw new ArchiveProblem("limit", "实际解压数据已达到本次任务的安全限额。");
                tempStream?.Write(chunk);
                long now = Environment.TickCount64;
                if (now - lastReport > 120)
                {
                    lastReport = now;
                    lock (gate) emit(new() { Message = active.Key, Bytes = queuedBytes + current, Completed = completed, Skipped = skipped });
                }
            }
            unsafe void WriteNative(nint buffer, int length) => Write(new ReadOnlySpan<byte>((void*)buffer, length));
            void Finish()
            {
                ct.ThrowIfCancellationRequested();
                if (active.Size >= 0 && current != active.Size) throw new ArchiveProblem("integrity", "解压长度校验失败。");
                Interlocked.Add(ref queuedBytes, current);
                if (tempStream != null)
                {
                    tempStream.Flush();
                    if (pending.Count == 0) groupStarted = Environment.TickCount64;
                    writtenSinceFree += current;
                    var (parentDirectory, parentPath) = output.CommitParent(temp!);
                    pending.Add(new(active.Id, tempStream, temp!, target!, active.Modified, active.Key, current, parentDirectory, parentPath));
                    pendingNames.Add(resolved!); pendingNames.Add(target!);
                    pendingBytes = checked(pendingBytes + current);
                    tempStream = null;
                    if (pending.Count >= GroupFiles || pendingBytes >= GroupBytes || Environment.TickCount64 - groupStarted >= GroupMilliseconds) Dispatch();
                }
                else
                {
                    lock (gate)
                    {
                        bytes = checked(bytes + current);
                        if (skip) skipped++; else completed++;
                        emit(new() { Message = active.Key, Bytes = queuedBytes, Completed = completed, Skipped = skipped, Path = null, VerifiedEntryId = testing ? active.Id : null });
                    }
                }
                currentEntry = null; currentEntryId = null;
            }
            try
            {
                if (archive != null) archive.Extract(order, Begin, WriteNative, Finish);
                else if (order.Length > 0) // a single stream an earlier attempt already wrote is not written again
                {
                    Begin(0);
                    byte[] buffer = new byte[131072];
                    int read;
                    while ((read = source.DecodedStream!.Read(buffer)) != 0) Write(buffer.AsSpan(0, read));
                    Finish();
                }
                Settle();
            }
            catch
            {
                // As before, files finished and verified before a failure or cancellation are kept.
                tempStream?.Dispose(); tempStream = null;
                try { AwaitInFlight(releaseJournal: false); } catch (Exception ex) when (ex is IOException or ArchiveProblem or UnauthorizedAccessException) { }
                try { Settle(releaseJournal: false); } catch (Exception ex) when (ex is IOException or ArchiveProblem or UnauthorizedAccessException) { }
                throw;
            }
            finally
            {
                tempStream?.Dispose();
                try { inFlight?.Wait(); } catch (AggregateException) { }
                foreach (var p in pending) p.Stream.Dispose();
            }
            return new() { Kind = "result", Success = true, Path = testing ? path : root, Bytes = bytes, Completed = completed, Skipped = skipped,
                Message = $"{(testing ? "校验完成" : "解压完成")}：{completed:N0} 个条目，跳过 {skipped:N0} 个"
                    + (renamedEntries > 0 && !testing ? $"；{renamedEntries:N0} 个名称含 Windows 不支持的字符，已改用可保存的名称" : "") };
        }
        catch (OperationCanceledException) { return Failure("cancelled", $"已取消；已完成 {completed} 个条目，保留已完成文件。"); }
        catch (Exception) when (ct.IsCancellationRequested) { return Failure("cancelled", $"已取消；已完成 {completed} 个条目，保留已完成文件。"); }
        catch (ArchiveProblem ex) { return Failure(ex.Code, ex.Message); }
        catch (UnauthorizedAccessException) { return Failure("access", "没有读取源文件或写入目标目录的权限。"); }
        catch (EndOfStreamException) { return Failure("format", "压缩包提前结束，请检查文件和分卷是否完整。"); }
        catch (Exception ex) when (ex is InvalidDataException)
        {
            diagnostic?.Invoke(ex);
            return currentEntry is null
                ? Failure("format", "无法读取压缩包目录，请检查文件格式与完整性。")
                : Failure("integrity", $"无法读取或校验条目：{currentEntry}");
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 39 or 112)
        {
            return Failure("disk-full", "磁盘剩余空间不足。");
        }
        catch (IOException) { return Failure("io", "文件操作失败：请检查剩余空间、访问权限、文件占用与分卷完整性。"); }
        catch (Exception ex)
        {
            diagnostic?.Invoke(ex);
            return Failure("archive", "压缩包处理未完成，请检查文件和分卷是否完整。");
        }
    }
    private static WorkerEvent Failed(string code, string message, int completed = 0, int skipped = 0, long bytes = 0) =>
        new() { Kind = "result", Code = code, Message = message, Completed = completed, Skipped = skipped, Bytes = bytes };

    private WorkerEvent Create(ArchiveRequest r, Action<WorkerEvent> emit, CancellationToken ct, TaskRecovery recovery)
    {
        if (r.Format is not ("zip" or "7z")) throw new ArchiveProblem("format", "只提供 ZIP 和 7z 创建。");
        if (r.Sources.Length == 0) throw new ArchiveProblem("source", "请先选择源文件或文件夹。");
        if (r.Password?.IndexOfAny(['\r', '\n', '\0']) >= 0) throw new ArchiveProblem("password", "密码不能包含换行或空字符。");
        if (r.Format == "zip" && r.Password is { Length: > 0 } zipPassword && (zipPassword.Length > 99 || zipPassword.Any(c => c < 0x20 || c > 0x7e)))
            throw new ArchiveProblem("password", "当前 ZIP 写入引擎要求 1–99 位可打印 ASCII 密码；中文密码请使用 7z。");
        string target = Path.GetFullPath(r.Destination), parent = Path.GetDirectoryName(target)!;
        SafeOutput.Normalize(Path.GetFileName(target));
        using var output = new SafeOutput(parent);
        if (File.Exists(target) || Directory.Exists(target)) throw new ArchiveProblem("exists", "输出已存在，请选择其他名称；创建压缩包不会覆盖原文件。");
        string staging = recovery.Workspace;
        string encoderDirectory = Path.Combine(staging, "encoder");
        string encoderName = "encoded." + r.Format;
        string encodedArchive = Path.Combine(encoderDirectory, encoderName);
        string tempArchive = Path.Combine(parent, ".ideorin-" + Guid.NewGuid().ToString("N") + ".partial");
        string list = Path.Combine(staging, "inputs.txt");
        SafeOutput? snapshot = null;
        var payloadNames = new List<string>();
        var snapshotFiles = new List<FileStream>();
        var expectedFiles = new Dictionary<string, (byte[] Hash, long Length)>(StringComparer.OrdinalIgnoreCase);
        var expectedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string payload = Path.Combine(staging, "payload");
        byte[] copyBuffer = new byte[131072];
        long total = 0; int count = 0;
        var targetDrive = new DriveInfo(Path.GetPathRoot(staging)!);
        // Sources are copied to an isolated snapshot. Reparse points are rejected and source files stay open
        // without delete/write sharing until the copy completes. No wildcard, listfile or shell interpretation.
        void CopySource(string source, string dest)
        {
            ct.ThrowIfCancellationRequested(); SafeOutput.RejectReparse(source);
            if (++count > r.MaxEntries) throw new ArchiveProblem("limit", "源文件数超过本次安全限额。");
            if (Directory.Exists(source))
            {
                output.PinDirectory(source, false);
                recovery.CreateDirectory(snapshot!, dest);
                snapshot!.PinDirectory(dest);
                expectedDirectories.Add(Path.GetRelativePath(payload, dest).Replace('\\', '/'));
                foreach (var p in Directory.EnumerateFileSystemEntries(source)) CopySource(p, Path.Combine(dest, Path.GetFileName(p)));
                return;
            }
            output.PinDirectory(Path.GetDirectoryName(source)!, false);
            using var input = output.OpenSourceFile(source);
            SafeOutput.RejectReparse(source);
            total = checked(total + input.Length);
            if (total > r.MaxBytes) throw new ArchiveProblem("limit", "源文件总大小超过本次安全限额。");
            if (targetDrive.AvailableFreeSpace < input.Length)
                throw new ArchiveProblem("disk-full", "临时磁盘剩余空间不足，无法准备源文件副本。");
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using (var destStream = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                recovery.TrackFile(dest, destStream);
                int n;
                while ((n = input.Read(copyBuffer)) != 0) { ct.ThrowIfCancellationRequested(); destStream.Write(copyBuffer, 0, n); digest.AppendData(copyBuffer, 0, n); }
                File.SetLastWriteTime(destStream.SafeFileHandle, File.GetLastWriteTime(input.SafeFileHandle));
                destStream.Flush(true);
            }
            byte[] expectedHash = digest.GetHashAndReset();
            // Thousands of these handles remain open. Disable per-file buffering;
            // one task-owned buffer serves all verification and cancellation checks.
            var locked = snapshot!.OpenSourceFile(dest, bufferSize: 1);
            snapshotFiles.Add(locked);
            using var verificationHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int read;
            while ((read = locked.Read(copyBuffer)) != 0) { ct.ThrowIfCancellationRequested(); verificationHash.AppendData(copyBuffer, 0, read); }
            if (!verificationHash.GetHashAndReset().SequenceEqual(expectedHash)) throw new ArchiveProblem("integrity", "源数据快照校验失败，已停止创建。");
            locked.Position = 0;
            expectedFiles.Add(Path.GetRelativePath(payload, dest).Replace('\\', '/'), (expectedHash, input.Length));
            emit(new() { Message = "准备：" + Path.GetFileName(source), Bytes = total, Completed = count });
        }
        try
        {
            snapshot = new SafeOutput(staging);
            recovery.CreateDirectory(snapshot, payload);
            snapshot.PinDirectory(payload);
            recovery.CreateDirectory(snapshot, encoderDirectory, encoderName);
            snapshot.PinDirectory(encoderDirectory);
            foreach (var source in r.Sources.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string sourcePrefix = source.TrimEnd('\\') + "\\";
                if (staging.StartsWith(sourcePrefix, StringComparison.OrdinalIgnoreCase) ||
                    target.StartsWith(sourcePrefix, StringComparison.OrdinalIgnoreCase))
                    throw new ArchiveProblem("source", "压缩包输出不能位于选中的源文件夹内，请选择其上级或其他目录。");
                string name = Path.GetFileName(source.TrimEnd('\\'));
                SafeOutput.Normalize(name);
                string dest = Path.Combine(payload, name);
                if (File.Exists(dest) || Directory.Exists(dest)) throw new ArchiveProblem("collision", "所选源文件有相同名称，请分开创建压缩包。");
                payloadNames.Add(name);
                CopySource(source, dest);
            }
            using (var listStream = new FileStream(list, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                recovery.TrackFile(list, listStream);
                using var writer = new StreamWriter(listStream, new UTF8Encoding(false));
                foreach (var item in payloadNames) writer.WriteLine(item);
            }
            string excludes = Path.Combine(staging, "excludes.txt");
            using (var excludeStream = new FileStream(excludes, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                recovery.TrackFile(excludes, excludeStream);
                using var writer = new StreamWriter(excludeStream, new UTF8Encoding(false));
                foreach (var guardPath in snapshot.GuardPaths.Where(p => p.StartsWith(payload + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                    writer.WriteLine(Path.GetRelativePath(payload, guardPath));
            }
            var start = new ProcessStartInfo(enginePath) { UseShellExecute = false, CreateNoWindow = true,
                WorkingDirectory = payload, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8 };
            string[] args = ["a", "-t" + r.Format, "-mx=" + Math.Clamp(r.Level, 0, 9), "-mmt=2", "-scsUTF-8", "-sccUTF-8", "-bd", "-bb0", "-y", "-spd", "-r"];
            foreach (var a in args) start.ArgumentList.Add(a);
            // ZIP's main name field must be portable even for readers that ignore Unicode extra fields.
            if (r.Format == "zip") start.ArgumentList.Add("-mcu=on");
            // Keep our own 7z output readable within the decoder's default dictionary budget.
            if (r.Format == "7z" && r.Level > 5) start.ArgumentList.Add("-md=64m");
            if (!string.IsNullOrEmpty(r.Password))
            {
                start.ArgumentList.Add("-p"); // Password itself only travels through a redirected private pipe.
                start.ArgumentList.Add(r.Format == "zip" ? "-mem=AES256" : "-mhe=" + (r.EncryptHeaders ? "on" : "off"));
            }
            start.ArgumentList.Add("-x@" + excludes);
            start.ArgumentList.Add(encodedArchive); start.ArgumentList.Add("@" + list);
            emit(new() { Message = "正在压缩；当前引擎无法提供准确总进度", Bytes = total });
            using var process = Process.Start(start) ?? throw new IOException("无法启动压缩引擎。");
            using var cancel = ct.Register(() => { try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { } });
            var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
            if (!string.IsNullOrEmpty(r.Password)) { process.StandardInput.WriteLine(r.Password); process.StandardInput.WriteLine(r.Password); }
            process.StandardInput.Close();
            process.WaitForExit(); Task.WaitAll(stdout, stderr);
            ct.ThrowIfCancellationRequested();
            // Never relay raw engine output: even error messages must not expose input secrets.
            if (process.ExitCode != 0) throw new ArchiveProblem("engine", "压缩引擎未成功完成，请检查源文件、目标空间和权限。");
            if (!File.Exists(encodedArchive)) throw new IOException("压缩引擎未生成输出。");
            emit(new() { Message = "正在校验生成的压缩包", Bytes = total });
            using var verifiedOutput = snapshot.OpenExistingTemporaryFile(encodedArchive);
            long expectedLength = 0, actualLength = 0;
            byte[]? expectedHash = null;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var created = new NativeArchive(enginePath, encodedArchive, r.Format == "zip"
                ? NativeArchive.Format.Zip : NativeArchive.Format.SevenZip, verifiedOutput, r.Password, null, ct))
            {
                if ((long)created.Count > expectedFiles.Count + (long)expectedDirectories.Count)
                    throw new ArchiveProblem("integrity", "生成包包含额外条目。");
                var files = new Dictionary<int, (long Length, byte[] Hash)>();
                for (int id = 0; id < created.Count; ++id)
                {
                    var item = created.GetItem(id);
                    string key = item.Key.TrimEnd('/');
                    SafeOutput.Normalize(key);
                    if (item.Link || !seen.Add(key)) throw new ArchiveProblem("integrity", "生成包出现链接或重复条目。");
                    if (item.Directory)
                    {
                        if (!expectedDirectories.Contains(key)) throw new ArchiveProblem("integrity", "生成包包含非预期目录。");
                        continue;
                    }
                    if (!expectedFiles.TryGetValue(key, out var expected) || item.Size != expected.Length)
                        throw new ArchiveProblem("integrity", "生成包条目与源快照不一致。");
                    files.Add(id, (expected.Length, expected.Hash));
                }
                unsafe void CheckBytes(nint data, int length)
                {
                    actualLength = checked(actualLength + length);
                    if (actualLength > expectedLength) throw new ArchiveProblem("integrity", "生成包的条目长度超出源快照。");
                    hash.AppendData(new ReadOnlySpan<byte>((void*)data, length));
                }
                created.Extract(files.Keys.ToArray(), id =>
                {
                    (expectedLength, expectedHash) = files[id];
                    actualLength = 0;
                }, CheckBytes, () =>
                {
                    if (actualLength != expectedLength || !hash.GetHashAndReset().SequenceEqual(expectedHash!))
                        throw new ArchiveProblem("integrity", "生成包内容校验失败，已停止提交。");
                });
            }
            if (expectedFiles.Keys.Any(k => !seen.Contains(k)) || expectedDirectories.Any(k => !seen.Contains(k)))
                throw new ArchiveProblem("integrity", "生成包缺少源快照中的条目。");
            ct.ThrowIfCancellationRequested();
            long archiveLength = verifiedOutput.Length;
            if (new DriveInfo(Path.GetPathRoot(target)!).AvailableFreeSpace < archiveLength)
                throw new ArchiveProblem("disk-full", "目标磁盘剩余空间不足，无法保存已校验的压缩包。");
            using var final = output.CreateTemporaryFile(tempArchive);
            recovery.TrackFile(tempArchive, final);
            verifiedOutput.Position = 0;
            int read;
            while ((read = verifiedOutput.Read(copyBuffer)) != 0)
            {
                ct.ThrowIfCancellationRequested();
                final.Write(copyBuffer, 0, read);
            }
            ct.ThrowIfCancellationRequested();
            output.CommitFile(final, tempArchive, target, false);
            return new() { Kind = "result", Success = true, Path = target, Completed = count, Bytes = archiveLength, Message = "压缩完成：" + Path.GetFileName(target) };
        }
        finally
        {
            try { foreach (var locked in snapshotFiles) locked.Dispose(); }
            finally { snapshot?.Dispose(); }
        }
    }
}
