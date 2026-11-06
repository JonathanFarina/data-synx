namespace DataSynx.Storage.S3;

/// <summary>
/// Presents exactly <c>length</c> bytes of a source and fails if the source is shorter or longer. "Longer"
/// is detected before the final bytes are handed over (by peeking one byte ahead), so an upload that reads
/// this stream fails before the store can commit the object.
/// </summary>
internal sealed class ExactLengthStream(Stream source, long declared) : Stream
{
    private readonly long _length = declared;
    private long _remaining = declared;
    private bool _checkedEnd;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => _length;

    public override long Position
    {
        get => _length - _remaining;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (_remaining == 0)
        {
            CheckEnd(source.Read(stackalloc byte[1]));
            return 0;
        }

        var n = source.Read(buffer[..(int)Math.Min(buffer.Length, _remaining)]);
        return Account(n, () => source.Read(stackalloc byte[1]));
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_remaining == 0)
        {
            CheckEnd(await source.ReadAsync(new byte[1], cancellationToken).ConfigureAwait(false));
            return 0;
        }

        var n = await source.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _remaining)], cancellationToken).ConfigureAwait(false);
        if (n > 0 && _remaining - n == 0)
        {
            // Peek before handing over the last bytes.
            CheckEnd(await source.ReadAsync(new byte[1], cancellationToken).ConfigureAwait(false));
        }

        return Account(n, null);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private int Account(int n, Func<int>? peek)
    {
        if (n == 0)
        {
            throw new LengthMismatchException($"Source ended {_remaining} bytes early.");
        }

        _remaining -= n;
        if (_remaining == 0 && peek is not null)
        {
            CheckEnd(peek());
        }

        return n;
    }

    private void CheckEnd(int extra)
    {
        if (_checkedEnd)
        {
            return;
        }

        _checkedEnd = true;
        if (extra > 0)
        {
            throw new LengthMismatchException("Source is longer than the declared length.");
        }
    }

    /// <summary>The source wasn't exactly the declared length.</summary>
    internal sealed class LengthMismatchException : IOException
    {
        public LengthMismatchException(string message)
            : base(message)
        {
        }

        public LengthMismatchException()
        {
        }

        public LengthMismatchException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }
}
