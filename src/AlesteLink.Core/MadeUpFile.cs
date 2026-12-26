namespace AlesteLink.Core;

/// <summary>Contents that cannot be compressed and are the same each time, to measure the speed without a disk of the PC.</summary>
public sealed class MadeUpFile(long length) : Stream
{
    private static readonly byte[] Block = Make();
    private long _position;

    private static byte[] Make()
    {
        byte[] block = new byte[(1 << 20) + 7]; // so that no two megabytes begin alike
        new Random(47110).NextBytes(block);
        return block;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        int start = (int)(_position % Block.Length);
        count = (int)Math.Min(Math.Min(count, Block.Length - start), length - _position);
        Array.Copy(Block, start, buffer, offset, count);
        _position += count;
        return count;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => length;
    public override long Position { get => _position; set => _position = value; }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
