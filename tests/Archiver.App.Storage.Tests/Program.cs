using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Ideorin.Archiver.App;
using Ideorin.Archiver.Core;

using var identity = WindowsIdentity.GetCurrent();
string sid = identity.User!.Value;
string path = AppStorage.Path;
if (!path.Equals(@"E:\CHATGPT\Ideorin.Archiver\UserData\" + sid, StringComparison.OrdinalIgnoreCase)) throw new Exception("Unexpected settings scope.");
string settings = Path.Combine(path, "settings.json");
byte[]? original = File.Exists(settings) ? File.ReadAllBytes(settings) : null;
try
{
    AppStorage.Save(new Preferences { Light = true, MaxGiB = 104, RememberRecent = false, Recent = [@"E:\PRIVATE-PATH-SHOULD-NOT-BE-SAVED"] });
    var loaded = AppStorage.Load();
    if (!loaded.Light || loaded.MaxGiB != 104 || loaded.Recent.Length != 0 || AppStorage.StorageStatus != null) throw new Exception("Preference roundtrip failed.");
    string content = File.ReadAllText(settings);
    if (content.Contains("PRIVATE-PATH") || content.Contains("Password", StringComparison.OrdinalIgnoreCase)) throw new Exception("Unwanted secret/history data persisted.");
    AppStorage.Update(current => current with { RememberRecent = true });
    var olderWindow = AppStorage.RememberArchive(@"E:\old-archive.zip");
    if (!olderWindow.RememberRecent || olderWindow.Recent.Length != 1) throw new Exception("History was not initially enabled.");
    AppStorage.Update(current => current with { RememberRecent = false, Recent = [] });
    var latest = AppStorage.RememberArchive(@"E:\DO-NOT-RESTORE.zip");
    if (latest.RememberRecent || latest.Recent.Length != 0 ||
        File.ReadAllText(settings).Contains("DO-NOT-RESTORE") ||
        AppStorage.Load().Recent.Length != 0)
        throw new Exception("A stale window restored history after it was disabled.");
    var acl = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
    var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
    if (!acl.AreAccessRulesProtected || rules.Length != 2 || rules.Any(r => r.IsInherited || r.AccessControlType != AccessControlType.Allow || r.IdentityReference.Value != sid && r.IdentityReference.Value != "S-1-5-18")) throw new Exception("Unexpected settings ACL.");
    Console.WriteLine(JsonSerializer.Serialize(new { passed = true, scopedBySid = true, aclProtected = true, accessIdentities = new[] { "current-user", "SYSTEM" }, roundTrip = true, disabledRecentNotPersisted = true, staleWindowDoesNotRestoreRecent = true, noPasswordField = true, recordedAt = DateTimeOffset.Now }));
}
finally
{
    if (original == null) { if (File.Exists(settings)) File.Delete(settings); }
    else
    {
        using var safe = new SafeOutput(path);
        string temp = Path.Combine(path, Guid.NewGuid().ToString("N") + ".tmp");
        using var stream = safe.CreateTemporaryFile(temp); stream.Write(original); stream.Flush(true); safe.CommitFile(stream, temp, settings, true);
    }
}
