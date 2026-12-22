using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Ideorin.Archiver.Core;

/// <summary>Validates and materializes one outer compression layer before any user output is committed.</summary>
internal sealed class ArchiveSource : IDisposable
{
    public string Path { get; }
    public ArchiveItem? SingleFile { get; }
    public bool RequiresTar { get; }
    public int? TarEntries { get; private set; }
    /// <summary>The TAR has no end marker, so it may have been cut off.</summary>
    public bool MissingEnd { get; private set; }
    public FileStream? DecodedStream { get; }
    private readonly SafeOutput guard;
    private readonly List<(string Path, FileStream Stream)> parts;
    private ArchiveSource(string path, SafeOutput guard, string originalPath, FileStream original, ArchiveItem? singleFile = null,
        bool requiresTar = false, FileStream? decodedStream = null, int? tarEntries = null, bool missingEnd = false)
    {
        MissingEnd = missingEnd;
        Path = path; this.guard = guard; SingleFile = singleFile; RequiresTar = requiresTar;
        DecodedStream = decodedStream; TarEntries = tarEntries; parts = [(originalPath, original)];
    }

    public NativeArchive OpenArchive(ArchiveRequest request, string engine, CancellationToken cancellation)
    {
        var first = parts[0];
        Stream input = DecodedStream ?? first.Stream;
        Span<byte> header = stackalloc byte[8];
        input.Position = 0;
        int length = input.ReadAtLeast(header, header.Length, false);
        input.Position = 0;
        var format = RequiresTar ? NativeArchive.Format.Tar
            : length >= 6 && header[..6].SequenceEqual(new byte[] { 0x37, 0x7a, 0xbc, 0xaf, 0x27, 0x1c }) ? NativeArchive.Format.SevenZip
            : length == 8 && header.SequenceEqual(new byte[] { 0x52, 0x61, 0x72, 0x21, 0x1a, 0x07, 0x01, 0x00 }) ? NativeArchive.Format.Rar5
            : length >= 7 && header[..7].SequenceEqual(new byte[] { 0x52, 0x61, 0x72, 0x21, 0x1a, 0x07, 0x00 }) ? NativeArchive.Format.Rar
            : length >= 2 && header[0] == 'P' && header[1] == 'K' ? NativeArchive.Format.Zip
            : NativeArchive.Format.Tar;
        if (format == NativeArchive.Format.Tar && !RequiresTar)
        {
            // An empty TAR is all zeros and has no header to recognise.
            if (!first.Path.EndsWith(".tar", StringComparison.OrdinalIgnoreCase) && !TarBoundary.StartsWithHeader(input))
                throw new ArchiveProblem("format", "无法识别此文件：它不是启匣支持的压缩包，或文件已损坏。");
            TarEntries = TarBoundary.Validate(input, request.MaxEntries, cancellation, out bool missingEnd);
            MissingEnd = missingEnd;
        }
        // The decoder expects an end marker; supply the one the file lacks.
        if (MissingEnd) input = new ZeroTailStream(input);
        if (format == NativeArchive.Format.SevenZip && Regex.Match(first.Path, @"^(.*\.7z\.)(0+\d)$", RegexOptions.IgnoreCase) is { Success: true } numeric)
        {
            for (int index = 2; ; index++)
            {
                cancellation.ThrowIfCancellationRequested();
                string next = numeric.Groups[1].Value + index.ToString(new string('0', numeric.Groups[2].Length), System.Globalization.CultureInfo.InvariantCulture);
                if (!File.Exists(next)) break;
                parts.Add((next, guard.OpenSourceFile(next)));
            }
            if (parts.Count > 1) input = new NumberedVolumeStream(parts.Select(p => p.Stream));
        }
        string name = System.IO.Path.GetFileName(first.Path);
        var rarPart = Regex.Match(name, @"^(.*)\.part\d+\.rar$", RegexOptions.IgnoreCase);
        var rarPattern = new Regex(rarPart.Success
            ? "^" + Regex.Escape(rarPart.Groups[1].Value) + @"\.part\d+\.rar$"
            : "^" + Regex.Escape(System.IO.Path.GetFileNameWithoutExtension(name)) + @"\.[r-z]\d{2}$", RegexOptions.IgnoreCase);
        Stream? OpenVolume(string volume)
        {
            if (volume.Length > 255 || volume != System.IO.Path.GetFileName(volume) || !rarPattern.IsMatch(volume))
                return null;
            var existing = parts.FindIndex(part => System.IO.Path.GetFileName(part.Path).Equals(volume, StringComparison.OrdinalIgnoreCase));
            if (existing >= 0) return parts[existing].Stream;
            string next = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(first.Path)!, volume);
            if (!File.Exists(next)) return null;
            var stream = guard.OpenSourceFile(next);
            parts.Add((next, stream));
            return stream;
        }
        return new NativeArchive(engine, name, format, input, request.Password, request.CodePage, cancellation,
            format is NativeArchive.Format.Rar or NativeArchive.Format.Rar5 ? OpenVolume : null);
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
        Action<WorkerEvent> emit, CancellationToken cancellation, TaskRecovery recovery, bool reuseDecoded = true)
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
        // Named TARs must hold a TAR. A plain .gz is one file. A plain .bz2, .xz or .zst is a TAR if it holds one, otherwise one file.
        bool SingleFile(Stream decoded) => codec == "gzip" ? !ArchiveFormats.IsGzipTar(source)
            : !ArchiveFormats.IsCompressedTar(source) && !TarBoundary.StartsWithHeader(decoded);
        string cacheFolder = DecodedCache.Folder(System.IO.Path.GetTempPath()), cacheName = DecodedCache.Name(codec, source, input);
        if (reuseDecoded && DecodedCache.TryOpen(cacheFolder, cacheName) is { } cached)
        {
            output = cached;
            if (cached.Length > maxBytes) throw new ArchiveProblem("limit", "外层解压数据超过本次安全限额。");
            int? cachedEntries = null;
            bool usable = true, cachedMissingEnd = false, cachedSingle = SingleFile(cached);
            cached.Position = 0;
            // The TAR boundaries are checked again, as on every decoding; an entry that fails is decoded afresh.
            if (!cachedSingle)
                try { cachedEntries = TarBoundary.Validate(cached, maxEntries, cancellation, out cachedMissingEnd); }
                catch (ArchiveProblem ex) when (ex.Code != "limit") { usable = false; }
            if (usable)
            {
                ArchiveItem? cachedEntry = cachedSingle ? new ArchiveItem(0, ArchiveFormats.SingleOutputName(source), cached.Length, input.Length, false, false,
                    File.GetLastWriteTime(input.SafeFileHandle), false) : null;
                cached.Position = 0;
                return new(System.IO.Path.Combine(cacheFolder, cacheName), guard, source, input, cachedEntry, requiresTar: !cachedSingle, cached, cachedEntries, cachedMissingEnd);
            }
            cached.Dispose(); output = null;
            input.Position = 0;
        }
        // Decoded in the cache folder under a recovery-tracked temporary name; kept under its cache name once validated.
        using var scratch = SafeOutput.ExistingDirectory(cacheFolder);
        temp = System.IO.Path.Combine(scratch.Root, ".ideorin-" + Guid.NewGuid().ToString("N") + ".partial");
            long count;
            int? tarEntries = null;
            bool missingEnd = false, singleFile;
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
                if (codec == "gzip") ValidateGzipHeader(input, cancellation);
                DecodeWithEngine(enginePath, codec, source, Copy, cancellation);
                output.Flush(); count = output.Length;
                singleFile = SingleFile(output);
                if (!singleFile) { output.Position = 0; tarEntries = TarBoundary.Validate(output, maxEntries, cancellation, out missingEnd); }
            }
            ArchiveItem? entry = singleFile ? new ArchiveItem(0, ArchiveFormats.SingleOutputName(source), count, input.Length, false, false,
                File.GetLastWriteTime(input.SafeFileHandle), false) : null;
            if (count <= DecodedCache.MaxBytes && DecodedCache.Keep(output, scratch.Root, cacheName)) temp = System.IO.Path.Combine(scratch.Root, cacheName);
            output.Position = 0;
            // Keep validated bytes and the original package pinned through extraction, including overwrite conflicts.
            return new(temp, guard, source, input, entry, requiresTar: !singleFile, output, tarEntries, missingEnd);
        }
        catch { try { output?.Dispose(); input?.Dispose(); } finally { guard.Dispose(); } throw; }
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

}
