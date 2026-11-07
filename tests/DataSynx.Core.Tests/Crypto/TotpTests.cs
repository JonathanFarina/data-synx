using System.Text;
using DataSynx.Core.Crypto;
using DataSynx.Core.Text;

namespace DataSynx.Core.Tests.Crypto;

public sealed class TotpTests
{
    private static SecretBytes RfcSecret() => SecretBytes.CopyOf(Encoding.ASCII.GetBytes("12345678901234567890"));

    // RFC 6238 Appendix B, SHA-1 column (8 digits).
    [Theory]
    [InlineData(59L, "94287082")]
    [InlineData(1111111109L, "07081804")]
    [InlineData(1111111111L, "14050471")]
    [InlineData(1234567890L, "89005924")]
    [InlineData(2000000000L, "69279037")]
    [InlineData(20000000000L, "65353130")]
    public void Matches_the_RFC_6238_vectors(long unixSeconds, string expected)
    {
        using var secret = RfcSecret();
        Assert.Equal(expected, Totp.Code(secret, Totp.Step(unixSeconds), digits: 8));
    }

    // RFC 4226 Appendix D (HOTP, 6 digits, counters 0–9).
    [Theory]
    [InlineData(0, "755224")]
    [InlineData(1, "287082")]
    [InlineData(5, "254676")]
    [InlineData(9, "520489")]
    public void Matches_the_RFC_4226_vectors(long counter, string expected)
    {
        using var secret = RfcSecret();
        Assert.Equal(expected, Totp.Code(secret, counter));
    }

    [Fact]
    public void Accepts_one_step_of_drift_either_way_and_reports_the_step()
    {
        using var secret = RfcSecret();
        const long step = 1000;
        Assert.Equal(step, Totp.Match(secret, Totp.Code(secret, step), step));
        Assert.Equal(step - 1, Totp.Match(secret, Totp.Code(secret, step - 1), step));
        Assert.Equal(step + 1, Totp.Match(secret, Totp.Code(secret, step + 1), step));
        Assert.Null(Totp.Match(secret, Totp.Code(secret, step - 2), step));
        Assert.Null(Totp.Match(secret, Totp.Code(secret, step + 2), step));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("12345a")]
    [InlineData("１２３４５６")] // full-width digits
    public void Refuses_malformed_codes(string? code)
    {
        using var secret = RfcSecret();
        Assert.Null(Totp.Match(secret, code, 1000));
    }

    [Fact]
    public void Steps_floor_towards_negative_infinity()
    {
        Assert.Equal(0, Totp.Step(29));
        Assert.Equal(1, Totp.Step(30));
        Assert.Equal(-1, Totp.Step(-1));
    }

    // RFC 4648 §10.
    [Theory]
    [InlineData("", "")]
    [InlineData("f", "MY")]
    [InlineData("fo", "MZXQ")]
    [InlineData("foo", "MZXW6")]
    [InlineData("foob", "MZXW6YQ")]
    [InlineData("fooba", "MZXW6YTB")]
    [InlineData("foobar", "MZXW6YTBOI")]
    public void Base32_matches_RFC_4648(string input, string expected) => Assert.Equal(expected, Base32.Encode(Encoding.ASCII.GetBytes(input)));
}
