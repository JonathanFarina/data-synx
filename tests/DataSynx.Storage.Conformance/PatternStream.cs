namespace DataSynx.Storage.Conformance;

/// <summary>
/// Deterministic pseudo-random content of any length without holding it in memory. Seekable on
/// request (ticket uploads need it for retries); byte i depends only on (seed, i).
/// </summary>
public sealed class PatternStream(ulong seed, long length, bool seekable = true) : Stream
{
    private long _position;

    public override bool CanRead => true;

    public override bool CanSeek => seekable;

    public override bool CanWrite => false;

    public override long Length => seekable ? length : throw new NotSupportedException();

    public override long Position
    {
        get => _position;
        set
        {
            if (!seekable)
            {
                throw new NotSupportedException();
            }

            _position = value;
        }
    }

    /// <summary>The whole content as an array (small lengths only).</summary>
    public static byte[] Bytes(ulong seed, int length)
    {
        var b = new byte[length];
        new PatternStream(seed, length).ReadExactly(b);
        return b;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var n = (int)Math.Min(buffer.Length, length - _position);
        if (n <= 0)
        {
            return 0;
        }

        for (var i = 0; i < n; i++)
        {
            buffer[i] = At(_position + i);
        }

        _position += n;
        return n;
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromResult(Read(buffer.Span));

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Task.FromResult(Read(buffer, offset, count));

    public override long Seek(long offset, SeekOrigin origin)
    {
        if (!seekable)
        {
            throw new NotSupportedException();
        }

        _position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            _ => length + offset,
        };
        return _position;
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private byte At(long i)
    {
        // SplitMix64 of (seed, word index), one byte per lane.
        var z = seed + (0x9E3779B97F4A7C15UL * (ulong)((i >> 3) + 1));
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        z ^= z >> 31;
        return (byte)(z >> (int)((i & 7) * 8));
    }
}
