using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DataSynx.Core.Crypto;

/// <summary>
/// Time-based one-time passwords (RFC 6238 over RFC 4226 HOTP) with HMAC-SHA1, 30-second steps: what every
/// authenticator app supports. SHA-1 is fine here: HOTP relies on HMAC's PRF property, not on collision resistance.
/// </summary>
public static class Totp
{
    /// <summary>Step length in seconds.</summary>
    public const int StepSeconds = 30;

    /// <summary>Recommended secret size in bytes (RFC 4226 §4: at least 128 bits; 160 matches SHA-1).</summary>
    public const int SecretSize = 20;

    /// <summary>The step number for a Unix time.</summary>
    public static long Step(long unixSeconds) => Math.DivRem(unixSeconds, StepSeconds, out var rem) - (rem < 0 ? 1 : 0);

    /// <summary>The code for <paramref name="step"/>, zero-padded to <paramref name="digits"/> (6–8).</summary>
    public static string Code(SecretBytes secret, long step, int digits = 6)
    {
        ArgumentNullException.ThrowIfNull(secret);
        ArgumentOutOfRangeException.ThrowIfLessThan(digits, 6);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(digits, 8);
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);
        Span<byte> mac = stackalloc byte[20];
#pragma warning disable CA5350 // RFC 6238/4226 mandate HMAC-SHA1 for interoperable TOTP; its security rests on HMAC as a PRF, which SHA-1 still provides.
        HMACSHA1.HashData(secret.Span, counter, mac);
#pragma warning restore CA5350
        var offset = mac[19] & 0x0f;
        var binary = (BinaryPrimitives.ReadInt32BigEndian(mac.Slice(offset, 4)) & 0x7fffffff) % (int)Math.Pow(10, digits);
        return binary.ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(digits, '0');
    }

    /// <summary>
    /// Finds which step in <c>[step − window, step + window]</c> produced <paramref name="code"/>, comparing in constant
    /// time. Returns the matching step, or null. Callers must refuse steps already used (replay).
    /// </summary>
    public static long? Match(SecretBytes secret, string? code, long step, int window = 1, int digits = 6)
    {
        if (code is null || code.Length != digits || !code.All(char.IsAsciiDigit))
        {
            return null;
        }

        long? found = null;
        var given = System.Text.Encoding.ASCII.GetBytes(code);
        for (var s = step - window; s <= step + window; s++)
        {
            if (ConstantTime.Equals(System.Text.Encoding.ASCII.GetBytes(Code(secret, s, digits)), given))
            {
                found ??= s; // keep checking the rest so timing doesn't reveal which step matched
            }
        }

        return found;
    }
}
