using DataSynx.Core.Crypto;

namespace DataSynx.Keys;

/// <summary>
/// Keys derived from the account password: Argon2id(password, salt) → 64 bytes → HKDF into the
/// <see cref="AuthKey"/> (sent to the server, which stores only a peppered hash) and the
/// <see cref="Kek"/> (wraps the AMK; never leaves the device). See encryption.md §2.
/// </summary>
public sealed class PasswordKeys : IDisposable
{
    private PasswordKeys(SecretBytes authKey, SecretBytes kek)
    {
        AuthKey = authKey;
        Kek = kek;
    }

    /// <summary>Authenticates the client to the server. Not usable to decrypt anything.</summary>
    public SecretBytes AuthKey { get; }

    /// <summary>Wraps the account master key.</summary>
    internal SecretBytes Kek { get; }

    /// <summary>Derives both keys. Takes ~0.2 s with default parameters by design.</summary>
    public static PasswordKeys Derive(string password, ReadOnlySpan<byte> salt, Argon2idParameters parameters)
    {
        using var stretched = Argon2id.DeriveKey(password, salt, parameters, 64);
        return new PasswordKeys(Hkdf.DeriveKey(stretched, [], KdfLabels.Auth), Hkdf.DeriveKey(stretched, [], KdfLabels.PasswordKek));
    }

    /// <summary>Creates a new random salt for an account or password change.</summary>
    public static byte[] NewSalt() => SecureRandom.GetBytes(Argon2id.SaltSize);

    /// <inheritdoc />
    public void Dispose()
    {
        AuthKey.Dispose();
        Kek.Dispose();
    }
}
