// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Ideorin.Archiver.Core;

namespace Ideorin.Archiver.App;

public sealed record IntegrationState(bool MenuOwned, bool OpenWithOwned, string[] Extensions);

/// <summary>User-selected integration only. Never writes extension defaults or UserChoice.</summary>
public static class IntegrationManager
{
    public static readonly string[] Extensions = ArchiveFormats.Extensions;
    private const string Clsid = "{9CA1CB78-282D-4E44-A06B-4CD96342D6EA}";
    private const string AppKey = @"Software\Classes\Applications\Ideorin.Archiver.exe";
    private const string ComKey = @"Software\Classes\CLSID\" + Clsid;
    private const string Capabilities = @"Software\IDEORIN\Unfolva\Capabilities";
    private const string ProgIdKey = @"Software\Classes\Unfolva.Archive";
    public const string RegisteredName = "启匣 UNFOLVA";
    public static string DefaultAppsSettingsUri() => "ms-settings:defaultapps?registeredAppUser=" + Uri.EscapeDataString(RegisteredName);
    private static readonly string[] MenuKeys = [@"Software\Classes\*\shell\Unfolva", @"Software\Classes\Directory\shell\Unfolva"];
    private static string InstallPath => Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar);
    private static string Exe => Path.Combine(InstallPath, "Ideorin.Archiver.exe");
    private static string Dll => Path.Combine(InstallPath, "Unfolva.Shell.dll");
    private static RegistryKey Hive() => RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
    private static bool EqualPath(string? a, string b)
    {
        try { return a != null && Path.GetFullPath(a).TrimEnd('\\').Equals(Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase); } catch { return false; }
    }
    private static bool Owned(RegistryKey hive, string path, string? legacyValue = null)
    {
        using var key = hive.OpenSubKey(path); if (key == null) return false;
        string? owner = key.GetValue("UnfolvaOwner") as string;
        if (owner != null) return EqualPath(owner, InstallPath);
        if (path == AppKey || path == ProgIdKey)
        {
            using var command = key.OpenSubKey(@"shell\open\command");
            return string.Equals(command?.GetValue("") as string, $"\"{Exe}\" \"%1\"", StringComparison.OrdinalIgnoreCase);
        }
        if (path == ComKey)
        {
            using var server = key.OpenSubKey("InprocServer32"); return EqualPath(server?.GetValue("") as string, Dll);
        }
        return legacyValue != null && EqualPath(key.GetValue(legacyValue) as string, Path.Combine(InstallPath, "unfolva.ico"));
    }
    private static void EnsureAvailable(RegistryKey hive, string path, string? legacyValue = null)
    {
        using var key = hive.OpenSubKey(path);
        if (key != null && !Owned(hive, path, legacyValue)) throw new InvalidOperationException("这些 Windows 入口属于另一安装目录。请先在原安装中关闭集成或卸载，再从当前目录启用。已有入口已保留。");
    }
    public static IntegrationState Inspect()
    {
        using var hive = Hive(); bool menu = Owned(hive, ComKey) || MenuKeys.Any(k => Owned(hive, k, "Icon")); bool open = Owned(hive, AppKey) || Owned(hive, Capabilities) || Owned(hive, ProgIdKey);
        using var supported = open ? hive.OpenSubKey(AppKey + @"\SupportedTypes") : null;
        return new(menu, open, supported?.GetValueNames().Where(Extensions.Contains).ToArray() ?? Extensions.Where(e => e is not (".001" or ".r00")).ToArray());
    }
    public static async Task Apply(bool menu, bool openWith, string[] selected)
    {
        bool hideDuplicate = menu && await IdentityIntegration.HasHealthyPersonalMenu();
        selected = selected.Intersect(Extensions, StringComparer.OrdinalIgnoreCase).ToArray();
        if (menu && !File.Exists(Dll)) throw new InvalidOperationException("当前目录缺少 Unfolva.Shell.dll，无法启用右键菜单。请保留完整发行目录后重试。");
        using var hive = Hive();
        // Validate the entire requested write set before changing any owner.
        if (menu) { EnsureAvailable(hive, ComKey); foreach (var key in MenuKeys) EnsureAvailable(hive, key, "Icon"); }
        if (openWith)
        {
            EnsureAvailable(hive, AppKey); EnsureAvailable(hive, Capabilities); EnsureAvailable(hive, ProgIdKey);
            using var registered = hive.OpenSubKey(@"Software\RegisteredApplications");
            foreach (string name in new[] { RegisteredName, "UNFOLVA" })
                if (registered?.GetValue(name) is string value && !string.Equals(value, Capabilities, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("默认应用候选名称已被另一程序占用。原有注册保留，请先检查其他安装。");
        }
        if (menu)
        {
            using (var key = hive.CreateSubKey(ComKey)) { key.SetValue("", "Unfolva Explorer Command"); key.SetValue("UnfolvaOwner", InstallPath); }
            using (var key = hive.CreateSubKey(ComKey + @"\InprocServer32")) { key.SetValue("", Dll); key.SetValue("ThreadingModel", "Apartment"); }
            foreach (var path in MenuKeys)
            {
                using var key = hive.CreateSubKey(path); key.SetValue("MUIVerb", "启匣 UNFOLVA"); key.SetValue("ExplorerCommandHandler", Clsid); key.SetValue("Icon", Path.Combine(InstallPath, "unfolva.ico")); key.SetValue("SubCommands", ""); key.SetValue("UnfolvaOwner", InstallPath);
                if (hideDuplicate) key.SetValue("LegacyDisable", ""); else key.DeleteValue("LegacyDisable", false);
            }
        }
        else
        {
            foreach (var key in MenuKeys) if (Owned(hive, key, "Icon")) hive.DeleteSubKeyTree(key, false);
            if (Owned(hive, ComKey)) hive.DeleteSubKeyTree(ComKey, false);
        }
        if (openWith)
        {
            using (var key = hive.CreateSubKey(AppKey)) { key.SetValue("FriendlyAppName", "启匣 UNFOLVA"); key.SetValue("UnfolvaOwner", InstallPath); }
            using (var key = hive.CreateSubKey(AppKey + @"\shell\open\command")) key.SetValue("", $"\"{Exe}\" \"%1\"");
            using (var key = hive.CreateSubKey(AppKey + @"\SupportedTypes"))
            {
                foreach (var ext in key.GetValueNames().Where(x => !selected.Contains(x, StringComparer.OrdinalIgnoreCase))) key.DeleteValue(ext, false);
                foreach (var ext in selected) key.SetValue(ext, "");
            }
            using (var key = hive.CreateSubKey(ProgIdKey)) { key.SetValue("", "启匣压缩包"); key.SetValue("UnfolvaOwner", InstallPath); }
            using (var key = hive.CreateSubKey(ProgIdKey + @"\shell\open\command")) key.SetValue("", $"\"{Exe}\" \"%1\"");
            using (var key = hive.CreateSubKey(ProgIdKey + @"\DefaultIcon")) key.SetValue("", Path.Combine(InstallPath, "unfolva.ico"));
            using (var key = hive.CreateSubKey(ProgIdKey + @"\Application")) { key.SetValue("ApplicationName", RegisteredName); key.SetValue("ApplicationDescription", "本地压缩与解压工具"); key.SetValue("ApplicationIcon", Path.Combine(InstallPath, "unfolva.ico")); }
            using (var key = hive.CreateSubKey(Capabilities)) { key.SetValue("ApplicationName", "启匣 UNFOLVA"); key.SetValue("ApplicationDescription", "本地压缩与解压工具"); key.SetValue("ApplicationIcon", Path.Combine(InstallPath, "unfolva.ico")); key.SetValue("UnfolvaOwner", InstallPath); }
            using (var key = hive.CreateSubKey(Capabilities + @"\FileAssociations"))
            {
                foreach (var ext in key.GetValueNames().Where(x => !selected.Contains(x, StringComparer.OrdinalIgnoreCase))) key.DeleteValue(ext, false);
                foreach (var ext in selected) key.SetValue(ext, "Unfolva.Archive");
            }
            foreach (var ext in Extensions)
            {
                string path = @"Software\Classes\" + ext + @"\OpenWithProgids";
                if (selected.Contains(ext, StringComparer.OrdinalIgnoreCase)) { using var key = hive.CreateSubKey(path); key.SetValue("Unfolva.Archive", ""); }
                else { using var key = hive.OpenSubKey(path, true); key?.DeleteValue("Unfolva.Archive", false); }
            }
            using (var key = hive.CreateSubKey(@"Software\RegisteredApplications"))
            {
                key.SetValue(RegisteredName, Capabilities);
                if (string.Equals(key.GetValue("UNFOLVA") as string, Capabilities, StringComparison.OrdinalIgnoreCase)) key.DeleteValue("UNFOLVA", false);
            }
        }
        else
        {
            if (Owned(hive, ProgIdKey)) foreach (var ext in Extensions)
            {
                using var key = hive.OpenSubKey(@"Software\Classes\" + ext + @"\OpenWithProgids", true);
                key?.DeleteValue("Unfolva.Archive", false);
            }
            if (Owned(hive, AppKey)) hive.DeleteSubKeyTree(AppKey, false);
            if (Owned(hive, ProgIdKey)) hive.DeleteSubKeyTree(ProgIdKey, false);
            if (Owned(hive, Capabilities))
            {
                using var registered = hive.OpenSubKey(@"Software\RegisteredApplications", true);
                foreach (string name in new[] { RegisteredName, "UNFOLVA" })
                    if (string.Equals(registered?.GetValue(name) as string, Capabilities, StringComparison.OrdinalIgnoreCase)) registered!.DeleteValue(name, false);
                hive.DeleteSubKeyTree(Capabilities, false);
            }
        }
        SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);
    }
    [DllImport("shell32.dll")] private static extern void SHChangeNotify(uint eventId, uint flags, IntPtr item1, IntPtr item2);
}
