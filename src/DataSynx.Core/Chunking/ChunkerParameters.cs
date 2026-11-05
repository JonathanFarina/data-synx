using System.Numerics;

namespace DataSynx.Core.Chunking;

/// <summary>
/// Content-defined chunking parameters. Together with <see cref="FormatVersion"/> they define where
/// chunk boundaries fall, so changing them changes every file's chunks: they are versioned and frozen.
/// </summary>
public sealed record ChunkerParameters
{
    /// <summary>Chunking format version (gear table + algorithm). Stored alongside data that depends on it.</summary>
    public const int FormatVersion = GearTable.Version;

    /// <summary>
    /// DataSynx v1 production parameters: min 512 KiB, average 2 MiB, max 8 MiB, normalisation level 2.
    /// See <c>docs/benchmarks/F-1.1-chunker.md</c> for the study behind these values.
    /// </summary>
    public static ChunkerParameters Default { get; } = new(512 * 1024, 2 * 1024 * 1024, 8 * 1024 * 1024, 2);

    /// <summary>Creates and validates a parameter set.</summary>
    /// <param name="minSize">Smallest chunk (except a file's final chunk). Must be at least 64 bytes.</param>
    /// <param name="averageSize">Target average size; must be a power of two between min and max.</param>
    /// <param name="maxSize">Largest chunk; a cut is forced here.</param>
    /// <param name="normalizationLevel">FastCDC normalisation level (0–3): higher concentrates sizes around the average.</param>
    public ChunkerParameters(int minSize, int averageSize, int maxSize, int normalizationLevel)
    {
        if (minSize < 64)
        {
            throw new ArgumentOutOfRangeException(nameof(minSize), minSize, "Minimum chunk size must be at least 64 bytes.");
        }

        if (!BitOperations.IsPow2(averageSize) || averageSize <= minSize || averageSize >= maxSize)
        {
            throw new ArgumentOutOfRangeException(nameof(averageSize), averageSize, "Average size must be a power of two strictly between min and max.");
        }

        if (maxSize > 64 * 1024 * 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSize), maxSize, "Maximum chunk size must not exceed 64 MiB.");
        }

        if (normalizationLevel is < 0 or > 3)
        {
            throw new ArgumentOutOfRangeException(nameof(normalizationLevel), normalizationLevel, "Normalisation level must be 0–3.");
        }

        var bits = BitOperations.Log2((uint)averageSize);
        if (bits - normalizationLevel < 1 || bits + normalizationLevel > 48)
        {
            throw new ArgumentOutOfRangeException(nameof(normalizationLevel), normalizationLevel, "Normalisation level incompatible with average size.");
        }

        MinSize = minSize;
        AverageSize = averageSize;
        MaxSize = maxSize;
        NormalizationLevel = normalizationLevel;
        MaskSmall = SpreadMask(bits + normalizationLevel);
        MaskLarge = SpreadMask(bits - normalizationLevel);
    }

    /// <summary>Smallest chunk size (bytes), except for a file's final chunk.</summary>
    public int MinSize { get; }

    /// <summary>Target average chunk size (bytes).</summary>
    public int AverageSize { get; }

    /// <summary>Largest chunk size (bytes).</summary>
    public int MaxSize { get; }

    /// <summary>FastCDC normalisation level.</summary>
    public int NormalizationLevel { get; }

    /// <summary>Harder mask (more bits) used before the average-size point.</summary>
    internal ulong MaskSmall { get; }

    /// <summary>Easier mask (fewer bits) used after the average-size point.</summary>
    internal ulong MaskLarge { get; }

    /// <summary>
    /// Builds a mask of <paramref name="bitCount"/> one-bits spread evenly over bits 63..16. The gear
    /// hash shifts left, so high bits summarise the most recent ~48 bytes (the sliding window).
    /// </summary>
    internal static ulong SpreadMask(int bitCount)
    {
        ulong mask = 0;
        for (var i = 0; i < bitCount; i++)
        {
            mask |= 1UL << (63 - (i * 48 / bitCount));
        }

        return mask;
    }
}
