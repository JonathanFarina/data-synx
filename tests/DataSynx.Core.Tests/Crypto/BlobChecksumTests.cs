using DataSynx.Core.Crypto;

namespace DataSynx.Core.Tests.Crypto;

public sealed class BlobChecksumTests
{
    [Fact]
    public void Known_answers()
    {
        // FIPS 180-2 / RFC 1321 "abc" vectors; empty-input MD5 as used in Content-MD5.
        var c = BlobChecksum.Compute("abc"u8);
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", Convert.ToHexStringLower(c.Sha256));
        Assert.Equal("900150983cd24fb0d6963f7d28e17f72", Convert.ToHexStringLower(c.Md5));
        Assert.Equal("1B2M2Y8AsgTpgAmY7PhCfg==", BlobChecksum.Compute([]).Md5Base64);
    }

    [Fact]
    public async Task Streaming_matches_one_shot()
    {
        var data = new byte[3_000_001];
        new Random(5).NextBytes(data);
        var (streamed, length) = await BlobChecksum.ComputeAsync(new MemoryStream(data), TestContext.Current.CancellationToken);
        Assert.Equal(data.Length, length);
        Assert.True(streamed.Matches(BlobChecksum.Compute(data)));
        data[0] ^= 1;
        Assert.False(streamed.Matches(BlobChecksum.Compute(data)));
    }

    [Fact]
    public void Validate_checks_sizes()
    {
        Assert.Throws<ArgumentException>(() => new BlobChecksum(new byte[31], new byte[16]).Validate());
        Assert.Throws<ArgumentException>(() => new BlobChecksum(new byte[32], new byte[15]).Validate());
    }
}
