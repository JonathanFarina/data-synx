using DataSynx.Core.Crypto;

namespace DataSynx.Core.Accounts;

/// <summary>
/// Proof of key ownership at registration: an Ed25519 signature by the new account's identity key over
/// <c>"dsx/register/v1\0" ‖ accountId ‖ UTF-8(normalised email) ‖ 0x00 ‖ identity X25519 public ‖ identity Ed25519 public ‖ rootFolderId</c>
/// (IDs as 16-byte big-endian UUIDs). It stops anyone registering someone else's public keys as their own (the
/// key directory publishes them) and binds the keys to this account and address.
/// </summary>
public static class RegistrationProof
{
    /// <summary>The message the client signs.</summary>
    public static byte[] Message(Guid accountId, string normalizedEmail, ReadOnlySpan<byte> x25519Public, ReadOnlySpan<byte> ed25519Public, Guid rootFolderId)
    {
        ArgumentNullException.ThrowIfNull(normalizedEmail);
        return
        [
            .. "dsx/register/v1\0"u8,
            .. Id(accountId),
            .. System.Text.Encoding.UTF8.GetBytes(normalizedEmail),
            0,
            .. x25519Public,
            .. ed25519Public,
            .. Id(rootFolderId),
        ];
    }

    /// <summary>Signs as the client.</summary>
    public static byte[] Sign(Ed25519KeyPair identity, Guid accountId, string normalizedEmail, ReadOnlySpan<byte> x25519Public, Guid rootFolderId)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return identity.Sign(Message(accountId, normalizedEmail, x25519Public, identity.PublicKey, rootFolderId));
    }

    /// <summary>Verifies as the server.</summary>
    public static bool Verify(ReadOnlySpan<byte> signature, Guid accountId, string normalizedEmail, ReadOnlySpan<byte> x25519Public, ReadOnlySpan<byte> ed25519Public, Guid rootFolderId) =>
        ed25519Public.Length == Ed25519KeyPair.PublicKeySize &&
        Ed25519KeyPair.Verify(ed25519Public, Message(accountId, normalizedEmail, x25519Public, ed25519Public, rootFolderId), signature);

    private static byte[] Id(Guid id)
    {
        var b = new byte[16];
        _ = id.TryWriteBytes(b, bigEndian: true, out _);
        return b;
    }
}
