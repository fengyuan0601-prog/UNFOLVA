using System.Text;

namespace Ideorin.Archiver.Core;

/// <summary>Validates the materialized TAR through its end marker and padding, including PAX size overrides.</summary>
internal static class TarBoundary
{
    /// <summary>True when the stream starts with a TAR header (its checksum matches). Leaves the position at the start.</summary>
    public static bool StartsWithHeader(Stream input)
    {
        byte[] header = new byte[512];
        input.Position = 0;
        int length = input.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        input.Position = 0;
        if (length < 512 || header.All(b => b == 0)) return false;
        try { return ChecksumMatches(header); } catch (ArchiveProblem) { return false; }
    }

    private static bool ChecksumMatches(byte[] header)
    {
        long checksum = Number(header.AsSpan(148, 8), binary: false);
        int unsignedSum = 0, signedSum = 0;
        for (int i = 0; i < 512; i++) { unsignedSum += i is >= 148 and < 156 ? 32 : header[i]; signedSum += i is >= 148 and < 156 ? 32 : (sbyte)header[i]; }
        return checksum == unsignedSum || checksum == signedSum;
    }

    /// <param name="missingEnd">The TAR stops cleanly after an entry but has no end marker. Some tools write such files,
    /// and one cut off exactly between entries looks the same, so callers tell the user.</param>
    public static int Validate(Stream input, int maxEntries, CancellationToken cancellation, out bool missingEnd)
    {
        missingEnd = false;
        byte[] header = new byte[512]; long? globalSize = null, localSize = null;
        bool localOverride = false, pendingMetadata = false; int entries = 0, metadataChain = 0; long headers = 0;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            if (input.Position == input.Length && entries > 0 && !pendingMetadata) { missingEnd = true; return entries; }
            if (input.Length - input.Position < 512) throw Invalid();
            input.ReadExactly(header);
            if (header.All(b => b == 0))
            {
                // The standard asks for two zero blocks; some tools write one. Whatever follows must still be zero.
                byte[] tail = new byte[131072]; int read;
                while ((read = input.Read(tail)) != 0)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (tail.AsSpan(0, read).IndexOfAnyExcept((byte)0) >= 0) throw Invalid();
                }
                if (pendingMetadata) throw Invalid();
                return entries;
            }
            if (!ChecksumMatches(header)) throw Invalid();
            if (++headers > 4L * maxEntries + 32) throw new ArchiveProblem("limit", "TAR 头部数量超过本次安全限额。");
            long size = Number(header.AsSpan(124, 12)); byte kind = header[156];
            if (kind == 'S') throw new ArchiveProblem("format", "此版本不读取 GNU 稀疏 TAR 条目。");
            bool metadata = kind is (byte)'x' or (byte)'g' or (byte)'L' or (byte)'K';
            if (metadata)
            {
                pendingMetadata = true;
                if (++metadataChain > 128) throw new ArchiveProblem("limit", "TAR 连续扩展头超过安全限额。");
                if (size > (kind is (byte)'L' or (byte)'K' ? 32768 : 65536)) throw new ArchiveProblem("limit", "TAR 扩展头超过安全限额。");
                // Match the decoder: a global header replaces the pending local metadata snapshot.
                if (kind == 'g') { localSize = null; localOverride = false; }
            }
            else
            {
                if (++entries > maxEntries) throw new ArchiveProblem("limit", "TAR 条目数超过本次安全限额。");
                size = localOverride ? localSize ?? size : globalSize ?? size;
                localSize = null; localOverride = false;
                pendingMetadata = false; metadataChain = 0;
            }
            long padded = checked(((size + 511) / 512) * 512);
            if (padded > input.Length - input.Position) throw Invalid();
            if (kind is (byte)'x' or (byte)'g')
            {
                byte[] records = new byte[(int)size]; input.ReadExactly(records);
                ParsePax(records, (key, value) =>
                {
                    if (key.StartsWith("GNU.sparse", StringComparison.Ordinal)) throw new ArchiveProblem("format", "此版本不读取 GNU 稀疏 TAR 条目。");
                    if (key != "size") return;
                    long? parsed = value.Length == 0 ? null : long.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : throw Invalid();
                    if (kind == 'g') globalSize = parsed; else { localSize = parsed; localOverride = true; }
                }, cancellation);
                input.Seek(padded - size, SeekOrigin.Current);
            }
            else input.Seek(padded, SeekOrigin.Current);
        }
    }

    private static long Number(ReadOnlySpan<byte> field, bool binary = true)
    {
        long value = 0;
        if (binary && (field[0] & 0x80) != 0)
        {
            if ((field[0] & 0x40) != 0) throw Invalid();
            for (int i = 0; i < field.Length; i++) value = checked(value * 256 + (i == 0 ? field[i] & 0x7f : field[i]));
            return value;
        }
        bool ended = false, started = false;
        foreach (byte digit in field)
        {
            if (digit is 0 or (byte)' ') { if (started) ended = true; continue; }
            if (ended || digit is < (byte)'0' or > (byte)'7') throw Invalid();
            started = true; value = checked(value * 8 + digit - '0');
        }
        return value;
    }

    private static void ParsePax(byte[] bytes, Action<string, string> apply, CancellationToken cancellation)
    {
        int offset = 0;
        while (offset < bytes.Length)
        {
            cancellation.ThrowIfCancellationRequested();
            int space = Array.IndexOf(bytes, (byte)' ', offset);
            if (space <= offset || space - offset > 10) throw Invalid();
            if (!int.TryParse(Encoding.ASCII.GetString(bytes, offset, space - offset), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int count) || count <= space - offset + 2 || count > bytes.Length - offset) throw Invalid();
            int end = offset + count;
            if (bytes[end - 1] != '\n') throw Invalid();
            int equal = Array.IndexOf(bytes, (byte)'=', space + 1, end - space - 2);
            if (equal <= space + 1) throw Invalid();
            apply(Encoding.UTF8.GetString(bytes, space + 1, equal - space - 1), Encoding.UTF8.GetString(bytes, equal + 1, end - equal - 2));
            offset = end;
        }
    }
    private static ArchiveProblem Invalid() => new("integrity", "TAR 内容不完整或已损坏，或结束标记后仍有额外内容。");
}
