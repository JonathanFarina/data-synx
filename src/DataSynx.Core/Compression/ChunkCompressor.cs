using ZstdSharp;

namespace DataSynx.Core.Compression;

/// <summary>
/// Compresses chunks with zstd, keeping the result only when it saves at least
/// <see cref="MinimumSavingPercent"/>% (docs/architecture/storage-and-multicloud.md §1.3).
/// Already-compressed data (JPEG, video, archives) is detected cheaply with a fast probe.
/// </summary>
/// <remarks>Not thread-safe: use one instance per pipeline worker.</remarks>
public sealed class ChunkCompressor : IDisposable
{
    /// <summary>zstd level used for chunks (DataSynx v1).</summary>
    public const int DefaultLevel = 3;

    /// <summary>Compressed output is kept only if it is at least this much smaller.</summary>
    public const int MinimumSavingPercent = 5;

    /// <summary>Bytes compressed by the incompressibility probe.</summary>
    public const int ProbeSize = 64 * 1024;

    /// <summary>The probe must save at least this much for full compression to be attempted.</summary>
    public const int ProbeMinimumSavingPercent = 3;

    private readonly Compressor _compressor;
    private readonly Compressor _probe;
    private byte[] _probeBuffer = [];
    private bool _disposed;

    /// <summary>Creates a compressor.</summary>
    /// <param name="level">zstd level (1–19); defaults to <see cref="DefaultLevel"/>.</param>
    public ChunkCompressor(int level = DefaultLevel)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(level, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(level, 19);
        _compressor = new Compressor(level);
        _probe = new Compressor(1);
    }

    /// <summary>Number of inputs rejected by the probe without full compression (diagnostics/tests).</summary>
    public long ProbeRejections { get; private set; }

    /// <summary>Destination size that is always large enough for <see cref="TryCompress"/>.</summary>
    public static int MaxOutputLength(int inputLength) => inputLength;

    /// <summary>
    /// Compresses <paramref name="input"/> into <paramref name="destination"/> if that saves at least
    /// <see cref="MinimumSavingPercent"/>%.
    /// </summary>
    /// <returns><c>true</c> and the compressed length, or <c>false</c> when the chunk should be stored uncompressed.</returns>
    public bool TryCompress(ReadOnlySpan<byte> input, Span<byte> destination, out int written)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        written = 0;
        if (input.Length < 64)
        {
            return false; // frame overhead exceeds any possible saving
        }

        if (input.Length >= 2 * ProbeSize && LooksIncompressible(input[..ProbeSize]))
        {
            ProbeRejections++;
            return false;
        }

        // Only accept output that meets the saving threshold: give zstd exactly that much room.
        var limit = input.Length - (int)Math.Ceiling(input.Length * MinimumSavingPercent / 100.0);
        if (destination.Length < limit)
        {
            throw new ArgumentException($"Destination must be at least {nameof(MaxOutputLength)}(input) bytes.", nameof(destination));
        }

        return _compressor.TryWrap(input, destination[..limit], out written);
    }

    /// <summary>Fast check: does a level-1 compression of <paramref name="sample"/> save at least 3%?</summary>
    public bool LooksIncompressible(ReadOnlySpan<byte> sample)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var needed = Compressor.GetCompressBound(sample.Length);
        if (_probeBuffer.Length < needed)
        {
            _probeBuffer = new byte[needed];
        }

        var size = _probe.Wrap(sample, _probeBuffer);
        return size > sample.Length * (100 - ProbeMinimumSavingPercent) / 100;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (!_disposed)
        {
            _compressor.Dispose();
            _probe.Dispose();
            _disposed = true;
        }
    }
}
