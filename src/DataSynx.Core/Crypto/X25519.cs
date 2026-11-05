using NSec.Cryptography;

namespace DataSynx.Core.Crypto;

/// <summary>
/// An X25519 key pair for key agreement (sharing, device approval). The raw shared secret is never
/// exposed: <see cref="DeriveSharedKey"/> returns HKDF output for one labelled purpose.
/// </summary>
public sealed class X25519KeyPair : IDisposable
{
    /// <summary>Key size in bytes (public and private).</summary>
    public const int KeySize = 32;

    private readonly Key _key;

    private X25519KeyPair(Key key) => _key = key;

    /// <summary>Generates a new key pair.</summary>
    public static X25519KeyPair Generate() => new(Key.Create(KeyAgreementAlgorithm.X25519, new KeyCreationParameters { ExportPolicy = KeyExportPolicies.AllowPlaintextExport }));

    /// <summary>Loads a key pair from a 32-byte private key.</summary>
    public static X25519KeyPair FromPrivateKey(SecretBytes privateKey)
    {
        ArgumentNullException.ThrowIfNull(privateKey);
        if (privateKey.Length != KeySize)
        {
            throw new ArgumentException($"X25519 private keys are {KeySize} bytes.", nameof(privateKey));
        }

        return new(Key.Import(KeyAgreementAlgorithm.X25519, privateKey.Span, KeyBlobFormat.RawPrivateKey, new KeyCreationParameters { ExportPolicy = KeyExportPolicies.AllowPlaintextExport }));
    }

    /// <summary>The 32-byte public key.</summary>
    public byte[] PublicKey => _key.PublicKey.Export(KeyBlobFormat.RawPublicKey);

    /// <summary>Exports the private key (for wrapping under another key; never store it in plaintext).</summary>
    public SecretBytes ExportPrivateKey()
    {
        var secret = new SecretBytes(KeySize);
        if (!_key.TryExport(KeyBlobFormat.RawPrivateKey, secret.WritableSpan, out var written) || written != KeySize)
        {
            secret.Dispose();
            throw new InvalidOperationException("Could not export X25519 private key.");
        }

        return secret;
    }

    /// <summary>
    /// Agrees with <paramref name="peerPublicKey"/> and derives a key for one purpose with HKDF-SHA256.
    /// </summary>
    /// <exception cref="System.Security.Cryptography.CryptographicException">
    /// The peer key is malformed or low-order (the shared secret would be all zeros).
    /// </exception>
    public SecretBytes DeriveSharedKey(ReadOnlySpan<byte> peerPublicKey, ReadOnlySpan<byte> salt, KdfLabel label, ReadOnlySpan<byte> context = default, int length = 32)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(length, 16);
        if (peerPublicKey.Length != KeySize || !NSec.Cryptography.PublicKey.TryImport(KeyAgreementAlgorithm.X25519, peerPublicKey, KeyBlobFormat.RawPublicKey, out var peer) || peer is null)
        {
            throw new System.Security.Cryptography.CryptographicException("Invalid X25519 public key.");
        }

        using var shared = KeyAgreementAlgorithm.X25519.Agree(_key, peer)
            ?? throw new System.Security.Cryptography.CryptographicException("X25519 agreement failed (low-order public key).");
        var output = new SecretBytes(length);
        KeyDerivationAlgorithm.HkdfSha256.DeriveBytes(shared, salt, label.ToInfo(context), output.WritableSpan);
        return output;
    }

    /// <inheritdoc />
    public void Dispose() => _key.Dispose();
}
