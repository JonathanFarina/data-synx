using DataSynx.Core.Crypto;

namespace DataSynx.Keys;

/// <summary>What a wrapped key is for. Part of the authenticated context, so purposes can't be swapped.</summary>
public enum WrapPurpose : byte
{
    /// <summary>Account master key wrapped by the password KEK.</summary>
    AmkByPassword = 1,

    /// <summary>Account master key wrapped by the recovery KEK.</summary>
    AmkByRecovery = 2,

    /// <summary>Identity X25519 private key wrapped by the AMK.</summary>
    IdentityAgreementByAmk = 3,

    /// <summary>Identity Ed25519 private key wrapped by the AMK.</summary>
    IdentitySigningByAmk = 4,

    /// <summary>Root folder key wrapped by the AMK.</summary>
    RootFolderByAmk = 5,

    /// <summary>Folder key wrapped by its parent folder's key.</summary>
    FolderByParent = 6,

    /// <summary>File key wrapped by its parent folder's key.</summary>
    FileByParent = 7,

    /// <summary>A shared file or folder's key wrapped by a public link's KEK (wrapper = link ID).</summary>
    NodeByLink = 8,
}

/// <summary>
/// Wrapped key record v1 (docs/architecture/encryption.md §4.6):
/// <c>version(1) ‖ nonce(12) ‖ ciphertext(32) ‖ tag(16)</c> = 61 bytes, AES-256-GCM, with
/// AAD = <c>version ‖ "dsx/wrap/v1" ‖ 0x00 ‖ purpose(1) ‖ subjectId(16) ‖ generation(1) ‖ wrapperId(16)</c>.
/// The AAD binds a wrapped key to what it is, whose key it is, which generation, and what wraps it.
/// </summary>
public static class KeyWrap
{
    /// <summary>Format version.</summary>
    public const byte Version = 1;

    /// <summary>Size of every wrapped 32-byte key.</summary>
    public const int WrappedSize = 1 + Aes256Gcm.Overhead + 32;

    private static readonly byte[] Label = "dsx/wrap/v1\0"u8.ToArray();

    /// <summary>Wraps a 32-byte key.</summary>
    public static byte[] Wrap(SecretBytes wrappingKey, SecretBytes key, WrapPurpose purpose, Guid subjectId, byte generation, Guid wrapperId)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length != 32)
        {
            throw new ArgumentException("Only 32-byte keys are wrapped.", nameof(key));
        }

        var output = new byte[WrappedSize];
        output[0] = Version;
        Aes256Gcm.Seal(wrappingKey, key.Span, Aad(purpose, subjectId, generation, wrapperId), output.AsSpan(1));
        return output;
    }

    /// <summary>Unwraps a key; the context must match exactly what was used when wrapping.</summary>
    /// <exception cref="KeyUnwrapException">Wrong key, wrong context, unknown version or tampered data.</exception>
    public static SecretBytes Unwrap(SecretBytes wrappingKey, ReadOnlySpan<byte> wrapped, WrapPurpose purpose, Guid subjectId, byte generation, Guid wrapperId)
    {
        if (wrapped.Length != WrappedSize || wrapped[0] != Version)
        {
            throw new KeyUnwrapException("Unrecognised wrapped-key format.");
        }

        if (!Aes256Gcm.TryOpenSecret(wrappingKey, wrapped[1..], Aad(purpose, subjectId, generation, wrapperId), out var key))
        {
            throw new KeyUnwrapException();
        }

        return key;
    }

    private static byte[] Aad(WrapPurpose purpose, Guid subjectId, byte generation, Guid wrapperId)
    {
        var aad = new byte[1 + Label.Length + 1 + 16 + 1 + 16];
        var s = aad.AsSpan();
        s[0] = Version;
        Label.CopyTo(s[1..]);
        var p = 1 + Label.Length;
        s[p++] = (byte)purpose;
        Ids.Write(subjectId, s.Slice(p, 16));
        p += 16;
        s[p++] = generation;
        Ids.Write(wrapperId, s.Slice(p, 16));
        return aad;
    }
}

/// <summary>Binary encoding of IDs in key formats: RFC 4122 big-endian GUID bytes.</summary>
internal static class Ids
{
    public static void Write(Guid id, Span<byte> destination)
    {
        if (!id.TryWriteBytes(destination, bigEndian: true, out var written) || written != 16)
        {
            throw new InvalidOperationException("Could not encode ID.");
        }
    }

    public static byte[] Bytes(Guid id)
    {
        var b = new byte[16];
        Write(id, b);
        return b;
    }
}
