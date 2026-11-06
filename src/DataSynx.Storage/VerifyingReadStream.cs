using DataSynx.Core.Crypto;

namespace DataSynx.Storage;

/// <summary>
/// For providers' server-side writes: presents a source as exactly <c>length</c> bytes and verifies them
/// <b>before handing over the final bytes</b>. It peeks one byte past the end (too long) and compares
/// SHA-256 + MD5 (wrong content). An upload reading this stream therefore fails before the store can
/// commit the object. Throws <see cref="BlobIntegrityException"/>.
/// </summary>
public sealed class VerifyingReadStream : Stream
{
    private readonly Stream _source;
    private readonly long _length;
    private readonly BlobChecksum? _expected;
    private readonly BlobChecksumHasher? _hasher;
    private long _remaining;
    private bool _verified;

    /// <summary>Wraps <paramref name="source"/>.</summary>
    /// <param name="source">The data.</param>
    /// <param name="length">Exact number of bytes expected.</param>
    /// <param name="expected">Checksum the bytes must match, or null to check length only.</param>
    public VerifyingReadStream(Stream source, long length, BlobChecksum? expected)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        _source = source;
        _length = length;
        _remaining = length;
        _expected = expected;
        _hasher = expected is null ? null : new BlobChecksumHasher();
    }

    /// <inheritdoc />
    public override bool CanRead => true;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override bool CanWrite => false;

    /// <inheritdoc />
    public override long Length => _length;

    /// <inheritdoc />
    public override long Position
    {
        get => _length - _remaining;
        set => throw new NotSupportedException();
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    /// <inheritdoc />
    public override int Read(Span<byte> buffer)
    {
        if (_remaining == 0)
        {
            Verify(() => _source.Read(new byte[1]));
            return 0;
        }

        var n = _source.Read(buffer[..(int)Math.Min(buffer.Length, _remaining)]);
        Account(buffer[..n]);
        if (_remaining == 0)
        {
            Verify(() => _source.Read(new byte[1]));
        }

        return n;
    }

    /// <inheritdoc />
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_remaining == 0)
        {
            var extra = await _source.ReadAsync(new byte[1], cancellationToken).ConfigureAwait(false);
            Verify(() => extra);
            return 0;
        }

        var n = await _source.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _remaining)], cancellationToken).ConfigureAwait(false);
        Account(buffer.Span[..n]);
        if (_remaining == 0)
        {
            var extra = await _source.ReadAsync(new byte[1], cancellationToken).ConfigureAwait(false);
            Verify(() => extra);
        }

        return n;
    }

    /// <inheritdoc />
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <inheritdoc />
    public override void Flush()
    {
    }

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hasher?.Dispose();
        }

        base.Dispose(disposing);
    }

    private void Account(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0)
        {
            throw new BlobIntegrityException($"Source ended {_remaining} bytes before the declared {_length}.");
        }

        _hasher?.Append(data);
        _remaining -= data.Length;
    }

    private void Verify(Func<int> peek)
    {
        if (_verified)
        {
            return;
        }

        _verified = true;
        if (peek() > 0)
        {
            throw new BlobIntegrityException($"Source is longer than the declared {_length} bytes.");
        }

        if (_expected is not null && !_hasher!.Finish().Matches(_expected))
        {
            throw new BlobIntegrityException("Source doesn't match the declared checksum.");
        }
    }
}
