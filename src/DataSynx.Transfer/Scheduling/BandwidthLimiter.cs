namespace DataSynx.Transfer.Scheduling;

/// <summary>
/// A bandwidth cap (sync-and-transfer.md §2.5): a token bucket shared by every transfer in one direction, with a burst
/// of a tenth of a second. Implemented as a virtual schedule (GCRA): each read or write books its bytes' share of time,
/// and waits until its slot comes. The rate can be changed (or the cap lifted, with 0) at any time.
/// </summary>
public sealed class BandwidthLimiter(long bytesPerSecond, TimeProvider? time = null)
{
    private static readonly TimeSpan Burst = TimeSpan.FromMilliseconds(100);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private long _rate = bytesPerSecond;
    private DateTimeOffset _next = DateTimeOffset.MinValue;

    /// <summary>The cap in bytes per second (0: no cap).</summary>
    public long BytesPerSecond
    {
        get
        {
            lock (_gate)
            {
                return _rate;
            }
        }

        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            lock (_gate)
            {
                _rate = value;
            }
        }
    }

    /// <summary>Waits until <paramref name="bytes"/> may be moved.</summary>
    public ValueTask WaitAsync(int bytes, CancellationToken cancellationToken = default)
    {
        TimeSpan wait;
        lock (_gate)
        {
            if (_rate <= 0 || bytes <= 0)
            {
                return ValueTask.CompletedTask;
            }

            var now = _time.GetUtcNow();
            var start = _next < now - Burst ? now - Burst : _next;
            _next = start + TimeSpan.FromSeconds((double)bytes / _rate);
            wait = start - now;
        }

        return wait <= TimeSpan.Zero ? ValueTask.CompletedTask : new ValueTask(Task.Delay(wait, _time, cancellationToken));
    }
}

/// <summary>A stream whose reads (or writes) wait for a <see cref="BandwidthLimiter"/> and are counted for the scheduler.</summary>
public sealed class ThrottledStream(Stream inner, BandwidthLimiter? limiter, Action<long>? moved = null, bool leaveOpen = false) : Stream
{
    private const int Slice = 64 * 1024;

    /// <inheritdoc />
    public override bool CanRead => inner.CanRead;

    /// <inheritdoc />
    public override bool CanSeek => inner.CanSeek;

    /// <inheritdoc />
    public override bool CanWrite => inner.CanWrite;

    /// <inheritdoc />
    public override long Length => inner.Length;

    /// <inheritdoc />
    public override long Position { get => inner.Position; set => inner.Position = value; }

    /// <inheritdoc />
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var slice = buffer.Length > Slice ? buffer[..Slice] : buffer;
        if (limiter is not null)
        {
            await limiter.WaitAsync(slice.Length, cancellationToken).ConfigureAwait(false);
        }

        var n = await inner.ReadAsync(slice, cancellationToken).ConfigureAwait(false);
        moved?.Invoke(n);
        return n;
    }

    /// <inheritdoc />
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <inheritdoc />
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        for (var at = 0; at < buffer.Length; at += Slice)
        {
            var slice = buffer.Slice(at, Math.Min(Slice, buffer.Length - at));
            if (limiter is not null)
            {
                await limiter.WaitAsync(slice.Length, cancellationToken).ConfigureAwait(false);
            }

            await inner.WriteAsync(slice, cancellationToken).ConfigureAwait(false);
            moved?.Invoke(slice.Length);
        }
    }

    /// <inheritdoc />
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    /// <inheritdoc />
    public override void Flush() => inner.Flush();

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

    /// <inheritdoc />
    public override void SetLength(long value) => inner.SetLength(value);

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing && !leaveOpen)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }
}
