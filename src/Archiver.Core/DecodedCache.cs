using System.Security.Cryptography;
using System.Text;

namespace Ideorin.Archiver.Core;

/// <summary>Keeps the most recent decoded outer layer (a TAR, or a single GZip file) so that browsing and extracting the
/// same compressed archive decode it once. The entry lives in the current user's private recovery directory and is
/// named by a hash of the source path and its file identity, size and times, so any change to the source misses.
/// One entry of at most 4 GiB is kept, for at most two hours; the application also clears it when it starts and closes.
/// Integrity tests never read the cache: they always decode the source again.</summary>
public static class DecodedCache
{
    internal const long MaxBytes = 4L << 30;
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(2);
    private const string Suffix = ".decoded";

    internal static string Folder(string temporaryRoot)
    {
        string folder = Path.Combine(TaskRecovery.OpenPrivateRoot(temporaryRoot), "decoded");
        using var scope = new SafeOutput(folder);
        return scope.Root;
    }

    internal static string Name(string codec, string source, FileStream input)
    {
        string identity = codec + "\0" + Path.GetFullPath(source).ToUpperInvariant() + "\0" + SafeOutput.SourceStamp(input);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)), 0, 16).ToLowerInvariant() + Suffix;
    }

    /// <summary>Opens the entry for reading, or returns null when there is none or it has expired.</summary>
    internal static FileStream? TryOpen(string folder, string name)
    {
        try
        {
            using var scope = SafeOutput.ExistingDirectory(folder);
            var cached = scope.OpenSharedFile(Path.Combine(scope.Root, name));
            if (DateTime.UtcNow - File.GetCreationTimeUtc(cached.SafeFileHandle) <= Lifetime) return cached;
            cached.Dispose();
        }
        catch (Exception ex) when (Ignorable(ex)) { }
        return null;
    }

    /// <summary>Gives a decoded file, created in the cache folder under a recovery-tracked temporary name, its cache
    /// name. The handle stays open, so the file cannot change while the task uses it. Older entries are removed.</summary>
    internal static bool Keep(FileStream decoded, string folder, string name)
    {
        try { SafeOutput.CommitGroupFile(decoded, Path.Combine(folder, name), overwrite: true); }
        catch (Exception ex) when (Ignorable(ex)) { return false; }
        Prune(folder, name);
        return true;
    }

    /// <summary>Removes every cache entry. Never throws: a missed entry only costs disk space until the next clean.</summary>
    public static void Clear(string temporaryRoot)
    {
        try { Prune(Folder(temporaryRoot), null); }
        catch (Exception ex) when (Ignorable(ex)) { }
    }

    private static void Prune(string folder, string? keep)
    {
        try
        {
            using var scope = SafeOutput.ExistingDirectory(folder);
            foreach (var path in Directory.EnumerateFiles(scope.Root, "*" + Suffix, SearchOption.TopDirectoryOnly))
            {
                // Files still being decoded keep their temporary names and belong to running tasks.
                if (Path.GetFileName(path).Equals(keep, StringComparison.OrdinalIgnoreCase)) continue;
                try { scope.DeleteSharedFile(path); } catch (Exception ex) when (Ignorable(ex)) { }
            }
        }
        catch (Exception ex) when (Ignorable(ex)) { }
    }

    private static bool Ignorable(Exception ex) => ex is IOException or UnauthorizedAccessException or ArchiveProblem;
}
