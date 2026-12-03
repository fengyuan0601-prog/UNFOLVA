using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using SharpCompress.Archives;
using SharpCompress.Factories;
using SharpCompress.Common;
using SharpCompress.Common.Options;
using SharpCompress.Compressors;
using SharpCompress.Compressors.Deflate;
using SharpCompress.Readers;

namespace Ideorin.Archiver.Core;

/// <summary>Validates and materializes one outer compression layer before any user output is committed.</summary>
internal sealed class ArchiveSource : IDisposable
{
    public string Path { get; }
    public IEntry? SingleFile { get; }
    public bool RequiresTar { get; }
    public int? TarEntries { get; }
    public FileStream? DecodedStream { get; }
    private readonly SafeOutput guard;
    private readonly List<(string Path, FileStream Stream)> parts;
    private ArchiveSource(string path, SafeOutput guard, string originalPath, FileStream original, IEntry? singleFile = null,
        bool requiresTar = false, FileStream? decodedStream = null, int? tarEntries = null)
    {
        Path = path; this.guard = guard; SingleFile = singleFile; RequiresTar = requiresTar;
        DecodedStream = decodedStream; TarEntries = tarEntries; parts = [(originalPath, original)];
    }

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

    public IArchive OpenArchive(ReaderOptions options, bool autoZipEncoding, CancellationToken cancellation)
    {
        if (DecodedStream is not null) return ArchiveFactory.OpenArchive(DecodedStream, options);
        var first = new FileInfo(parts[0].Path);
        var input = parts[0].Stream;
        input.Position = 0;
        var factory = ArchiveFactory.FindFactory<IArchiveFactory>(input);
        input.Position = 0;
        if (autoZipEncoding && factory.KnownArchiveType == ArchiveType.Zip)
        {
            int ansi = System.Globalization.CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
            var local = ansi is 932 or 936 or 949 or 950
                ? Encoding.GetEncoding(ansi == 936 ? 54936 : ansi, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)
                : null;
            var fallback = options.ArchiveEncoding.Default;
            options.ArchiveEncoding.CustomDecoder = (buffer, index, length, kind) =>
            {
                if (kind != EncodingType.Default) return options.ArchiveEncoding.UTF8.GetString(buffer, index, length);
                try { return StrictUtf8.GetString(buffer, index, length); }
                catch (DecoderFallbackException) { }
                if (local != null)
                {
                    try { return local.GetString(buffer, index, length); }
                    catch (DecoderFallbackException) { }
                }
                return fallback.GetString(buffer, index, length);
            };
        }

        if (factory is IMultiArchiveFactory multi)
        {
            // The generic numeric naming used by SevenZip's file-based factory is not exposed by its GetFilePart.
            var numeric = factory.KnownArchiveType == ArchiveType.SevenZip ? Regex.Match(first.Name, @"^(.*\.)([0-9]+)$") : Match.Empty;
            for (int index = 1; ; index++)
            {
                cancellation.ThrowIfCancellationRequested();
                var next = numeric.Success
                    ? new FileInfo(System.IO.Path.Combine(first.DirectoryName!, numeric.Groups[1].Value +
                        (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(numeric.Groups[2].Length, '0')))
                    : factory.GetFilePart(index, first);
                if (next is null || !next.Exists) break;
                parts.Add((next.FullName, guard.OpenSourceFile(next.FullName)));
            }
            if (parts.Count > 1) return multi.OpenArchive(parts.Select(p => (Stream)p.Stream).ToArray(), options);
        }
        return factory.OpenArchive(input, options);
    }

    public string GetStamp()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (path, stream) in parts)
            hash.AppendData(Encoding.UTF8.GetBytes(System.IO.Path.GetFileName(path).ToUpperInvariant() + "\0" + SafeOutput.SourceStamp(stream) + "\0"));
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public byte[]? GetZoneIdentifier()
    {
        byte[]? marker = null;
        int strongest = -1;
        foreach (var (path, _) in parts)
        {
            byte[]? data = guard.ReadZoneIdentifier(path);
            if (data is null) continue;
            using var reader = new StreamReader(new MemoryStream(data), Encoding.UTF8);
            bool zoneSection = false;
            int zone = 0;
            while (reader.ReadLine() is { } line)
            {
                line = line.Trim();
                if (line.StartsWith('[')) zoneSection = line.Equals("[ZoneTransfer]", StringComparison.OrdinalIgnoreCase);
                if (zoneSection && line.StartsWith("ZoneId=", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(line.AsSpan(7), out int value) && value is >= 0 and <= 4)
                    zone = Math.Max(zone, value);
            }
            if (zone > strongest) { marker = data; strongest = zone; }
        }
        return marker;
    }

    public static ArchiveSource Open(string source, long maxBytes, int maxEntries, string enginePath,
        Action<WorkerEvent> emit, CancellationToken cancellation, TaskRecovery recovery)
    {
        cancellation.ThrowIfCancellationRequested();
        var guard = new SafeOutput(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Unfolva-Outer"));
        FileStream? input = null, output = null;
        string? temp = null;
        try
        {
        // Pin the parent chain as well as the source handle: the external decoder opens this same stable path.
        input = guard.OpenSourceFile(source);
        Span<byte> magic = stackalloc byte[6];
        int length = input.ReadAtLeast(magic, magic.Length, throwOnEndOfStream: false);
        string? codec = length >= 2 && magic[0] == 0x1f && magic[1] == 0x8b ? "gzip"
            : length >= 4 && magic[0] == 'B' && magic[1] == 'Z' && magic[2] == 'h' && magic[3] is >= (byte)'1' and <= (byte)'9' ? "bzip2"
            : length >= 6 && magic.SequenceEqual(new byte[] { 0xfd, 0x37, 0x7a, 0x58, 0x5a, 0 }) ? "xz"
            : length >= 4 && magic[..4].SequenceEqual(new byte[] { 0x28, 0xb5, 0x2f, 0xfd }) ? "zstd" : null;
        if (codec == null) return new(source, guard, source, input);
        input.Position = 0;
        bool singleFile = codec == "gzip" && !ArchiveFormats.IsGzipTar(source);
        using var scratch = new SafeOutput(recovery.Workspace);
        temp = System.IO.Path.Combine(scratch.Root, Guid.NewGuid().ToString("N") + ".decoded");
            long count;
            int? tarEntries = null;
            output = scratch.CreateTemporaryFile(temp);
            recovery.TrackFile(temp, output);
            {
                long previous = 0;
                void Copy(Stream decoded)
                {
                    byte[] buffer = new byte[131072]; count = 0;
                    while (true)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        int read = decoded.Read(buffer);
                        if (read == 0) break;
                        count = checked(count + read);
                        if (count > maxBytes) throw new ArchiveProblem("limit", "外层解压数据超过本次安全限额。");
                        output.Write(buffer, 0, read);
                        if (Environment.TickCount64 - previous > 200)
                        {
                            previous = Environment.TickCount64;
                            emit(new() { Message = "正在读取并校验压缩内容", Bytes = count });
                        }
                    }
                    cancellation.ThrowIfCancellationRequested();
                }
                if (codec == "gzip")
                {
                    ValidateGzipHeader(input, cancellation); input.Position = 0;
                    using var gzip = new GZipStream(input, CompressionMode.Decompress, new ReaderOptions { LeaveStreamOpen = true });
                    Copy(gzip);
                    if (gzip.Position + 8 != input.Length)
                        throw new ArchiveProblem("integrity", "GZip 尾部不完整，或包含当前不支持的多成员/尾随数据。");
                    gzip.Dispose();
                }
                else DecodeWithEngine(enginePath, codec, source, Copy, cancellation);
                output.Flush(); count = output.Length;
                if (!singleFile) { output.Position = 0; tarEntries = TarBoundary.Validate(output, maxEntries, cancellation); }
            }
            IEntry? entry = singleFile ? new MaterializedFile(ArchiveFormats.GzipOutputName(source), count, input.Length,
                File.GetLastWriteTime(input.SafeFileHandle)) : null;
            output.Position = 0;
            // Keep validated bytes and the original package pinned through extraction, including overwrite conflicts.
            return new(temp, guard, source, input, entry, requiresTar: !singleFile, output, tarEntries);
        }
        catch { try { output?.Dispose(); input?.Dispose(); } finally { guard.Dispose(); } throw; }
    }

    public IEnumerable<(IEntry Entry, Action<Stream> Write)> SingleOperation(IProgress<ProgressReport> progress, CancellationToken cancellation)
    {
        var entry = SingleFile ?? throw new InvalidOperationException();
        yield return (entry, target =>
        {
            var source = DecodedStream!;
            source.Position = 0;
            byte[] buffer = new byte[131072]; long total = 0;
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                int read = source.Read(buffer);
                if (read == 0) break;
                target.Write(buffer, 0, read); total = checked(total + read);
                progress.Report(new(entry.Key!, total, entry.Size));
            }
            cancellation.ThrowIfCancellationRequested();
        });
    }

    private static void DecodeWithEngine(string engine, string codec, string source, Action<Stream> copy, CancellationToken cancellation)
    {
        // Forced stream format plus stdout extraction: the engine never chooses output paths.
        var start = new ProcessStartInfo(engine) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in new[] { "x", "-t" + codec, "-so", "-bd", "-bb0", "-y", "-spd", "--", source }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("无法启动解压引擎。");
        void Stop() { try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { } }
        using var registration = cancellation.Register(Stop);
        process.StandardInput.Close();
        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        try
        {
            copy(process.StandardOutput.BaseStream);
            process.WaitForExit(); errors.GetAwaiter().GetResult();
            cancellation.ThrowIfCancellationRequested();
            if (process.ExitCode != 0) throw new ArchiveProblem("integrity", "压缩内容校验失败：文件可能损坏、不完整或使用不支持的参数。");
        }
        finally { Stop(); process.WaitForExit(); errors.GetAwaiter().GetResult(); }
    }

    private static void ValidateGzipHeader(Stream input, CancellationToken cancellation)
    {
        uint crc = uint.MaxValue; int consumed = 0;
        int Read(bool checksum = true)
        {
            cancellation.ThrowIfCancellationRequested();
            if (++consumed > 1_048_576) throw new ArchiveProblem("limit", "GZip 头部超过安全限额。");
            int value = input.ReadByte();
            if (value < 0) throw new ArchiveProblem("integrity", "GZip 头部不完整。");
            if (checksum) { crc ^= (byte)value; for (int bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320u : 0); }
            return value;
        }
        if (Read() != 0x1f || Read() != 0x8b || Read() != 8) throw new ArchiveProblem("format", "不支持此 GZip 压缩方法。");
        int flags = Read();
        if ((flags & 0xe0) != 0) throw new ArchiveProblem("format", "GZip 使用了不支持的头部标志。");
        for (int i = 0; i < 6; i++) Read();
        if ((flags & 4) != 0) { int size = Read() | (Read() << 8); for (int i = 0; i < size; i++) Read(); }
        if ((flags & 8) != 0) while (Read() != 0) { }
        if ((flags & 16) != 0) while (Read() != 0) { }
        if ((flags & 2) != 0)
        {
            ushort expected = (ushort)~crc;
            if ((Read(false) | (Read(false) << 8)) != expected) throw new ArchiveProblem("integrity", "GZip 头部校验失败。");
        }
    }

    public void Dispose()
    {
        try { DecodedStream?.Dispose(); }
        finally { foreach (var part in parts) part.Stream.Dispose(); guard.Dispose(); }
    }

    private sealed class MaterializedFile(string key, long size, long packed, DateTime modified) : IEntry
    {
        public CompressionType CompressionType => CompressionType.GZip;
        public DateTime? ArchivedTime => null;
        public long CompressedSize => packed;
        public long Crc => 0;
        public DateTime? CreatedTime => null;
        public string Key => key;
        public string? LinkTarget => null;
        public bool IsDirectory => false;
        public bool IsEncrypted => false;
        public bool IsSplitAfter => false;
        public bool IsSolid => false;
        public int VolumeIndexFirst => 0;
        public int VolumeIndexLast => 0;
        public DateTime? LastAccessedTime => null;
        public DateTime? LastModifiedTime => modified;
        public long Size => size;
        public int? Attrib => null;
        public IReaderOptions Options { get; } = new ReaderOptions();
    }
}
