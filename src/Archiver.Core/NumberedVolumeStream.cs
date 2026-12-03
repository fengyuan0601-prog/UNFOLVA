// SPDX-License-Identifier: MIT
namespace Ideorin.Archiver.Core;

internal sealed class NumberedVolumeStream : Stream
{
    private readonly FileStream[] volumes;
    private readonly long[] offsets;
    private long position;

    public NumberedVolumeStream(IEnumerable<FileStream> streams)
    {
        volumes = streams.ToArray();
        offsets = new long[volumes.Length + 1];
        for (int i = 0; i < volumes.Length; i++)
        {
            if (volumes[i].Length == 0) throw new ArchiveProblem("volume", "发现空分卷。");
            offsets[i + 1] = checked(offsets[i] + volumes[i].Length);
        }
    }

    public override long Length => offsets[^1];
    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Position
    {
        get => position;
        set => position = value >= 0 ? value : throw new IOException("无法在流的起点之前读取。");
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (position >= Length || buffer.IsEmpty) return 0;
        int index = Array.BinarySearch(offsets, position);
        if (index < 0) index = ~index - 1;
        var stream = volumes[index];
        stream.Position = position - offsets[index];
        int count = stream.Read(buffer);
        if (count == 0) throw new EndOfStreamException("分卷提前结束。");
        position += count;
        return count;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        long start = origin switch
        {
            SeekOrigin.Begin => 0,
            SeekOrigin.Current => Position,
            SeekOrigin.End => Length,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        return Position = checked(start + offset);
    }

    public override void Flush() {}
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
