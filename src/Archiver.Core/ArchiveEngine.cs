using System.Diagnostics;
using System.Text;
using System.Security.Cryptography;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace Ideorin.Archiver.Core;

public sealed class ArchiveEngine(string enginePath, Action<Exception>? diagnostic = null)
{
    private sealed class InlineProgress(Action<ProgressReport> report) : IProgress<ProgressReport>
    { public void Report(ProgressReport value) => report(value); }

    public WorkerEvent Execute(ArchiveRequest request, Action<WorkerEvent> emit, CancellationToken ct)
    {
        int completed = 0, skipped = 0; long bytes = 0;
        string? currentEntry = null;
        WorkerEvent Failure(string code, string message) => Failed(code, message, completed, skipped, bytes) with { FailedEntry = currentEntry };
        try
        {
            using var recovery = new TaskRecovery();
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            if (request.MaxBytes <= 0 || request.MaxEntries <= 0) throw new ArchiveProblem("limit", "安全限额必须大于零。");
            if (request.Operation == "create") return Create(request, emit, ct, recovery);
            var path = VolumeSet.Resolve(request.Archive);
            long current = 0, lastReport = 0;
            var progress = new InlineProgress(p =>
            {
                ct.ThrowIfCancellationRequested();
                current = p.BytesTransferred;
                if (checked(bytes + current) > request.MaxBytes) throw new ArchiveProblem("limit", "实际解压数据已达到本次任务的安全限额。");
                long now = Environment.TickCount64;
                if (now - lastReport > 120)
                {
                    lastReport = now;
                    emit(new() { Message = p.EntryPath, Bytes = bytes + current, Completed = completed, Skipped = skipped });
                }
            });
            var options = new ReaderOptions { Password = request.Password, Progress = progress, LeaveStreamOpen = true,
                ArchiveEncoding = new ArchiveEncoding { Default = Encoding.GetEncoding(request.CodePage ?? 437) } };
            using var source = ArchiveSource.Open(path, request.MaxBytes, request.MaxEntries, enginePath, emit, ct, recovery);
            using var archive = source.SingleFile != null ? null : source.OpenArchive(options, request.CodePage == null, ct);
            string? stamp = request.Operation == "list" || request.ExpectedArchiveStamp != null ? source.GetStamp() : null;
            if (request.ExpectedArchiveStamp != null && !string.Equals(stamp, request.ExpectedArchiveStamp, StringComparison.Ordinal))
                throw new ArchiveProblem("archive-changed", "压缩包或分卷自浏览后已更改。请重新打开压缩包，核对内容后重试。");
            if (source.RequiresTar && archive?.Type != ArchiveType.Tar)
                throw new ArchiveProblem("format", "外层内容不是 TAR；独立 BZip2、XZ、Zstandard 尚未接入。");
            if (archive != null && archive.Type is not (ArchiveType.Zip or ArchiveType.SevenZip or ArchiveType.Rar or ArchiveType.Tar))
                throw new ArchiveProblem("format", "此版本支持 ZIP、7z、RAR、TAR、GZip 与已列明的压缩 TAR。");
            IEnumerable<IEntry> inputEntries = source.SingleFile is { } single ? [single] : archive!.Entries;
            bool tar = archive?.Type == ArchiveType.Tar;
            bool IsRoot(ArchiveItem entry) => tar && entry.Directory && !entry.Link && entry.Key is "." or "./";
            var entries = new List<ArchiveItem>();
            long declared = 0;
            foreach (var entry in inputEntries)
            {
                ct.ThrowIfCancellationRequested();
                if (entries.Count >= request.MaxEntries) throw new ArchiveProblem("limit", "压缩包条目数已达到本次安全限额。");
                entries.Add(new(entries.Count, EntryKey(entry, tar), entry.Size, entry.CompressedSize,
                    entry.IsDirectory, entry.IsEncrypted, entry.LastModifiedTime, IsLink(entry)));
                declared = checked(declared + Math.Max(0, entry.Size));
            }
            if (source.TarEntries is { } expectedEntries && entries.Count != expectedEntries)
                throw new ArchiveProblem("integrity", "TAR 元数据与实际条目边界不一致。");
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
            if (selected != null && (selected.Count == 0 || selected.Any(i => i < 0 || i >= entries.Count || IsRoot(entries[i]))))
                throw new ArchiveProblem("selection", "请选择压缩包中的有效条目。");
            // Independent entries can be read without processing unrelated files.
            // For solid archives and 7z's sequential reader retain the conservative
            // whole-archive bound: reaching a selection can consume earlier data.
            long declaredForOperation = selected != null && archive?.IsSolid != true && archive?.Type != ArchiveType.SevenZip
                ? entries.Where(e => selected.Contains(e.Id)).Aggregate(0L, (sum, e) => checked(sum + Math.Max(0, e.Size)))
                : declared;
            if (declaredForOperation > request.MaxBytes) throw new ArchiveProblem("limit", "声明的解压体积超过本次安全限额，可在解压对话框调整。");
            // The 7z reader yields directories first, then streams files in database order.
            // Keep the original archive IDs when mapping the streaming order back to the selection.
            var orderedEntries = archive?.Type == ArchiveType.SevenZip && entries.Any(e => e.Directory)
                ? entries.Where(e => e.Directory).Concat(entries.Where(e => !e.Directory)).ToList()
                : entries;
            int expectedCount = selected == null ? entries.Count : orderedEntries.FindLastIndex(e => selected.Contains(e.Id)) + 1;
            // Validate all selected names before creating or replacing any output.
            foreach (var e in entries.Where(e => !IsRoot(e) && (selected == null || selected.Contains(e.Id))))
            {
                currentEntry = e.Key;
                SafeOutput.Normalize(e.Key);
                if (e.Link) throw new ArchiveProblem("unsafe-link", "压缩包包含链接条目，普通解压不创建链接：" + e.Key);
            }
            currentEntry = null;
            byte[]? zoneIdentifier = testing ? null : source.GetZoneIdentifier();
            using var output = new SafeOutput(root);
            // Patched RAR archive entry streams concatenate bounded ciphertext before
            // decryption. Solid RAR entries must still be consumed in archive order.
            bool consumeUnselected = archive?.Type == ArchiveType.Rar && archive.IsSolid;
            using var reader = archive != null && ((archive.IsSolid && archive.Type != ArchiveType.Rar) || archive.Type == ArchiveType.SevenZip) ? archive.ExtractAllEntries() : null;
            using var registration = ct.Register(() => reader?.Cancel());
            int id = -1;
            try
            {
                var operations = source.SingleFile != null ? source.SingleOperation(progress, ct) : Operations(archive!, reader, progress);
                foreach (var operation in operations.Take(selected == null ? expectedCount + 1 : expectedCount))
                {
                    id++; ct.ThrowIfCancellationRequested();
                    if (id >= expectedCount)
                        throw new ArchiveProblem("integrity", "压缩包目录与实际条目不一致。");
                    var expected = orderedEntries[id];
                    var e = operation.Entry;
                    string key = EntryKey(e, tar);
                    currentEntry = key;
                    if (key != expected.Key || e.IsDirectory != expected.Directory || e.Size != expected.Size)
                        throw new ArchiveProblem("integrity", "压缩包目录与实际条目不一致。");
                    if (IsRoot(expected)) { currentEntry = null; continue; }
                    if (selected != null && !selected.Contains(expected.Id))
                    {
                        if (consumeUnselected && !e.IsDirectory)
                        {
                            current = 0; operation.Write(Stream.Null); bytes = checked(bytes + current);
                        }
                        currentEntry = null;
                        continue;
                    }
                    string target = output.Resolve(key);
                    if (IsLink(e)) throw new ArchiveProblem("unsafe-link", "拒绝提取链接条目。");
                    if (e.IsDirectory) { if (!testing) output.PinDirectory(target); completed++; currentEntry = null; continue; }
                    if (testing)
                    {
                        current = 0; operation.Write(Stream.Null); ct.ThrowIfCancellationRequested();
                        if (e.Size >= 0 && current != e.Size) throw new ArchiveProblem("integrity", "解压长度校验失败。");
                        bytes = checked(bytes + current); completed++;
                        emit(new() { Message = e.Key ?? "", Bytes = bytes, Completed = completed }); currentEntry = null; continue;
                    }
                    output.PinDirectory(Path.GetDirectoryName(target)!);
                    bool exists = File.Exists(target) || Directory.Exists(target);
                    if (exists)
                    {
                        SafeOutput.RejectReparse(target);
                        if (request.Conflict == ConflictPolicy.Skip)
                        {
                            if (consumeUnselected) { current = 0; operation.Write(Stream.Null); bytes = checked(bytes + current); }
                            skipped++; currentEntry = null; continue;
                        }
                        if (request.Conflict == ConflictPolicy.Rename) target = SafeOutput.Rename(target);
                        else if (Directory.Exists(target)) throw new IOException("同名目录不能被文件覆盖。");
                    }
                    string temp = Path.Combine(Path.GetDirectoryName(target)!, ".ideorin-" + Guid.NewGuid().ToString("N") + ".partial");
                    current = 0;
                    {
                        if (new DriveInfo(Path.GetPathRoot(target)!).AvailableFreeSpace < Math.Max(1_048_576, e.Size))
                            throw new ArchiveProblem("disk-full", "目标磁盘剩余空间不足。");
                        using var tempStream = output.CreateTemporaryFile(temp);
                        long recoveryOffset = recovery.TrackFile(temp, tempStream);
                        operation.Write(tempStream);
                        tempStream.Flush();
                        ct.ThrowIfCancellationRequested();
                        if (e.Size >= 0 && tempStream.Length != e.Size) throw new ArchiveProblem("integrity", "解压长度校验失败。");
                        bytes = checked(bytes + current);
                        if (zoneIdentifier != null) output.WriteZoneIdentifier(temp, zoneIdentifier);
                        if (File.Exists(target)) SafeOutput.RejectReparse(target);
                        // Rename is on the same volume. Existing hard links are replaced, never written through.
                        output.CommitFile(tempStream, temp, target, request.Conflict == ConflictPolicy.Overwrite, e.LastModifiedTime);
                        recovery.MarkCommitted(recoveryOffset);
                        completed++;
                        emit(new() { Message = e.Key ?? "", Bytes = bytes, Completed = completed, Skipped = skipped, Path = testing ? null : target });
                        currentEntry = null;
                    }
                }
                if (id + 1 != expectedCount)
                    throw new ArchiveProblem("integrity", "压缩包提前结束，缺少目录中的条目。");
            }
            finally
            {
                if (ct.IsCancellationRequested) reader?.Cancel();
            }
            return new() { Kind = "result", Success = true, Path = testing ? path : root, Bytes = bytes, Completed = completed, Skipped = skipped,
                Message = $"{(testing ? "校验完成" : "解压完成")}：{completed:N0} 个条目，跳过 {skipped:N0} 个" };
        }
        catch (OperationCanceledException) { return Failure("cancelled", $"已取消；已完成 {completed} 个条目，保留已完成文件。"); }
        catch (Exception) when (ct.IsCancellationRequested) { return Failure("cancelled", $"已取消；已完成 {completed} 个条目，保留已完成文件。"); }
        catch (ArchiveProblem ex) { return Failure(ex.Code, ex.Message); }
        catch (DictionarySizeLimitException)
        {
            return Failure("memory-limit", "压缩包请求的解码字典超过安全内存上限。请使用较小字典重新创建压缩包，再重试。");
        }
        catch (SharpCompress.Common.CryptographicException ex) when (ex.Message.Contains("password", StringComparison.OrdinalIgnoreCase))
        {
            return Failure("password", "压缩包需要密码，或当前密码无法解密。");
        }
        catch (InvalidFormatException ex) when (ex.Message.Equals("bad password", StringComparison.OrdinalIgnoreCase))
        {
            return Failure("password", "当前密码无法解密压缩包。");
        }
        catch (IncompleteArchiveException)
        {
            return Failure("volume", "压缩包不完整，请检查分卷是否齐全。");
        }
        catch (UnauthorizedAccessException) { return Failure("access", "没有读取源文件或写入目标目录的权限。"); }
        catch (EndOfStreamException) { return Failure("format", "压缩包提前结束，请检查文件和分卷是否完整。"); }
        catch (Exception ex) when (ex is SharpCompressException or InvalidDataException)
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
    private static IEnumerable<(IEntry Entry, Action<Stream> Write)> Operations(IArchive archive, IReader? reader, IProgress<ProgressReport> progress)
    {
        var options = new ExtractionOptions { CheckCrc = true, Overwrite = false, BufferSize = 131072 };
        if (reader != null)
        {
            while (reader.MoveToNextEntry()) yield return (reader.Entry, stream => reader.WriteEntryTo(stream, options));
        }
        else
        {
            foreach (var entry in archive.Entries)
                yield return (entry, stream => entry.WriteTo(stream, options, progress));
        }
    }
    private static string EntryKey(IEntry entry, bool tar)
    {
        string key = (entry.Key ?? "").Replace('\\', '/');
        if (!tar) return key;
        int start = 0;
        while (key.Length - start > 2 && key.AsSpan(start).StartsWith("./", StringComparison.Ordinal)) start += 2;
        return key[start..];
    }

    private static bool IsLink(IEntry e)
    {
        if (e is SharpCompress.Common.Rar.RarEntry rar && rar.IsRedir) return true;
        if (e.LinkTarget != null) return true;
        try { return (e.Attrib.GetValueOrDefault() & 0x400) != 0 || ((e.Attrib.GetValueOrDefault() >> 16) & 0xf000) == 0xa000; }
        catch (NotImplementedException) { return false; }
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
            long expectedLength = 0;
            var verificationProgress = new InlineProgress(p => {
                ct.ThrowIfCancellationRequested();
                if (p.BytesTransferred > expectedLength) throw new ArchiveProblem("integrity", "生成包的条目长度超出源快照。");
            });
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var created = ArchiveFactory.OpenArchive(verifiedOutput, new ReaderOptions { Password = r.Password, LeaveStreamOpen = true, Progress = verificationProgress }))
            using (var createdReader = created.Type == ArchiveType.SevenZip ? created.ExtractAllEntries() : null)
            using (var verificationCancel = ct.Register(() => createdReader?.Cancel()))
            {
                foreach (var item in Operations(created, createdReader, verificationProgress))
                {
                    ct.ThrowIfCancellationRequested();
                    string key = (item.Entry.Key ?? "").Replace('\\', '/').TrimEnd('/');
                    SafeOutput.Normalize(key);
                    if (IsLink(item.Entry) || !seen.Add(key)) throw new ArchiveProblem("integrity", "生成包出现链接或重复条目。");
                    if (item.Entry.IsDirectory)
                    {
                        if (!expectedDirectories.Contains(key)) throw new ArchiveProblem("integrity", "生成包包含非预期目录。");
                        continue;
                    }
                    if (!expectedFiles.TryGetValue(key, out var expected) || item.Entry.Size != expected.Length)
                        throw new ArchiveProblem("integrity", "生成包条目与源快照不一致。");
                    expectedLength = expected.Length;
                    using var hash = SHA256.Create();
                    using var sink = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write, leaveOpen: true);
                    item.Write(sink); sink.FlushFinalBlock();
                    if (!hash.Hash!.SequenceEqual(expected.Hash)) throw new ArchiveProblem("integrity", "生成包内容校验失败，已停止提交。");
                }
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
