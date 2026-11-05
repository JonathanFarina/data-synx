namespace DataSynx.Core.Tests;

/// <summary>Deterministic pseudo-random test data (xorshift64*), identical to the Python reference generator.</summary>
public static class TestData
{
    public static byte[] Bytes(ulong seed, int length)
    {
        var data = new byte[length];
        Fill(seed, data);
        return data;
    }

    public static void Fill(ulong seed, Span<byte> destination)
    {
        var x = seed;
        Span<byte> word = stackalloc byte[8];
        for (var i = 0; i < destination.Length; i += 8)
        {
            x ^= x >> 12;
            x ^= x << 25;
            x ^= x >> 27;
            BitConverter.TryWriteBytes(word, x * 0x2545F4914F6CDD1DUL);
            word[..Math.Min(8, destination.Length - i)].CopyTo(destination[i..]);
        }
    }
}

/// <summary>A read-only stream of deterministic data that is generated on the fly (never held in memory).</summary>
public sealed class GeneratedStream(ulong seed, long length) : Stream
{
    private ulong _state = seed;
    private long _position;
    private readonly byte[] _word = new byte[8];
    private int _wordUsed = 8;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => length;
    public override long Position { get => _position; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var n = (int)Math.Min(buffer.Length, length - _position);
        for (var i = 0; i < n; i++)
        {
            if (_wordUsed == 8)
            {
                _state ^= _state >> 12;
                _state ^= _state << 25;
                _state ^= _state >> 27;
                BitConverter.TryWriteBytes(_word, _state * 0x2545F4914F6CDD1DUL);
                _wordUsed = 0;
            }

            buffer[i] = _word[_wordUsed++];
        }

        _position += n;
        return n;
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Read(buffer.Span));
}

/// <summary>Wraps a stream and returns at most a varying, small number of bytes per read.</summary>
public sealed class TricklingStream(Stream inner, int seed) : Stream
{
    private readonly Random _rng = new(seed);

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, Math.Min(count, _rng.Next(1, 70_000)));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        await inner.ReadAsync(buffer[..Math.Min(buffer.Length, _rng.Next(1, 70_000))], cancellationToken).ConfigureAwait(false);
}
