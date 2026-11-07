using System.Buffers.Binary;
using DataSynx.Core.Crypto;

namespace DataSynx.Core.Accounts;

/// <summary>
/// Proof that whoever completes a recovery (forgotten password, F-3.5) holds the account master key: an Ed25519
/// signature by the account's identity key (which only the AMK unwraps) over
/// <c>"dsx/recover/v1\0" ‖ accountId ‖ SHA-256(challenge) ‖ kdfMemoryKiB(BE32) ‖ kdfIterations(BE32) ‖ kdfSalt(16)
/// ‖ SHA-256(new AuthKey) ‖ SHA-256(new AMK wrapped by password) ‖ SHA-256(new AMK wrapped by recovery key)</c>.
/// It binds the one-time challenge and every new value, so a captured request can't be replayed or altered.
/// </summary>
public static class RecoveryProof
{
    /// <summary>The message the client signs.</summary>
    public static byte[] Message(Guid accountId, string challenge, int kdfMemoryKiB, int kdfIterations, ReadOnlySpan<byte> kdfSalt,
        ReadOnlySpan<byte> newAuthKey, ReadOnlySpan<byte> wrappedAmkPassword, ReadOnlySpan<byte> wrappedAmkRecovery)
    {
        ArgumentNullException.ThrowIfNull(challenge);
        var id = new byte[16];
        _ = accountId.TryWriteBytes(id, bigEndian: true, out _);
        var kdf = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(kdf, kdfMemoryKiB);
        BinaryPrimitives.WriteInt32BigEndian(kdf.AsSpan(4), kdfIterations);
        return
        [
            .. "dsx/recover/v1\0"u8,
            .. id,
            .. Sha256.Hash(System.Text.Encoding.UTF8.GetBytes(challenge)).AsSpan(),
            .. kdf,
            .. kdfSalt,
            .. Sha256.Hash(newAuthKey).AsSpan(),
            .. Sha256.Hash(wrappedAmkPassword).AsSpan(),
            .. Sha256.Hash(wrappedAmkRecovery).AsSpan(),
        ];
    }

    /// <summary>Signs as the client, with the identity key unlocked by the recovery key.</summary>
    public static byte[] Sign(Ed25519KeyPair identity, Guid accountId, string challenge, int kdfMemoryKiB, int kdfIterations, ReadOnlySpan<byte> kdfSalt,
        ReadOnlySpan<byte> newAuthKey, ReadOnlySpan<byte> wrappedAmkPassword, ReadOnlySpan<byte> wrappedAmkRecovery)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return identity.Sign(Message(accountId, challenge, kdfMemoryKiB, kdfIterations, kdfSalt, newAuthKey, wrappedAmkPassword, wrappedAmkRecovery));
    }

    /// <summary>Verifies as the server, against the account's published identity key.</summary>
    public static bool Verify(ReadOnlySpan<byte> signature, ReadOnlySpan<byte> identityPublicKey, Guid accountId, string challenge, int kdfMemoryKiB, int kdfIterations,
        ReadOnlySpan<byte> kdfSalt, ReadOnlySpan<byte> newAuthKey, ReadOnlySpan<byte> wrappedAmkPassword, ReadOnlySpan<byte> wrappedAmkRecovery) =>
        identityPublicKey.Length == Ed25519KeyPair.PublicKeySize &&
        Ed25519KeyPair.Verify(identityPublicKey, Message(accountId, challenge, kdfMemoryKiB, kdfIterations, kdfSalt, newAuthKey, wrappedAmkPassword, wrappedAmkRecovery), signature);
}
