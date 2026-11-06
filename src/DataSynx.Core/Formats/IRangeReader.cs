namespace DataSynx.Core.Formats;

/// <summary>
/// Random access to a stored object by byte range: an HTTP range GET against a blob store, a file,
/// or memory. Pack readers use only this, so they work directly against cloud storage.
/// </summary>
public interface IRangeReader
{
    /// <summary>Total object length in bytes.</summary>
    long Length { get; }

    /// <summary>Fills <paramref name="destination"/> with bytes starting at <paramref name="offset"/>.</summary>
    ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default);
}

/// <summary>Range reader over an in-memory buffer.</summary>
public sealed class MemoryRangeReader(ReadOnlyMemory<byte> data) : IRangeReader
{
    /// <inheritdoc />
    public long Length => data.Length;

    /// <summary>Number of reads served (lets tests prove how many requests a reader makes).</summary>
    public int ReadCount { get; private set; }

    /// <inheritdoc />
    public ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (offset + destination.Length > data.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), "Range is beyond the end of the object.");
        }

        ReadCount++;
        data.Slice((int)offset, destination.Length).CopyTo(destination);
        return ValueTask.CompletedTask;
    }
}
