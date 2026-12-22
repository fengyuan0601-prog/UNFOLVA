// SPDX-License-Identifier: MIT
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace Ideorin.Archiver.Core;

internal sealed partial class NativeArchive : IDisposable
{
    internal enum Format : byte { Zip = 1, Rar = 3, SevenZip = 7, Rar5 = 0xCC, Tar = 0xEE }
    private const int Abort = unchecked((int)0x80004004);
    private const int OutOfMemory = unchecked((int)0x8007000E);
    private readonly List<Stream> streams;
    private readonly CancellationToken cancellation;
    private readonly string? password;
    private readonly Func<string, Stream?>? openVolume;
    private readonly Input input;
    private ExceptionDispatchInfo? callbackError;
    private nint archive;
    // Until the password has opened something, a damaged-data result most likely means it is wrong.
    private bool passwordUsed, passwordProven;
    public bool Solid { get; }
    public int Count { get; }

    internal NativeArchive(string encoder, string name, Format format, Stream source, string? password,
        int? codePage, CancellationToken cancellation, Func<string, Stream?>? openVolume = null)
    {
        this.password = password;
        this.cancellation = cancellation;
        this.openVolume = openVolume;
        streams = [source];
        input = new(Read, Seek, OpenVolume, GetPassword, CheckCancellation);
        source.Position = 0;
        string engine = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(encoder))!, "7z.dll");
        try
        {
            Validate(OpenArchive(engine, Path.GetFileName(name), format, checked((uint)(codePage ?? 0)), in input, out archive),
                "format", "无法读取压缩包目录，请检查文件格式、完整性和分卷。");
            Validate(GetArchiveInfo(archive, out uint count, out int solid), "integrity", "压缩包目录不完整，请检查分卷。");
            Count = checked((int)count);
            Solid = solid != 0;
            passwordProven = passwordUsed; // encrypted headers were readable
        }
        catch { Dispose(); throw; }
    }

    public ArchiveItem GetItem(int id)
    {
        cancellation.ThrowIfCancellationRequested();
        int result = GetArchiveItem(archive, checked((uint)id), out var item);
        try
        {
            Validate(result, "format", "无法读取压缩包条目。");
            string path = item.Path == 0 ? "" : Marshal.PtrToStringBSTR(item.Path).Replace('\\', '/');
            DateTime? time = item.Modified > 0 && item.Modified <= 2650467743999999999
                ? DateTime.FromFileTimeUtc(item.Modified) : null;
            return new(id, path, item.Size, item.Packed, (item.Flags & 1) != 0,
                (item.Flags & 2) != 0, time, (item.Flags & 4) != 0)
            {
                Crc32 = (item.Flags & 8) != 0 ? item.Crc : null,
                SharedPacking = Solid
            };
        }
        finally { if (item.Path != 0) Marshal.FreeBSTR(item.Path); }
    }

    public void Extract(int[] ids, Action<int> begin, Action<nint, int> write, Action finish)
    {
        if (ids.Length == 0) return;
        int active = -1, itemIndex = 0;
        BeginFn onBegin = (uint id, out int wanted) =>
        {
            wanted = 0;
            if (active >= 0 || itemIndex >= ids.Length || ids[itemIndex] != id)
                return Fail(new ArchiveProblem("integrity", "解码器返回的条目与请求的条目编号不一致。"));
            try
            {
                cancellation.ThrowIfCancellationRequested();
                active = checked((int)id);
                begin(active);
                wanted = 1;
                return 0;
            }
            catch (Exception ex) { return Fail(ex); }
        };
        WriteFn onWrite = (buffer, size) =>
        {
            try
            {
                if (active < 0) throw new ArchiveProblem("integrity", "解码器返回了未请求的条目数据。");
                cancellation.ThrowIfCancellationRequested();
                write(buffer, checked((int)size));
                return 0;
            }
            catch (Exception ex) { return Fail(ex); }
        };
        FinishFn onFinish = result =>
        {
            try
            {
                cancellation.ThrowIfCancellationRequested();
                if (result == 9) throw new ArchiveProblem("password", "压缩包需要密码，或当前密码无法解密。");
                // The decoder reports a 7z block it cannot unpack without starting an entry, so there may be no active one.
                if (result != 0 && passwordUsed && !passwordProven && (active < 0 || GetItem(active).Encrypted)) throw WrongPassword();
                if (result != 0 || active < 0)
                    throw new ArchiveProblem("integrity", "条目校验失败，请检查密码、分卷或压缩包完整性。");
                if (passwordUsed && !passwordProven && GetItem(active) is { Encrypted: true, Size: > 0 }) passwordProven = true;
                finish();
                active = -1;
                itemIndex++;
                return 0;
            }
            catch (Exception ex) { return Fail(ex); }
        };
        int result = ExtractItems(archive, ids, checked((uint)ids.Length), onBegin, onWrite, onFinish);
        Validate(result, "integrity", "解码未成功完成，请检查密码、分卷或压缩包完整性。");
        if (itemIndex != ids.Length || active >= 0)
            throw new ArchiveProblem("integrity", "解码器未返回全部选定条目。");
    }

    private unsafe int Read(int stream, nint data, uint size, out uint count)
    {
        count = 0;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            count = checked((uint)streams[stream].Read(new Span<byte>((void*)data, checked((int)size))));
            return 0;
        }
        catch (Exception ex) { return Fail(ex); }
    }

    private int Seek(int stream, long offset, uint origin, out ulong position)
    {
        position = 0;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            position = checked((ulong)streams[stream].Seek(offset, (SeekOrigin)origin));
            return 0;
        }
        catch (Exception ex) { return Fail(ex); }
    }

    private int OpenVolume(string name, out int stream)
    {
        stream = -1;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            if (openVolume?.Invoke(name) is not { } volume) return 1; // S_FALSE
            stream = streams.Count;
            streams.Add(volume);
            return 0;
        }
        catch (Exception ex) { return Fail(ex); }
    }

    private int GetPassword(out nint value)
    {
        value = 0;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(password)) throw new ArchiveProblem("password", "此压缩包需要密码。");
            passwordUsed = true;
            value = Marshal.StringToBSTR(password);
            return 0;
        }
        catch (Exception ex) { return Fail(ex); }
    }

    private static ArchiveProblem WrongPassword() => new("password", "密码不正确，或压缩包已损坏。");

    private int CheckCancellation() => cancellation.IsCancellationRequested ? Abort : 0;

    private int Fail(Exception ex)
    {
        Interlocked.CompareExchange(ref callbackError, ExceptionDispatchInfo.Capture(ex), null);
        return Abort;
    }

    private void Validate(int result, string code, string message)
    {
        cancellation.ThrowIfCancellationRequested();
        callbackError?.Throw();
        if (result == OutOfMemory)
            throw new ArchiveProblem("memory-limit", "解码所需内存超过当前可用额度。");
        if (result != 0) throw passwordUsed && !passwordProven ? WrongPassword() : new ArchiveProblem(code, message);
    }

    public void Dispose()
    {
        if (archive != 0) CloseArchive(archive);
        archive = 0;
        GC.KeepAlive(input);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Input(ReadFn Read, SeekFn Seek, VolumeFn Volume, PasswordFn Password, ProgressFn Progress);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Item(nint Path, long Size, long Packed, long Modified, uint Flags, uint Crc);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int ReadFn(int stream, nint data, uint size, out uint count);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int SeekFn(int stream, long offset, uint origin, out ulong position);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int VolumeFn([MarshalAs(UnmanagedType.LPWStr)] string name, out int stream);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int PasswordFn(out nint password);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int ProgressFn();
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int BeginFn(uint index, out int wanted);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int WriteFn(nint buffer, uint size);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int FinishFn(int result);

    private const string Library = "ArchiveBridge.dll";
    private const DllImportSearchPath Search = DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32;
    [DllImport(Library, CharSet = CharSet.Unicode, ExactSpelling = true), DefaultDllImportSearchPaths(Search)]
    private static extern int OpenArchive(string engine, string name, Format type, uint codePage, in Input input, out nint session);
    [DllImport(Library, ExactSpelling = true), DefaultDllImportSearchPaths(Search)]
    private static extern void CloseArchive(nint session);
    [DllImport(Library, ExactSpelling = true), DefaultDllImportSearchPaths(Search)]
    private static extern int GetArchiveInfo(nint session, out uint count, out int solid);
    [DllImport(Library, ExactSpelling = true), DefaultDllImportSearchPaths(Search)]
    private static extern int GetArchiveItem(nint session, uint index, out Item item);
    [DllImport(Library, ExactSpelling = true), DefaultDllImportSearchPaths(Search)]
    private static extern int ExtractItems(nint session, [In] int[] indices, uint count, BeginFn begin, WriteFn write, FinishFn finish);
}
