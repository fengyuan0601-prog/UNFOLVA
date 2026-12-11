using System.Runtime.InteropServices;
using System.ComponentModel;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Ideorin.Archiver.Core;

/// <summary>Opens each directory component relative to a held parent without following reparses.
/// Directory handles deny delete, so no held component can be renamed or replaced, while other
/// programs may still add, rename or remove unrelated entries in the same folders. An open,
/// delete-on-close guard keeps every writable leaf nonempty, so no held directory can become a
/// junction or mount point (NTFS only converts empty directories).</summary>
public sealed class SafeOutput : IDisposable
{
    private sealed class Pin(SafeFileHandle directory) : IDisposable
    {
        public SafeFileHandle Directory { get; } = directory;
        public SafeFileHandle? Guard { get; set; }
        public string? GuardPath { get; set; }
        public void Dispose() { Guard?.Dispose(); Directory.Dispose(); }
    }
    private readonly Dictionary<string, Pin> held = new(StringComparer.OrdinalIgnoreCase);
    public string Root { get; }
    public IEnumerable<string> GuardPaths => held.Values.Select(pin => pin.GuardPath).OfType<string>();
    public SafeOutput(string root) : this(root, true) { }
    private SafeOutput(string root, bool create)
    {
        Root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        if (Root.Length < 3 || Root.StartsWith(@"\\")) throw new ArchiveProblem("unsafe-path", "请选择本地磁盘中的输出文件夹。");
        try { PinDirectory(Root, create); }
        catch { Dispose(); throw; }
    }
    internal static SafeOutput ExistingDirectory(string root) => new(root, false);
    public static string Normalize(string key)
    {
        key = key.Replace('\\', '/').TrimEnd('/');
        if (string.IsNullOrWhiteSpace(key) || key.StartsWith('/') || key.Contains(':') || key.Contains('\0'))
            throw new ArchiveProblem("unsafe-path", "压缩包含绝对路径或无效名称。");
        foreach (var p in key.Split('/'))
        {
            if (p is "" or "." or ".." || p.EndsWith(' ') || p.EndsWith('.') || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new ArchiveProblem("unsafe-path", "压缩包含不安全的路径：" + key);
            string b = p.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            if (b is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
                (b.Length == 4 && (b.StartsWith("COM") || b.StartsWith("LPT")) && (char.IsDigit(b[3]) || "¹²³".Contains(b[3]))))
                throw new ArchiveProblem("unsafe-path", "压缩包含 Windows 保留名称：" + key);
        }
        return key;
    }
    /// <summary>Maps an archive entry name to a name Windows can store. Traversal, absolute
    /// paths and empty components are still refused; characters, trailing dots or spaces and
    /// device names that Windows cannot store are replaced so one such entry does not stop
    /// the whole extraction. The result always passes <see cref="Normalize"/>.</summary>
    public static string MapEntryKey(string key, out bool changed)
    {
        string original = key;
        key = key.Replace('\\', '/').TrimEnd('/');
        if (string.IsNullOrWhiteSpace(key) || key.StartsWith('/') || key.Contains('\0'))
            throw new ArchiveProblem("unsafe-path", "压缩包含绝对路径或空名称：" + original);
        var invalid = Path.GetInvalidFileNameChars();
        var parts = key.Split('/');
        for (int i = 0; i < parts.Length; i++)
        {
            string p = parts[i];
            if (p is "" or "." or "..")
                throw new ArchiveProblem("unsafe-path", "压缩包含不安全的路径：" + original);
            var chars = p.ToCharArray();
            for (int c = 0; c < chars.Length; c++)
                if (chars[c] == ':' || Array.IndexOf(invalid, chars[c]) >= 0) chars[c] = '_';
            p = new string(chars).TrimEnd(' ', '.');
            if (p.Length == 0) p = "_";
            string b = p.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            if (b is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
                (b.Length == 4 && (b.StartsWith("COM") || b.StartsWith("LPT")) && (char.IsDigit(b[3]) || "¹²³".Contains(b[3]))))
                p = "_" + p;
            parts[i] = p;
        }
        string mapped = string.Join('/', parts);
        changed = mapped != key;
        return Normalize(mapped);
    }
    public string Resolve(string key)
    {
        string p = Path.GetFullPath(Path.Combine(Root, Normalize(key).Replace('/', Path.DirectorySeparatorChar)));
        if (!p.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ArchiveProblem("unsafe-path", "路径超出目标文件夹。");
        return p;
    }
    public void PinDirectory(string path, bool protectContents = true)
    {
        path = Path.GetFullPath(path);
        if (protectContents && !path.Equals(Root, StringComparison.OrdinalIgnoreCase) && !path.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ArchiveProblem("unsafe-path", "输出目录超出本次任务范围。");
        var pin = EnsureDirectory(path, create: protectContents);
        if (!protectContents || pin.Guard != null) return;
        // Only requested output leaves get a marker. Ancestors stay nonempty because
        // their child directory is held open; read-only source directories are untouched.
        string guardName = ".unfolva-guard-" + Guid.NewGuid().ToString("N") + ".tmp";
        var guard = OpenRelative(pin.Directory, guardName,
            0x00110081, 0, 2, 0x00201060, 0x102);
        try { RejectReparse(pin.Directory); pin.Guard = guard; pin.GuardPath = Path.Combine(path, guardName); }
        catch { guard.Dispose(); throw; }
    }
    private Pin EnsureDirectory(string path, bool create)
    {
        if (held.TryGetValue(path, out var existing)) return existing;
        var parent = Path.GetDirectoryName(path);
        SafeFileHandle handle;
        if (parent == null || parent == path)
        {
            handle = CreateFileW(path, 0x00100081, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
            if (handle.IsInvalid) { int error = Marshal.GetLastWin32Error(); handle.Dispose(); throw NativeError(error); }
        }
        else
        {
            var parentPin = EnsureDirectory(parent, create);
            handle = OpenRelative(parentPin.Directory, Path.GetFileName(path), 0x00100081, 3, create ? 3u : 1u, 0x00200021, 0x10);
        }
        try
        {
            RejectReparse(handle);
            var pin = new Pin(handle); held.Add(path, pin); return pin;
        }
        catch { handle.Dispose(); throw; }
    }
    public void CommitFile(string source, string target, bool overwrite, DateTime? modified = null)
    {
        source = Path.GetFullPath(source); target = Path.GetFullPath(target);
        string parent = Path.GetDirectoryName(target)!;
        if (!string.Equals(Path.GetDirectoryName(source), parent, StringComparison.OrdinalIgnoreCase))
            throw new ArchiveProblem("unsafe-path", "文件提交必须在同一目标目录内完成。");
        PinDirectory(parent);
        using var file = OpenRelative(held[parent].Directory, Path.GetFileName(source), 0x00110181, 0, 1, 0x00200060, 0);
        CommitHandle(file, source, target, overwrite, modified);
    }
    public FileStream CreateTemporaryFile(string fullPath)
        => OpenOutputFile(fullPath, create: true);
    public FileStream OpenExistingTemporaryFile(string fullPath)
        => OpenOutputFile(fullPath, create: false);
    private FileStream OpenOutputFile(string fullPath, bool create)
    {
        fullPath = Path.GetFullPath(fullPath);
        string parent = Path.GetDirectoryName(fullPath)!;
        PinDirectory(parent);
        SafeOutput.Normalize(Path.GetFileName(fullPath));
        var handle = OpenRelative(held[parent].Directory, Path.GetFileName(fullPath), 0xC0110000, 0, create ? 2u : 1u, 0x00200060, 0x100);
        try { RejectReparse(handle); return new FileStream(handle, FileAccess.ReadWrite, 131072, isAsync: false); }
        catch { handle.Dispose(); throw; }
    }
    public FileStream OpenSourceFile(string fullPath, int bufferSize = 131072)
    {
        fullPath = Path.GetFullPath(fullPath);
        string parent = Path.GetDirectoryName(fullPath)!;
        PinDirectory(parent, protectContents: false);
        var parentHandle = held[parent].Directory;
        RejectReparse(parentHandle);
        var handle = OpenRelative(parentHandle, Path.GetFileName(fullPath), 0x00100081, 1, 1, 0x00200060, 0);
        try
        {
            RejectReparse(handle);
            ValidateLocation(handle, parentHandle, Path.GetFileName(fullPath));
            return new FileStream(handle, FileAccess.Read, bufferSize, isAsync: false);
        }
        catch { handle.Dispose(); throw; }
    }
    internal static string SourceStamp(FileStream source)
    {
        var handle = source.SafeFileHandle;
        if (!GetFileInformationByHandle(handle, out var info) ||
            !GetFileInformationByHandleEx(handle, 0, out BasicInformation times,(uint)Marshal.SizeOf<BasicInformation>()))
            throw NativeError(Marshal.GetLastWin32Error());
        return FormattableString.Invariant($"{info.VolumeSerial}:{info.IndexHigh}:{info.IndexLow}:{info.SizeHigh}:{info.SizeLow}:{times.Creation}:{times.Write}:{times.Change}");
    }

    internal static string RecoveryIdentity(SafeFileHandle handle)
    {
        RejectReparse(handle);
        if (!GetFileInformationByHandle(handle, out var info)) throw NativeError(Marshal.GetLastWin32Error());
        if ((info.Attributes & 0x10) == 0 && info.NumberOfLinks != 1)
            throw new ArchiveProblem("unsafe-link", "临时文件具有其他链接，已保留。");
        return FormattableString.Invariant($"{info.VolumeSerial}:{info.IndexHigh}:{info.IndexLow}:{info.Creation.dwHighDateTime}:{info.Creation.dwLowDateTime}");
    }

    internal string CreateRecoveryDirectory(string path)
    {
        var parent = Path.GetDirectoryName(path)!;
        PinDirectory(parent);
        using var directory = OpenRelative(held[parent].Directory, Path.GetFileName(path), 0x00100081, 1, 2, 0x00200021, 0x10);
        return RecoveryIdentity(directory);
    }

    internal FileStream OpenRecoveryLog(string path, bool create)
    {
        var parent = Path.GetDirectoryName(path)!;
        PinDirectory(parent, false);
        var directory = held[parent].Directory;
        var handle = OpenRelative(directory, Path.GetFileName(path), 0xC0110080, 0, create ? 2u : 1u, 0x00200060, 0x100);
        try
        {
            ValidateLocation(handle, directory, Path.GetFileName(path));
            _ = RecoveryIdentity(handle);
            return new FileStream(handle, FileAccess.ReadWrite);
        }
        catch { handle.Dispose(); throw; }
    }

    internal static void DeleteRecoveryPath(string path, string identity, bool directory, string? encoderName)
    {
        try
        {
            string parent = Path.GetDirectoryName(path)!;
            using var scope = ExistingDirectory(parent);
            var parentHandle = scope.held[parent].Directory;
            string name = Path.GetFileName(path);
            // A read pin keeps a private encoder directory stable while its one reserved
            // output is removed. Other entries are left alone.
            if (encoderName != null)
            {
                using var encoderDirectory = OpenRelative(parentHandle, name, 0x00100081, 1, 1, 0x00200021, 0);
                ValidateLocation(encoderDirectory, parentHandle, name);
                if (RecoveryIdentity(encoderDirectory) != identity) return;
                try
                {
                    using var encoded = OpenRelative(encoderDirectory, encoderName, 0x00110080, 0, 1, 0x00200060, 0);
                    ValidateLocation(encoded, encoderDirectory, encoderName);
                    _ = RecoveryIdentity(encoded);
                    MarkForDeletion(encoded);
                }
                catch (IOException ex) when (Missing(ex)) { }
            }
            using var entry = OpenRelative(parentHandle, name, 0x00110080, 0, 1, directory ? 0x00200021u : 0x00200060u, 0);
            ValidateLocation(entry, parentHandle, name);
            if (RecoveryIdentity(entry) == identity) MarkForDeletion(entry);
        }
        catch (IOException ex) when (Missing(ex)) { }
    }

    internal static void MarkForDeletion(SafeFileHandle handle)
    {
        int status = NtSetInformationFile(handle, out _, [1], 1, 13);
        if (status < 0) throw NativeError((int)RtlNtStatusToDosError(status));
    }

    private static bool Missing(IOException ex) => ex.InnerException is Win32Exception { NativeErrorCode: 2 or 3 };

    internal byte[]? ReadZoneIdentifier(string source)
    {
        string parent = Path.GetDirectoryName(source)!;
        try
        {
            using var handle = OpenRelative(held[parent].Directory, Path.GetFileName(source), 0x80100000, 1, 1, 0x00200060, 0, zoneStream: true);
            RejectReparse(handle);
            using var stream = new FileStream(handle, FileAccess.Read);
            if (stream.Length > 16_384) throw new ArchiveProblem("origin-marker", "压缩包的来源标记超过安全限额。");
            if (stream.Length == 0) return null;
            byte[] data = new byte[(int)stream.Length];
            stream.ReadExactly(data);
            return data;
        }
        catch (IOException e) when (e.InnerException is Win32Exception { NativeErrorCode: 1 or 2 or 50 or 123 })
        {
            // The stream is absent or the source filesystem has no named streams.
            return null;
        }
    }

    internal void WriteZoneIdentifier(string temporaryPath, byte[] data)
    {
        string parent = Path.GetDirectoryName(temporaryPath)!;
        try
        {
            using var handle = OpenRelative(held[parent].Directory, Path.GetFileName(temporaryPath), 0x40100080, 7, 2, 0x00200060, 0, zoneStream: true);
            RejectReparse(handle);
            using var stream = new FileStream(handle, FileAccess.Write);
            stream.Write(data);
            stream.Flush(flushToDisk: true);
        }
        catch (IOException)
        {
            throw new ArchiveProblem("origin-marker", "目标无法保留压缩包的 Windows 来源标记。请换用支持来源标记的 NTFS 目录后重试。");
        }
    }

    public void CommitFile(FileStream source, string sourcePath, string target, bool overwrite, DateTime? modified = null)
    {
        source.Flush(flushToDisk: true);
        CommitHandle(source.SafeFileHandle, Path.GetFullPath(sourcePath), Path.GetFullPath(target), overwrite, modified);
    }
    private void CommitHandle(SafeFileHandle file, string source, string target, bool overwrite, DateTime? modified)
    {
        string parent = Path.GetDirectoryName(target)!;
        if (!string.Equals(Path.GetDirectoryName(source), parent, StringComparison.OrdinalIgnoreCase))
            throw new ArchiveProblem("unsafe-path", "文件提交必须在同一目标目录内完成。");
        SafeOutput.Normalize(Path.GetFileName(target));
        PinDirectory(parent);
        RejectReparse(file);
        if (!GetFileInformationByHandle(file, out var info)) throw NativeError(Marshal.GetLastWin32Error());
        if (info.NumberOfLinks != 1) throw new ArchiveProblem("unsafe-link", "临时文件被替换为硬链接，已停止提交。");
        ValidateLocation(file, held[parent].Directory, Path.GetFileName(source));
        if (modified is DateTime time && time.Year >= 1601) File.SetLastWriteTime(file, time);
        // A same-directory simple-name rename does not reopen the parent for write.
        // Absolute-path MoveFileEx would conflict with the directory's mutation lock.
        byte[] name = Encoding.Unicode.GetBytes(Path.GetFileName(target));
        int rootOffset = IntPtr.Size == 8 ? 8 : 4, lengthOffset = rootOffset + IntPtr.Size, nameOffset = lengthOffset + 4;
        byte[] rename = new byte[Math.Max(nameOffset + name.Length, nameOffset + 4)];
        rename[0] = overwrite ? (byte)1 : (byte)0;
        BitConverter.GetBytes(name.Length).CopyTo(rename, lengthOffset); name.CopyTo(rename, nameOffset);
        // Use the NT same-parent form. The Win32 SetFileInformationByHandle wrapper
        // expands a simple relative filename against the process working directory.
        int status = NtSetInformationFile(file, out _, rename, (uint)rename.Length, 10);
        if (status < 0) throw NativeError((int)RtlNtStatusToDosError(status));
    }
    private static void ValidateLocation(SafeFileHandle file, SafeFileHandle parent, string name)
    {
        string actual = FinalPath(file), actualParent = FinalPath(parent).TrimEnd('\\');
        if (!string.Equals(Path.GetDirectoryName(actual)?.TrimEnd('\\'), actualParent, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFileName(actual), name, StringComparison.OrdinalIgnoreCase))
            throw new ArchiveProblem("unsafe-path", "文件句柄不属于本次锁定的目录。");
    }
    private static string FinalPath(SafeFileHandle handle)
    {
        var buffer = new StringBuilder(32768);
        uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        if (length == 0) throw NativeError(Marshal.GetLastWin32Error());
        if (length >= buffer.Capacity) throw new IOException("文件路径过长。");
        return buffer.ToString();
    }
    // Cloud Files placeholders (OneDrive and other sync providers) carry a reparse tag but
    // never redirect a path: the sync filter serves their data in place. Every other
    // reparse point, including junctions, symbolic links and mount points, is rejected.
    internal static bool IsRedirectingReparse(uint attributes, uint tag) =>
        (attributes & 0x400) != 0 && (tag & 0xFFFF0FFFu) != 0x9000001Au;
    private static void RejectReparse(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(handle, 9, out AttributeTagInformation info, (uint)Marshal.SizeOf<AttributeTagInformation>()))
            throw NativeError(Marshal.GetLastWin32Error());
        if (IsRedirectingReparse(info.Attributes, info.ReparseTag))
            throw new ArchiveProblem("unsafe-link", "拒绝通过符号链接或目录联接点访问文件。");
    }
    public static void RejectReparse(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0) return;
        using var handle = CreateFileW(path, 0x80, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid) throw NativeError(Marshal.GetLastWin32Error());
        if (!GetFileInformationByHandleEx(handle, 9, out AttributeTagInformation info, (uint)Marshal.SizeOf<AttributeTagInformation>()))
            throw NativeError(Marshal.GetLastWin32Error());
        if (IsRedirectingReparse(info.Attributes, info.ReparseTag))
            throw new ArchiveProblem("unsafe-link", "为保护文件，拒绝通过符号链接或目录联接点写入：" + path);
    }
    public static string Rename(string path)
    {
        string dir = Path.GetDirectoryName(path)!, stem = Path.GetFileNameWithoutExtension(path), ext = Path.GetExtension(path);
        for (int i = 2; i < int.MaxValue; i++)
        {
            string p = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(p) && !Directory.Exists(p)) return p;
        }
        throw new IOException("无法生成未使用的文件名。");
    }
    public void ReleaseDirectory(string path)
    {
        // Used only after removing task-owned children, before a non-recursive directory delete.
        if (held.Remove(Path.GetFullPath(path), out var pin)) pin.Dispose();
    }
    public void Dispose() { foreach (var h in held.Values.Reverse()) h.Dispose(); held.Clear(); }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    private static IOException NativeError(int error) => new("无法安全访问目标文件或目录：" + new Win32Exception(error).Message, new Win32Exception(error));
    private static SafeFileHandle OpenRelative(SafeFileHandle parent, string name, uint access, uint share, uint disposition, uint options, uint attributes, bool zoneStream = false)
    {
        if (name.Length == 0 || name.IndexOfAny(['\\', '/', ':', '\0']) >= 0 || name is "." or "..")
            throw new ArchiveProblem("unsafe-path", "相对文件名无效。");
        if (zoneStream) name += ":Zone.Identifier";
        IntPtr buffer = Marshal.StringToHGlobalUni(name), unicode = IntPtr.Zero; bool reference = false;
        try
        {
            var text = new UnicodeString { Length = checked((ushort)(name.Length * 2)), MaximumLength = checked((ushort)(name.Length * 2 + 2)), Buffer = buffer };
            unicode = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>()); Marshal.StructureToPtr(text, unicode, false);
            parent.DangerousAddRef(ref reference);
            var objectAttributes = new ObjectAttributes { Length = Marshal.SizeOf<ObjectAttributes>(), RootDirectory = parent.DangerousGetHandle(), ObjectName = unicode, Attributes = 0x1040 };
            int status = NtCreateFile(out var result, access, ref objectAttributes, out _, IntPtr.Zero, attributes, share, disposition, options, IntPtr.Zero, 0);
            if (status < 0 || result.IsInvalid)
            {
                result.Dispose(); uint error = RtlNtStatusToDosError(status);
                if (error is 1920 or 4390 or 4391 or 4393 || status == unchecked((int)0xC000050B))
                    throw new ArchiveProblem("unsafe-link", "路径发生重解析或目录正在变动，已停止任务。");
                throw NativeError((int)error);
            }
            return result;
        }
        finally { if (reference) parent.DangerousRelease(); if (unicode != IntPtr.Zero) Marshal.FreeHGlobal(unicode); Marshal.FreeHGlobal(buffer); }
    }
    [StructLayout(LayoutKind.Sequential)] private struct UnicodeString { public ushort Length, MaximumLength; public IntPtr Buffer; }
    [StructLayout(LayoutKind.Sequential)] private struct ObjectAttributes { public int Length; public IntPtr RootDirectory, ObjectName; public uint Attributes; public IntPtr SecurityDescriptor, SecurityQualityOfService; }
    [StructLayout(LayoutKind.Sequential)] private struct IoStatus { public IntPtr Status; public UIntPtr Information; }
    [StructLayout(LayoutKind.Sequential)] private struct FileInformation { public uint Attributes; public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write; public uint VolumeSerial, SizeHigh, SizeLow, NumberOfLinks, IndexHigh, IndexLow; }
    [DllImport("ntdll.dll")] private static extern int NtCreateFile(out SafeFileHandle file, uint access, ref ObjectAttributes attributes, out IoStatus status, IntPtr allocationSize, uint fileAttributes, uint share, uint disposition, uint options, IntPtr ea, uint eaLength);
    [DllImport("ntdll.dll")] private static extern uint RtlNtStatusToDosError(int status);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation info);
    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInformation { public long Creation, Access, Write, Change; public uint Attributes; }
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, out BasicInformation info, uint length);
    [StructLayout(LayoutKind.Sequential)] private struct AttributeTagInformation { public uint Attributes, ReparseTag; }
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, out AttributeTagInformation info, uint length);
    [DllImport("ntdll.dll")] private static extern int NtSetInformationFile(SafeFileHandle file, out IoStatus status, byte[] info, uint length, int infoClass);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint length, uint flags);
}
