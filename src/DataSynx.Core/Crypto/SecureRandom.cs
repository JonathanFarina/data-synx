using System.Security.Cryptography;

namespace DataSynx.Core.Crypto;

/// <summary>The only source of randomness for security purposes (GUARDRAILS G1.3): the OS CSPRNG.</summary>
public static class SecureRandom
{
    /// <summary>Fills <paramref name="destination"/> with cryptographically secure random bytes.</summary>
    public static void Fill(Span<byte> destination) => RandomNumberGenerator.Fill(destination);

    /// <summary>Returns <paramref name="count"/> random bytes (not secret: for nonces, salts and IDs).</summary>
    public static byte[] GetBytes(int count) => RandomNumberGenerator.GetBytes(count);
}

/// <summary>Constant-time operations (GUARDRAILS G1.8).</summary>
public static class ConstantTime
{
    /// <summary>
    /// Compares two byte sequences in time that depends only on their length. Use for MACs, tags,
    /// tokens and verifiers.
    /// </summary>
    public static bool Equals(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right) =>
        CryptographicOperations.FixedTimeEquals(left, right);
}
