// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace Ideorin.Archiver.App;

public enum Win11MenuState { Unsupported, Missing, Enabled, OtherFolder }

/// <summary>
/// The Windows 11 top-level context menu. Windows shows a packaged Explorer command there only for
/// an application with package identity, so the program folder is bound to a sparse identity package
/// (integration\Unfolva.Public.Identity.msix) that contains nothing but its manifest. The package is
/// unsigned; Windows registers an unsigned package only for an administrator, so enabling asks for
/// administrator approval once. Removing it needs no approval.
/// </summary>
public static class Win11Menu
{
    private const string PackageName = "IDEORIN.Unfolva.ShellPublic";
    private const string PackageFamily = PackageName + "_ahnjcaxym174c";
    // installer/identity/AppxManifest.xml built by scripts/build-identity.ps1 (reproducible).
    // The build fails if the packaged file does not match this value.
    public const string PackageSha256 = "8B6E1E276B78113509961D09D1487876281683BC81FEBA091CA632608BFB5615";
    private static string InstallPath => Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar);
    private static string PowerShell => Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
    public static bool Supported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);

    public static Win11MenuState Inspect()
    {
        if (!Supported) return Win11MenuState.Unsupported;
        try
        {
            string? package = FindPackage();
            if (package == null) return Win11MenuState.Missing;
            return EqualPath(ExternalPath(package), InstallPath) ? Win11MenuState.Enabled : Win11MenuState.OtherFolder;
        }
        catch { return Win11MenuState.Missing; }
    }

    /// <summary>Asks Windows for administrator approval and registers the identity package. Returns an exit code; 0 means enabled.</summary>
    public static int Enable()
    {
        if (!Supported) return 2;
        string package = Path.Combine(InstallPath, "integration", "Unfolva.Public.Identity.msix");
        if (!File.Exists(package)) return 4;
        var state = Inspect();
        if (state == Win11MenuState.Enabled) return 0;
        if (state == Win11MenuState.OtherFolder) return 6;
        using var identity = WindowsIdentity.GetCurrent();
        // The elevated command copies the package into a new folder under the Windows temporary folder (files there
        // belong to the administrator, so the user's processes cannot swap them), checks its hash, and registers that copy.
        // It refuses to run for a different account than the one that asked.
        string script = $@"$ErrorActionPreference='Stop'
try {{
  if ([Security.Principal.WindowsIdentity]::GetCurrent().User.Value -ne {Quote(identity.User!.Value)}) {{ exit 3 }}
  $install = {Quote(InstallPath)}
  $dir = Join-Path $env:windir ('Temp\Unfolva-Identity-' + [guid]::NewGuid().ToString('N'))
  $null = New-Item -ItemType Directory -Path $dir
  try {{
    $copy = Join-Path $dir 'identity.msix'
    Copy-Item -LiteralPath {Quote(package)} -Destination $copy
    if ((Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash -ne {Quote(PackageSha256)}) {{ exit 4 }}
    Add-AppxPackage -Path $copy -ExternalLocation $install -AllowUnsigned -ForceUpdateFromAnyVersion
  }} finally {{ Remove-Item -LiteralPath $dir -Recurse -Force -ErrorAction SilentlyContinue }}
  exit 0
}} catch {{ exit 5 }}";
        try
        {
            using var process = Process.Start(new ProcessStartInfo(PowerShell)
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
                Arguments = "-NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script))
            })!;
            process.WaitForExit();
            if (process.ExitCode != 0) return process.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception) { return 1; } // approval declined
        Notify();
        return Inspect() == Win11MenuState.Enabled ? 0 : 5;
    }

    /// <summary>Removes the identity package if it is bound to this program folder. Returns 0 when nothing of this folder remains registered.</summary>
    public static int Remove()
    {
        if (!Supported) return 0;
        string? package;
        try { package = FindPackage(); } catch { return 5; }
        if (package == null) return 0;
        try { if (!EqualPath(ExternalPath(package), InstallPath)) return 0; } catch { return 5; }
        string script = $"$ErrorActionPreference='Stop'; try {{ Remove-AppxPackage -Package {Quote(package)}; exit 0 }} catch {{ exit 5 }}";
        try
        {
            using var process = Process.Start(new ProcessStartInfo(PowerShell)
            {
                UseShellExecute = false, CreateNoWindow = true,
                Arguments = "-NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script))
            })!;
            process.WaitForExit();
            Notify();
            return process.ExitCode == 0 && FindPackage() == null ? 0 : 5;
        }
        catch { return 5; }
    }

    private static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
    private static bool EqualPath(string? a, string b)
    {
        try { return a != null && Path.GetFullPath(a).TrimEnd('\\').Equals(Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase); } catch { return false; }
    }
    private static void Notify() => SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);

    private static string? FindPackage()
    {
        uint count = 0, length = 0;
        int result = FindPackagesByPackageFamily(PackageFamily, PackageFilterHead | PackageFilterDirect, ref count, IntPtr.Zero, ref length, IntPtr.Zero, IntPtr.Zero);
        if (result == 0 && count == 0) return null;
        if (result != ErrorInsufficientBuffer) throw new InvalidOperationException("package query " + result);
        IntPtr names = Marshal.AllocHGlobal((int)count * IntPtr.Size), buffer = Marshal.AllocHGlobal((int)length * 2);
        try
        {
            result = FindPackagesByPackageFamily(PackageFamily, PackageFilterHead | PackageFilterDirect, ref count, names, ref length, buffer, IntPtr.Zero);
            if (result != 0) throw new InvalidOperationException("package query " + result);
            return count == 0 ? null : Marshal.PtrToStringUni(Marshal.ReadIntPtr(names));
        }
        finally { Marshal.FreeHGlobal(names); Marshal.FreeHGlobal(buffer); }
    }
    private static string ExternalPath(string fullName)
    {
        uint length = 0;
        int result = GetPackagePathByFullName2(fullName, PackagePathTypeEffectiveExternal, ref length, null);
        if (result != ErrorInsufficientBuffer || length is 0 or > 32768) throw new InvalidOperationException("package path " + result);
        var path = new StringBuilder((int)length);
        result = GetPackagePathByFullName2(fullName, PackagePathTypeEffectiveExternal, ref length, path);
        if (result != 0) throw new InvalidOperationException("package path " + result);
        return path.ToString();
    }

    private const uint PackageFilterHead = 0x10, PackageFilterDirect = 0x20;
    private const int PackagePathTypeEffectiveExternal = 5, ErrorInsufficientBuffer = 122;
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int FindPackagesByPackageFamily(string family, uint filter, ref uint count, IntPtr fullNames, ref uint bufferLength, IntPtr buffer, IntPtr properties);
    [DllImport("api-ms-win-appmodel-runtime-l1-1-3.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackagePathByFullName2(string fullName, int pathType, ref uint length, StringBuilder? path);
    [DllImport("shell32.dll")] private static extern void SHChangeNotify(uint eventId, uint flags, IntPtr item1, IntPtr item2);
}
