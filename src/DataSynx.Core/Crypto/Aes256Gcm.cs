using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;

namespace DataSynx.Core.Crypto;

/// <summary>
/// AES-256-GCM authenticated encryption with a 96-bit nonce and 128-bit tag, supported on every
/// DataSynx platform. The nonce is always generated here from the CSPRNG and can't be supplied by
/// callers, so nonce reuse is impossible through this API (GUARDRAILS G1.5).
/// Sealed format: <c>nonce (12) ‖ ciphertext ‖ tag (16)</c>.
/// </summary>
public static class Aes256Gcm
{
    /// <summary>Key size in bytes.</summary>
    public const int KeySize = 32;

    /// <summary>Nonce size in bytes.</summary>
    public const int NonceSize = 12;

    /// <summary>Tag size in bytes.</summary>
    public const int TagSize = 16;

    /// <summary>Bytes added by <see cref="Seal"/> on top of the plaintext.</summary>
    public const int Overhead = NonceSize + TagSize;

    static Aes256Gcm()
    {
        if (!AesGcm.IsSupported)
        {
            throw new PlatformNotSupportedException("AES-GCM is not supported on this platform.");
        }
    }

    /// <summary>Encrypts and authenticates <paramref name="plaintext"/> and <paramref name="associatedData"/>.</summary>
    /// <param name="key">32-byte key.</param>
    /// <param name="plaintext">Data to encrypt.</param>
    /// <param name="associatedData">Data that is authenticated but not encrypted (e.g. a header and ID).</param>
    /// <param name="destination">At least <c>plaintext.Length + Overhead</c> bytes.</param>
    /// <returns>Bytes written.</returns>
    public static int Seal(SecretBytes key, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData, Span<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(key);
        var total = plaintext.Length + Overhead;
        if (destination.Length < total)
        {
            throw new ArgumentException($"Destination needs {total} bytes.", nameof(destination));
        }

        var nonce = destination[..NonceSize];
        SecureRandom.Fill(nonce);
        SealWithNonce(key, nonce, plaintext, associatedData, destination.Slice(NonceSize, plaintext.Length), destination.Slice(NonceSize + plaintext.Length, TagSize));
        return total;
    }

    /// <summary>Verifies and decrypts data produced by <see cref="Seal"/>.</summary>
    /// <param name="key">32-byte key.</param>
    /// <param name="sealedData">Nonce ‖ ciphertext ‖ tag.</param>
    /// <param name="associatedData">Must equal the value used when sealing.</param>
    /// <param name="plaintext">At least <c>sealedData.Length - Overhead</c> bytes.</param>
    /// <param name="written">Plaintext length on success.</param>
    /// <returns><c>false</c> if the data, tag or associated data fails authentication; the output is then zeroed.</returns>
    public static bool TryOpen(SecretBytes key, ReadOnlySpan<byte> sealedData, ReadOnlySpan<byte> associatedData, Span<byte> plaintext, out int written)
    {
        ArgumentNullException.ThrowIfNull(key);
        written = 0;
        if (sealedData.Length < Overhead)
        {
            return false;
        }

        var length = sealedData.Length - Overhead;
        if (plaintext.Length < length)
        {
            throw new ArgumentException($"Plaintext buffer needs {length} bytes.", nameof(plaintext));
        }

        if (!TryOpenWithNonce(key, sealedData[..NonceSize], sealedData.Slice(NonceSize, length), sealedData[^TagSize..], associatedData, plaintext[..length]))
        {
            return false;
        }

        written = length;
        return true;
    }

    /// <summary>
    /// Like <see cref="TryOpen"/>, but decrypts straight into new <see cref="SecretBytes"/> so key
    /// material never passes through an ordinary array.
    /// </summary>
    public static bool TryOpenSecret(SecretBytes key, ReadOnlySpan<byte> sealedData, ReadOnlySpan<byte> associatedData, [NotNullWhen(true)] out SecretBytes? plaintext)
    {
        plaintext = null;
        if (sealedData.Length < Overhead)
        {
            return false;
        }

        var secret = new SecretBytes(sealedData.Length - Overhead);
        if (!TryOpen(key, sealedData, associatedData, secret.WritableSpan, out _))
        {
            secret.Dispose();
            return false;
        }

        plaintext = secret;
        return true;
    }

    /// <summary>Raw encryption with a caller-supplied nonce: test vectors only (internal by design).</summary>
    internal static void SealWithNonce(SecretBytes key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData, Span<byte> ciphertext, Span<byte> tag)
    {
        CheckKey(key);
        using var gcm = new AesGcm(key.Span, TagSize);
        gcm.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);
    }

    /// <summary>Raw decryption with an explicit nonce: test vectors only (internal by design).</summary>
    internal static bool TryOpenWithNonce(SecretBytes key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> tag, ReadOnlySpan<byte> associatedData, Span<byte> plaintext)
    {
        CheckKey(key);
        using var gcm = new AesGcm(key.Span, TagSize);
        try
        {
            gcm.Decrypt(nonce, ciphertext, tag, plaintext, associatedData);
            return true;
        }
        catch (AuthenticationTagMismatchException)
        {
            CryptographicOperations.ZeroMemory(plaintext);
            return false;
        }
    }

    private static void CheckKey(SecretBytes key)
    {
        if (key.Length != KeySize)
        {
            throw new ArgumentException($"AES-256-GCM keys are {KeySize} bytes.", nameof(key));
        }
    }
}
