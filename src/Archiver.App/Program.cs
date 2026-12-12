// SPDX-License-Identifier: MIT
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using Ideorin.Archiver.Core;

namespace Ideorin.Archiver.App;

public static class Program
{
#if BROWSER_CANDIDATE
    internal static bool IsBrowserCandidate => true;
    internal const string AppTitle = "启匣 UNFOLVA · 浏览候选版";
#else
    internal static bool IsBrowserCandidate => false;
    internal const string AppTitle = "启匣 UNFOLVA 公开版";
#endif

    [STAThread]
    public static void Main()
    {
        // The installer and uninstaller manage the Windows 11 menu through these two switches; no window opens.
        string[] arguments = Environment.GetCommandLineArgs().Skip(1).ToArray();
        if (arguments is ["--enable-win11-menu"]) { Environment.Exit(Win11Menu.Enable()); return; }
        if (arguments is ["--remove-win11-menu"]) { Environment.Exit(Win11Menu.Remove()); return; }
        if (arguments is ["--win11-menu-state"]) { Environment.Exit(10 + (int)Win11Menu.Inspect()); return; }
        // Connect to a launching Explorer process before loading user settings
        // or constructing WPF controls. Explorer bounds its wait for the pipe.
        var startupCommand = MainWindow.ReadStartupCommandAsync(Environment.GetCommandLineArgs().Skip(1).ToArray());
        var application = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        application.DispatcherUnhandledException += (_, e) =>
        {
            // No exception message, stack trace, file paths or secrets are logged.
            try
            {
                AppStorage.RecordCrash(e.Exception.GetType().Name);
            }
            catch { }
        };
        var preferences = AppStorage.Load();
        // A decoded TAR kept for reuse belongs to one session of the application: drop it on start and on close.
        _ = Task.Run(() => { DecodedCache.Clear(WorkerClient.TemporaryRoot); TaskRecovery.RecoverPending(WorkerClient.TemporaryRoot); });
        application.Run(new MainWindow(preferences, startupCommand));
        DecodedCache.Clear(WorkerClient.TemporaryRoot);
    }
}

public sealed record Preferences
{
    public bool Light { get; init; }
    public bool ReduceMotion { get; init; }
    public bool RememberRecent { get; init; }
    public string[] Recent { get; init; } = [];
    public string OutputFolder { get; init; } = "";
    public int Conflict { get; init; }
    public long MaxGiB { get; init; } = 100;
    public int MaxEntries { get; init; } = 1_000_000;
}

public static class AppStorage
{
    private static SecurityIdentifier CurrentUser
    {
        get { using var identity = WindowsIdentity.GetCurrent(); return identity.User ?? throw new IOException("无法确认 Windows 用户，设置不会保存。"); }
    }
    // Every installation uses the per-user profile. A maintainer can redirect a
    // test run with UNFOLVA_PUBLIC_DATA_ROOT; the release never probes drive layouts.
    internal static string DataRoot
    {
        get
        {
            string? overrideRoot = Environment.GetEnvironmentVariable("UNFOLVA_PUBLIC_DATA_ROOT");
            if (!string.IsNullOrWhiteSpace(overrideRoot) && System.IO.Path.IsPathFullyQualified(overrideRoot))
                return System.IO.Path.GetFullPath(overrideRoot);
            return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Program.IsBrowserCandidate ? "UNFOLVA-BrowserCandidate" : "UNFOLVA-Public");
        }
    }
    public static string Path => System.IO.Path.Combine(DataRoot, "UserData", CurrentUser.Value);
    public static string? StorageStatus { get; private set; }
    private static SafeOutput OpenPrivateDirectory()
    {

        var user = CurrentUser;
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        string path = Path;
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        using var parentGuard = new SafeOutput(System.IO.Path.GetDirectoryName(path)!);
        if (!Directory.Exists(path)) security.CreateDirectory(path);
        // Never read the old, shared settings.json or adopt another user's directory.
        var safe = new SafeOutput(path);
        try
        {
            var directory = new DirectoryInfo(path);
            var owner = directory.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
            if (!user.Equals(owner) && !system.Equals(owner)) throw new UnauthorizedAccessException("设置目录属于其他用户，未读取或覆盖。");
            directory.SetAccessControl(security);
            return safe;
        }
        catch { safe.Dispose(); throw; }
    }
    public static Preferences Load()
    {
        try
        {
            return WithPreferencesLock((safe, file) => Read(safe, file));
        }
        catch { StorageStatus = "用户设置无法安全读取，当前使用默认设置。请检查设置目录权限。"; return new(); }
    }

    public static void Save(Preferences preferences) =>
        WithPreferencesLock((safe, file) => { Write(safe, file, preferences); return preferences; });

    public static Preferences Update(Func<Preferences, Preferences> change) =>
        WithPreferencesLock((safe, file) =>
        {
            var current = Read(safe, file);
            var updated = change(current);
            if (!ReferenceEquals(current, updated)) Write(safe, file, updated);
            return updated.RememberRecent ? updated : updated with { Recent = [] };
        });

    public static Preferences RememberArchive(string path) =>
        Update(current => current.RememberRecent
            ? current with { Recent = new[] { path }.Concat(current.Recent).Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToArray() }
            : current);

    private static Preferences WithPreferencesLock(Func<SafeOutput, string, Preferences> action)
    {
        using var mutex = new Mutex(false, (Program.IsBrowserCandidate ? @"Local\UNFOLVA-BrowserCandidate-Preferences-" : @"Local\UNFOLVA-Public-Preferences-") + CurrentUser.Value);
        bool acquired;
        try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(3)); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired) throw new IOException("另一个启匣窗口正在保存设置，请稍后重试。");
        try
        {
            using var safe = OpenPrivateDirectory();
            var value = action(safe, System.IO.Path.Combine(Path, "settings.json"));
            StorageStatus = null;
            return value;
        }
        finally { mutex.ReleaseMutex(); }
    }

    private static Preferences Read(SafeOutput safe, string file)
    {
        if (!File.Exists(file)) return new();
        using var stream = safe.OpenSourceFile(file);
        if (stream.Length > 1024 * 1024) throw new IOException("设置文件过大。");
        var p = JsonSerializer.Deserialize<Preferences>(stream) ?? new();
        return p with
        {
            Recent = p.RememberRecent ? (p.Recent ?? []).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToArray() : [],
            OutputFolder = p.OutputFolder ?? "",
            Conflict = Math.Clamp(p.Conflict, 0, 2), MaxGiB = Math.Clamp(p.MaxGiB, 1, 1_000_000), MaxEntries = Math.Clamp(p.MaxEntries, 1, 10_000_000)
        };
    }

    private static void Write(SafeOutput safe, string file, Preferences p)
    {
        string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var stream = safe.CreateTemporaryFile(temp);
            JsonSerializer.Serialize(stream, p.RememberRecent ? p : p with { Recent = [] });
            safe.CommitFile(stream, temp, file, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    public static void RecordCrash(string exceptionType)
    {
        using var safe = OpenPrivateDirectory();
        string path = System.IO.Path.Combine(Path, "crash-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N") + ".log");
        using var stream = safe.CreateTemporaryFile(path);
        using var writer = new StreamWriter(stream);
        writer.WriteLine(DateTimeOffset.Now.ToString("O") + " " + exceptionType);
    }
}
