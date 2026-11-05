using ZstdSharp;

namespace DataSynx.Core.Compression;

/// <summary>
/// Decompresses chunks produced by <see cref="ChunkCompressor"/>. The caller always knows the exact
/// plaintext length (from the manifest), so output is bounded and anything else is rejected.
/// </summary>
/// <remarks>Not thread-safe: use one instance per pipeline worker.</remarks>
public sealed class ChunkDecompressor : IDisposable
{
    private readonly Decompressor _decompressor = new();
    private bool _disposed;

    /// <summary>Decompresses into <paramref name="destination"/>, which must be exactly the original length.</summary>
    /// <exception cref="InvalidDataException">The data is corrupt or doesn't decompress to exactly that length.</exception>
    public void Decompress(ReadOnlySpan<byte> compressed, Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ulong declared;
        try
        {
            declared = Decompressor.GetDecompressedSize(compressed);
        }
        catch (ZstdException ex)
        {
            throw new InvalidDataException("Corrupt compressed chunk.", ex);
        }

        if (declared != (ulong)destination.Length)
        {
            throw new InvalidDataException($"Compressed chunk declares {declared} bytes; expected {destination.Length}.");
        }

        int written;
        try
        {
            if (!_decompressor.TryUnwrap(compressed, destination, out written))
            {
                throw new InvalidDataException("Compressed chunk is larger than declared.");
            }
        }
        catch (ZstdException ex)
        {
            throw new InvalidDataException("Corrupt compressed chunk.", ex);
        }

        if (written != destination.Length)
        {
            throw new InvalidDataException($"Compressed chunk produced {written} bytes; expected {destination.Length}.");
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (!_disposed)
        {
            _decompressor.Dispose();
            _disposed = true;
        }
    }
}
