using NSec.Cryptography;

namespace DataSynx.Core.Crypto;

/// <summary>An Ed25519 signing key pair (share grants, version authorship, device identity).</summary>
public sealed class Ed25519KeyPair : IDisposable
{
    /// <summary>Private key (seed) size in bytes.</summary>
    public const int PrivateKeySize = 32;

    /// <summary>Public key size in bytes.</summary>
    public const int PublicKeySize = 32;

    /// <summary>Signature size in bytes.</summary>
    public const int SignatureSize = 64;

    private readonly Key _key;

    private Ed25519KeyPair(Key key) => _key = key;

    /// <summary>Generates a new key pair.</summary>
    public static Ed25519KeyPair Generate() => new(Key.Create(SignatureAlgorithm.Ed25519, new KeyCreationParameters { ExportPolicy = KeyExportPolicies.AllowPlaintextExport }));

    /// <summary>Loads a key pair from a 32-byte private key (seed).</summary>
    public static Ed25519KeyPair FromPrivateKey(SecretBytes privateKey)
    {
        ArgumentNullException.ThrowIfNull(privateKey);
        if (privateKey.Length != PrivateKeySize)
        {
            throw new ArgumentException($"Ed25519 private keys are {PrivateKeySize} bytes.", nameof(privateKey));
        }

        return new(Key.Import(SignatureAlgorithm.Ed25519, privateKey.Span, KeyBlobFormat.RawPrivateKey, new KeyCreationParameters { ExportPolicy = KeyExportPolicies.AllowPlaintextExport }));
    }

    /// <summary>The 32-byte public key.</summary>
    public byte[] PublicKey => _key.PublicKey.Export(KeyBlobFormat.RawPublicKey);

    /// <summary>Exports the private key (for wrapping under another key; never store it in plaintext).</summary>
    public SecretBytes ExportPrivateKey()
    {
        var secret = new SecretBytes(PrivateKeySize);
        if (!_key.TryExport(KeyBlobFormat.RawPrivateKey, secret.WritableSpan, out var written) || written != PrivateKeySize)
        {
            secret.Dispose();
            throw new InvalidOperationException("Could not export Ed25519 private key.");
        }

        return secret;
    }

    /// <summary>Signs <paramref name="data"/> (deterministic, RFC 8032).</summary>
    public byte[] Sign(ReadOnlySpan<byte> data) => SignatureAlgorithm.Ed25519.Sign(_key, data);

    /// <summary>Verifies a signature. Returns <c>false</c> (never throws) for malformed keys or signatures.</summary>
    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        if (publicKey.Length != PublicKeySize || signature.Length != SignatureSize)
        {
            return false;
        }

        return NSec.Cryptography.PublicKey.TryImport(SignatureAlgorithm.Ed25519, publicKey, KeyBlobFormat.RawPublicKey, out var key)
            && key is not null
            && SignatureAlgorithm.Ed25519.Verify(key, data, signature);
    }

    /// <inheritdoc />
    public void Dispose() => _key.Dispose();
}
