using System.Text;
using DataSynx.Core.Crypto;

namespace DataSynx.Core.Tests.Crypto;

public sealed class HmacSha256Tests
{
    // RFC 4231 test cases 1 and 2 (HMAC-SHA-256).
    [Theory]
    [InlineData("0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b", "Hi There", "b0344c61d8db38535ca8afceaf0bf12b881dc200c9833da726e9376c2e32cff7")]
    [InlineData("4a656665", "what do ya want for nothing?", "5bdcc146bf60754e6a042426089575c75a003f089d2739839dec58b964ec3843")]
    public void Rfc4231_vectors_match(string keyHex, string data, string macHex)
    {
        using var key = SecretBytes.CopyOf(Convert.FromHexString(keyHex));
        var bytes = Encoding.ASCII.GetBytes(data);
        Assert.Equal(Convert.FromHexString(macHex), HmacSha256.Compute(key, bytes));
        Assert.True(HmacSha256.Verify(key, bytes, Convert.FromHexString(macHex)));
    }

    [Fact]
    public void Rfc4231_case_6_key_longer_than_block_size()
    {
        using var key = SecretBytes.CopyOf(Enumerable.Repeat((byte)0xaa, 131).ToArray());
        Assert.Equal(
            Convert.FromHexString("60e431591ee0b67f0d8a26aacbf5b77f8e0bc6213728c5140546040f0ee37f54"),
            HmacSha256.Compute(key, "Test Using Larger Than Block-Size Key - Hash Key First"u8));
    }

    [Fact]
    public void Verify_rejects_wrong_or_truncated_macs()
    {
        using var key = SecretBytes.Random(32);
        var mac = HmacSha256.Compute(key, "x"u8);
        var flipped = (byte[])mac.Clone();
        flipped[31] ^= 1;
        Assert.False(HmacSha256.Verify(key, "x"u8, flipped));
        Assert.False(HmacSha256.Verify(key, "x"u8, mac.AsSpan(0, 16)));
        Assert.False(HmacSha256.Verify(key, "y"u8, mac));
    }
}
