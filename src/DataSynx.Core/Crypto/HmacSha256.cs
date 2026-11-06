using System.Security.Cryptography;

namespace DataSynx.Core.Crypto;

/// <summary>HMAC-SHA256 with a <see cref="SecretBytes"/> key and constant-time verification.</summary>
public static class HmacSha256
{
    /// <summary>MAC size in bytes.</summary>
    public const int Size = 32;

    /// <summary>Computes the MAC of <paramref name="data"/>.</summary>
    public static byte[] Compute(SecretBytes key, ReadOnlySpan<byte> data)
    {
        ArgumentNullException.ThrowIfNull(key);
        return HMACSHA256.HashData(key.Span, data);
    }

    /// <summary>Checks a MAC in constant time.</summary>
    public static bool Verify(SecretBytes key, ReadOnlySpan<byte> data, ReadOnlySpan<byte> mac)
    {
        ArgumentNullException.ThrowIfNull(key);
        Span<byte> expected = stackalloc byte[Size];
        HMACSHA256.HashData(key.Span, data, expected);
        return mac.Length == Size && ConstantTime.Equals(expected, mac);
    }
}
