using DataSynx.Core.Crypto;

namespace DataSynx.Core.Tests.Crypto;

public sealed class SecretBytesTests
{
    [Fact]
    public void Dispose_zeroes_the_memory()
    {
        var secret = SecretBytes.Random(64);
        var buffer = secret.BufferForTests;
        Assert.Contains(buffer, b => b != 0);
        secret.Dispose();
        Assert.All(buffer, b => Assert.Equal(0, b));
        Assert.Throws<ObjectDisposedException>(() => secret.Span.Length);
    }

    [Fact]
    public void ToString_never_reveals_content()
    {
        using var secret = SecretBytes.CopyOf([0xDE, 0xAD, 0xBE, 0xEF]);
        Assert.Equal("SecretBytes(4 bytes)", secret.ToString());
        Assert.DoesNotContain("DE", secret.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Random_secrets_differ_and_compare_in_constant_time()
    {
        using var a = SecretBytes.Random(32);
        using var b = SecretBytes.Random(32);
        Assert.False(a.FixedTimeEquals(b.Span));
        Assert.True(a.FixedTimeEquals(a.Span.ToArray()));
        Assert.False(a.FixedTimeEquals(a.Span[..31]));
    }
}
