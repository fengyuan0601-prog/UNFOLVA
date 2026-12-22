using System.ComponentModel;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace Ideorin.Archiver.Core;

/// <summary>Records only task-owned objects, before their payload is written.</summary>
public sealed class TaskRecovery : IDisposable
{
    internal sealed record Entry(string Path, string Identity, bool Directory, string? EncoderName);
    private readonly string id = Guid.NewGuid().ToString("N");
    private FileStream? journal;
    private string? journalRoot;
    private string? workspace;

    internal string Workspace
    {
        get
        {
            if (workspace != null) return workspace;
            string root = EnsureJournal();
            using var scope = new SafeOutput(root);
            var path = Path.Combine(root, "work-" + id);
            CreateDirectory(scope, path);
            return workspace = path;
        }
    }

    /// <param name="flush">False when a later flushed record of the same task will cover this one. A power loss in
    /// between can only leave an empty folder in the private work area.</param>
    internal void CreateDirectory(SafeOutput scope, string path, string? encoderName = null, bool flush = true) =>
        Append(new(path, scope.CreateRecoveryDirectory(path), true, encoderName), flush);

    internal long TrackFile(string path, FileStream stream) =>
        Append(new(path, SafeOutput.RecoveryIdentity(stream.SafeFileHandle), false, null));

    /// <summary>Identity recorded for a temporary name reserved before the file exists. The name carries 128 random
    /// bits, so a file found under it belongs to this task; recovery still refuses links and reparse points.</summary>
    internal const string PlannedIdentity = "planned";

    /// <summary>Reserves several temporary names with one durable journal write, before any of them is created.</summary>
    internal long PlanFiles(IReadOnlyCollection<string> paths)
    {
        EnsureJournal();
        long offset = journal!.Seek(0, SeekOrigin.End);
        var text = new StringBuilder();
        foreach (var path in paths) text.Append(JsonSerializer.Serialize(new Entry(path, PlannedIdentity, false, null), RecoveryContext.Default.Entry)).Append('\n');
        journal.Write(Encoding.UTF8.GetBytes(text.ToString()));
        journal.Flush(flushToDisk: true);
        return offset;
    }

    internal void MarkCommitted(long offset)
    {
        try
        {
            journal!.SetLength(offset);
            journal.Position = offset;
        }
        catch (IOException) { /* A stale temporary name cannot match the committed file. */ }
    }

    private long Append(Entry entry, bool flush = true)
    {
        EnsureJournal();
        long offset = journal!.Seek(0, SeekOrigin.End);
        journal!.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entry, RecoveryContext.Default.Entry) + "\n"));
        journal.Flush(flushToDisk: flush);
        return offset;
    }

    private string EnsureJournal()
    {
        if (journalRoot != null) return journalRoot;
        string root = OpenPrivateRoot(Path.GetTempPath());
        using var scope = SafeOutput.ExistingDirectory(root);
        journal = scope.OpenRecoveryLog(Path.Combine(root, id + ".jsonl"), true);
        return journalRoot = root;
    }

    internal static string OpenPrivateRoot(string temporaryRoot)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new IOException("无法确认临时文件工作区的所有者。");
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        string parent = Path.Combine(temporaryRoot, "Unfolva-Public-Recovery"), root = Path.Combine(parent, user.Value);
        using var guard = new SafeOutput(parent);
        var acl = new DirectorySecurity();
        acl.SetOwner(user);
        acl.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { user, system })
            acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        if (!Directory.Exists(root)) acl.CreateDirectory(root);
        using var pinned = SafeOutput.ExistingDirectory(root);
        var info = new DirectoryInfo(root);
        var owner = info.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
        if (!user.Equals(owner)) throw new UnauthorizedAccessException("临时文件工作区属于其他用户。");
        info.SetAccessControl(acl);
        return root;
    }

    /// <summary>Retries abandoned journals. An exclusive journal handle serves as the live task lease.</summary>
    public static int RecoverPending(string temporaryRoot)
    {
        int pending = 0;
        try
        {
            string root = OpenPrivateRoot(temporaryRoot);
            using var scope = SafeOutput.ExistingDirectory(root);
            foreach (var path in Directory.EnumerateFiles(root, "*.jsonl", SearchOption.TopDirectoryOnly))
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var task)) continue;
                try
                {
                    using var abandoned = scope.OpenRecoveryLog(path, false);
                    if (!Clean(abandoned, Path.Combine(root, "work-" + task.ToString("N")))) pending++;
                }
                catch (IOException ex) when (ex.InnerException is Win32Exception { NativeErrorCode: 2 or 3 or 32 or 33 }) { }
                catch (Exception ex) when (CleanupFailure(ex)) { pending++; }
            }
        }
        catch (Exception ex) when (CleanupFailure(ex)) { pending++; }
        return pending;
    }

    public void Dispose()
    {
        if (journal == null) return;
        using (journal)
        {
            try { _ = Clean(journal, Path.Combine(journalRoot!, "work-" + id)); }
            catch (Exception ex) when (CleanupFailure(ex)) { /* Keep the journal for a later retry. */ }
        }
    }

    private static bool Clean(FileStream log, string stage)
    {
        log.Position = 0;
        using var reader = new StreamReader(log, Encoding.UTF8, leaveOpen: true);
        var directories = new List<Entry>();
        bool complete = true;
        while (reader.ReadLine() is { } line)
        {
            try
            {
                if (JsonSerializer.Deserialize(line, RecoveryContext.Default.Entry) is not { } item || !IsTracked(item, stage))
                {
                    complete = false;
                    continue;
                }
                if (item.Directory) directories.Add(item);
                else SafeOutput.DeleteRecoveryPath(item.Path, item.Identity, false, null);
            }
            catch (Exception ex) when (CleanupFailure(ex)) { complete = false; }
        }
        foreach (var item in directories.AsEnumerable().Reverse())
        {
            try { SafeOutput.DeleteRecoveryPath(item.Path, item.Identity, true, item.EncoderName); }
            catch (Exception ex) when (CleanupFailure(ex)) { complete = false; }
        }
        if (complete) SafeOutput.MarkForDeletion(log.SafeFileHandle);
        return complete;
    }

    private static bool IsTracked(Entry item, string stage)
    {
        if (string.IsNullOrEmpty(item.Identity) || !Path.IsPathFullyQualified(item.Path)
            || Path.GetFullPath(item.Path) != item.Path) return false;
        bool insideStage = item.Path.Equals(stage, StringComparison.OrdinalIgnoreCase)
            || item.Path.StartsWith(stage + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        if (insideStage) return item.EncoderName == null ||
            (item.Directory && item.Path.Equals(Path.Combine(stage, "encoder"), StringComparison.OrdinalIgnoreCase)
                && item.EncoderName is "encoded.zip" or "encoded.7z");
        string name = Path.GetFileName(item.Path);
        return !item.Directory && item.EncoderName == null && name.StartsWith(".ideorin-", StringComparison.Ordinal)
            && name.EndsWith(".partial", StringComparison.Ordinal) && name.Length == 49
            && Guid.TryParseExact(name.AsSpan(9, 32), "N", out _);
    }

    private static bool CleanupFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArchiveProblem or JsonException or ArgumentException;
}

/// <summary>Journal records keep the reflection-based format; only the metadata is generated at build time.</summary>
[System.Text.Json.Serialization.JsonSerializable(typeof(TaskRecovery.Entry))]
internal sealed partial class RecoveryContext : System.Text.Json.Serialization.JsonSerializerContext;
