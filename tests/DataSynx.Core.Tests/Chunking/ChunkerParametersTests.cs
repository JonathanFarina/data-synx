using System.Numerics;
using DataSynx.Core.Chunking;

namespace DataSynx.Core.Tests.Chunking;

public sealed class ChunkerParametersTests
{
    [Fact]
    public void Default_parameters_are_the_documented_v1_values()
    {
        var p = ChunkerParameters.Default;
        Assert.Equal((512 * 1024, 2 * 1024 * 1024, 8 * 1024 * 1024, 2), (p.MinSize, p.AverageSize, p.MaxSize, p.NormalizationLevel));
        Assert.Equal(1, ChunkerParameters.FormatVersion);
    }

    [Theory]
    [InlineData(21, 2)]
    [InlineData(10, 0)]
    [InlineData(10, 3)]
    public void Masks_have_expected_bit_counts(int bits, int nc)
    {
        var p = new ChunkerParameters(64, 1 << bits, 4 << bits, nc);
        Assert.Equal(bits + nc, BitOperations.PopCount(p.MaskSmall));
        Assert.Equal(bits - nc, BitOperations.PopCount(p.MaskLarge));
        Assert.Equal(0UL, (p.MaskSmall | p.MaskLarge) & 0xFFFF); // only window bits (63..16)
    }

    [Theory]
    [InlineData(63, 1024, 4096, 2)]          // min too small
    [InlineData(256, 1000, 4096, 2)]         // avg not a power of two
    [InlineData(2048, 1024, 4096, 2)]        // avg <= min
    [InlineData(256, 4096, 4096, 2)]         // avg >= max
    [InlineData(256, 1024, 128 << 20, 2)]    // max too large
    [InlineData(256, 1024, 4096, 4)]         // normalisation out of range
    public void Invalid_parameters_are_rejected(int min, int avg, int max, int nc) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new ChunkerParameters(min, avg, max, nc));
}
