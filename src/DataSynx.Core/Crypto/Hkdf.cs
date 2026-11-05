using System.Security.Cryptography;

namespace DataSynx.Core.Crypto;

/// <summary>HKDF-SHA256 (RFC 5869) key derivation using registered <see cref="KdfLabel"/>s only.</summary>
public static class Hkdf
{
    /// <summary>Derives a key from <paramref name="inputKey"/> for one purpose.</summary>
    /// <param name="inputKey">Input keying material.</param>
    /// <param name="salt">Optional salt (empty means HKDF's default of zeros).</param>
    /// <param name="label">Registered purpose label.</param>
    /// <param name="context">Optional per-use context appended to the label (e.g. a chunk ID).</param>
    /// <param name="length">Output length in bytes (default 32).</param>
    public static SecretBytes DeriveKey(SecretBytes inputKey, ReadOnlySpan<byte> salt, KdfLabel label, ReadOnlySpan<byte> context = default, int length = 32)
    {
        ArgumentNullException.ThrowIfNull(inputKey);
        ArgumentOutOfRangeException.ThrowIfLessThan(length, 16);
        var output = new SecretBytes(length);
        DeriveRaw(inputKey.Span, salt, label.ToInfo(context), output.WritableSpan);
        return output;
    }

    /// <summary>Raw HKDF with arbitrary info bytes: test vectors and X25519 derivation only.</summary>
    internal static void DeriveRaw(ReadOnlySpan<byte> inputKey, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> info, Span<byte> output) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, inputKey, output, salt, info);

    /// <summary>Raw HKDF-Extract (PRK): test vectors only.</summary>
    internal static void ExtractRaw(ReadOnlySpan<byte> inputKey, ReadOnlySpan<byte> salt, Span<byte> prk) =>
        HKDF.Extract(HashAlgorithmName.SHA256, inputKey, salt, prk);
}
