// SPDX-License-Identifier: MIT
namespace Ideorin.Archiver.Core;

/// <summary>Reads a TAR that has no end marker as if its two zero blocks were there.</summary>
internal sealed class ZeroTailStream(Stream inner) : Stream
{
    private const int Tail = 1024;
    private long position;
    public override long Length => inner.Length + Tail;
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
        int count;
        if (position < inner.Length)
        {
            inner.Position = position;
            count = inner.Read(buffer);
            if (count == 0) throw new EndOfStreamException("TAR 提前结束。");
        }
        else
        {
            count = (int)Math.Min(buffer.Length, Length - position);
            buffer[..count].Clear();
        }
        position += count;
        return count;
    }
    public override long Seek(long offset, SeekOrigin origin) => Position = checked(offset + origin switch
    {
        SeekOrigin.Begin => 0,
        SeekOrigin.Current => Position,
        SeekOrigin.End => Length,
        _ => throw new ArgumentOutOfRangeException(nameof(origin))
    });
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}