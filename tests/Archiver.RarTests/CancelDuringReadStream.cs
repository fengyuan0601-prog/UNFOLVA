using SharpCompress.Readers;

internal sealed class CancelDuringReadStream(IReader reader) : Stream
{
    public int Reads { get; private set; }
    public override int Read(byte[] buffer, int offset, int count)
    {
        Reads++;
        if (Reads > 5) return 0;
        reader.Cancel();
        int length = Math.Min(count, 4096);
        Array.Clear(buffer, offset, length);
        return length;
    }
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => 20_480;
    public override long Position { get; set; }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
