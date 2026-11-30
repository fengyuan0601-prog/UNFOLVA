// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Text;
using System.Security.Principal;
using System.Windows;
using System.Windows.Interop;

namespace Ideorin.Archiver.App;

public static class IdentityIntegration
{
    internal static async Task<bool> HasHealthyPersonalMenu()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return false;
        string script = Path.Combine(AppContext.BaseDirectory, "integration", "register-personal-identity.ps1");
        if (!File.Exists(script)) return false;
        try
        {
            var result = await RunScript(script, "MenuState");
            return result.ExitCode == 0 && result.Output.Trim() == "UNFOLVA_HEALTHY_PERSONAL_MENU";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { return false; }
    }
    public static async Task<string> Run(string action, Window? owner = null)
    {
        if (action is not ("Install" or "Remove" or "Status")) throw new ArgumentException("Invalid identity action.");
        string personalScript = Path.Combine(AppContext.BaseDirectory, "integration", "register-personal-identity.ps1");
        string script = File.Exists(personalScript) ? personalScript : Path.Combine(AppContext.BaseDirectory, "integration", "register-identity.ps1");
        if (!File.Exists(script)) return "当前发行目录没有身份包部署脚本，无法注册 Windows 11 新菜单。";
        if (action == "Install" && File.Exists(personalScript))
        {
            var preparation = await RunScript(script, "PrepareInstall");
            if (preparation.ExitCode != 0) return Failure(preparation.Output, preparation.Error);
            if (preparation.Output.Trim() != "UNFOLVA_IDENTITY_INSTALL_REQUIRED")
            {
                var synchronized = await RunScript(script, "SyncMenu");
                return synchronized.ExitCode == 0 ? preparation.Output.Trim() : Failure(synchronized.Output, synchronized.Error);
            }
            string helper = Path.Combine(AppContext.BaseDirectory, "integration", "Unfolva.IdentitySetup.exe");
            using var identity = WindowsIdentity.GetCurrent();
            string sid = identity.User?.Value ?? throw new IOException("无法确认当前 Windows 用户，未登记新菜单。");
            // Start elevation from the visible dialog, rather than a hidden PowerShell child.
            // Windows owns the prompt and only the user can confirm it.
            var elevate = new ProcessStartInfo(helper)
            {
                UseShellExecute = true, Verb = "runas", Arguments = "/USER_SID=" + sid,
                ErrorDialog = true, ErrorDialogParentHandle = owner == null ? IntPtr.Zero : new WindowInteropHelper(owner).Handle
            };
            try
            {
                using var helperProcess = await Task.Run(() => Process.Start(elevate)) ?? throw new IOException("无法启动菜单登记助手。");
                await helperProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(300));
                if (helperProcess.ExitCode != 0) return "未完成管理员确认或菜单登记。请重试；其他已安装功能不受影响。";
            }
            catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 1223) { return "Windows 未收到管理员确认，新菜单尚未启用。可稍后重新启用。"; }
            catch (System.ComponentModel.Win32Exception error) { return $"无法启动菜单登记助手（Windows 错误 {error.NativeErrorCode}）。请保留完整安装目录后重试。"; }
            catch (TimeoutException) { return "菜单登记尚未确认完成。请检查系统提示，随后使用“刷新状态”核对。"; }
            var verification = await RunScript(script, "PrepareInstall");
            if (verification.ExitCode != 0) return Failure(verification.Output, verification.Error);
            return verification.Output.Trim() == "UNFOLVA_IDENTITY_INSTALL_REQUIRED"
                ? "Windows 尚未确认菜单登记，请使用“刷新状态”检查后重试。"
                : verification.Output.Trim();
        }
        var result = await RunScript(script, action);
        return result.ExitCode == 0
            ? result.Output.Trim().Length > 0 ? result.Output.Trim() : "操作已完成。新菜单是否出现仍以资源管理器实际状态为准。"
            : Failure(result.Output, result.Error);
    }
    private static string Failure(string output, string error) => "操作未完成。\n" + (output.Trim().Length > 0 ? output.Trim() : error.Trim().Length > 0 ? error.Trim() : "请检查身份包、权限与当前 Windows 支持情况。") + "\n可修正后重试；使用“刷新状态”核对当前登记。";
    private static async Task<(int ExitCode, string Output, string Error)> RunScript(string script, string action)
    {
        string powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        var start = new ProcessStartInfo(powershell)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, "-Action", action, "-InstallDirectory", AppContext.BaseDirectory }) start.ArgumentList.Add(argument);
        if (Directory.Exists(@"E:\Codex\Temp")) { start.Environment["TEMP"] = @"E:\Codex\Temp"; start.Environment["TMP"] = @"E:\Codex\Temp"; }
        using var process = Process.Start(start) ?? throw new IOException("无法启动身份包部署脚本。");
        Task<string> output = ReadBounded(process.StandardOutput), errors = ReadBounded(process.StandardError);
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(action == "MenuState" ? 15 : 300)); }
        catch (TimeoutException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            await process.WaitForExitAsync(); return (1, "", "身份包操作超时，尚未确认完成。可重新查询状态。");
        }
        string message = (await output).Trim(), error = (await errors).Trim();
        return (process.ExitCode, message, error);
    }
    private static async Task<string> ReadBounded(StreamReader reader)
    {
        var result = new StringBuilder(); char[] buffer = new char[1024]; int count;
        while ((count = await reader.ReadAsync(buffer)) > 0) if (result.Length < 8192) result.Append(buffer, 0, Math.Min(count, 8192 - result.Length));
        return result.ToString();
    }
}
