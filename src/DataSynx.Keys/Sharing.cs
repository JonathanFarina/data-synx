using DataSynx.Core.Crypto;
using DataSynx.Core.Formats;

namespace DataSynx.Keys;

/// <summary>A signed share grant plus the node key sealed to its recipient: what the server stores and relays.</summary>
/// <param name="Grant">Canonical grant encoding (<see cref="ShareGrant.Encode"/>).</param>
/// <param name="Signature">Granter's Ed25519 signature over the grant.</param>
/// <param name="SealedNodeKey">The node key sealed to the recipient's X25519 identity key.</param>
public sealed record SealedShare(byte[] Grant, byte[] Signature, byte[] SealedNodeKey);

/// <summary>
/// Sharing a node with another account (encryption.md §4.7, §6.1). The node key is sealed to the
/// recipient: X25519 with a fresh ephemeral key, HKDF ("dsx/share/seal/v1", salt = ephemeral ‖
/// recipient public keys, context = grant hash), then AES-256-GCM with AAD binding the grant hash. A
/// sealed key can't be moved to another grant, and only the recipient can open it.
/// </summary>
public static class ShareSeal
{
    /// <summary>Sealed node-key format version.</summary>
    public const byte Version = 1;

    /// <summary>Sealed node-key size.</summary>
    public const int SealedSize = 1 + 32 + Aes256Gcm.Overhead + 32;

    /// <summary>Signs a grant and seals <paramref name="node"/>'s key to the recipient.</summary>
    /// <param name="granter">The sharing account's identity signing key.</param>
    /// <param name="node">The node being shared (must match the grant's node, kind and generation).</param>
    /// <param name="grant">The grant. Its fingerprint must match the recipient keys.</param>
    /// <param name="recipientAgreementPublicKey">Recipient's pinned X25519 identity public key.</param>
    /// <param name="recipientSigningPublicKey">Recipient's pinned Ed25519 identity public key.</param>
    public static SealedShare Create(Ed25519KeyPair granter, NodeKey node, ShareGrant grant, ReadOnlySpan<byte> recipientAgreementPublicKey, ReadOnlySpan<byte> recipientSigningPublicKey)
    {
        ArgumentNullException.ThrowIfNull(granter);
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(grant);
        if (grant.NodeId != node.NodeId || grant.NodeIsFolder != (node.Kind == NodeKind.Folder) || grant.NodeKeyGeneration != node.Generation)
        {
            throw new ArgumentException("The grant doesn't describe this node key.", nameof(grant));
        }

        if (!ConstantTime.Equals(grant.RecipientKeyFingerprint, ShareGrant.IdentityFingerprint(recipientAgreementPublicKey, recipientSigningPublicKey)))
        {
            throw new ArgumentException("The grant's fingerprint doesn't match the recipient's keys.", nameof(grant));
        }

        var encoded = grant.Encode();
        var signature = ShareGrant.Sign(granter, encoded);
        using var ephemeral = X25519KeyPair.Generate();
        return new SealedShare(encoded, signature, SealWith(ephemeral, node.Key, ShareGrant.Hash(encoded), recipientAgreementPublicKey));
    }

    /// <summary>
    /// Accepts a share as its recipient: checks the granter's signature, that the grant names this
    /// account and keys and hasn't expired, then opens the node key.
    /// </summary>
    /// <param name="recipient">This account's keys.</param>
    /// <param name="share">The share as relayed by the server.</param>
    /// <param name="granterSigningPublicKey">The granter's pinned Ed25519 identity public key.</param>
    /// <param name="now">Current time, for expiry.</param>
    /// <exception cref="InvalidDataException">Bad signature, wrong recipient, or expired.</exception>
    /// <exception cref="KeyUnwrapException">The sealed key doesn't open for this grant and recipient.</exception>
    public static (ShareGrant Grant, NodeKey NodeKey) Accept(AccountKeys recipient, SealedShare share, ReadOnlySpan<byte> granterSigningPublicKey, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(recipient);
        ArgumentNullException.ThrowIfNull(share);
        var grant = ShareGrant.Verify(granterSigningPublicKey, share.Grant, share.Signature);
        var ownFingerprint = ShareGrant.IdentityFingerprint(recipient.IdentityAgreement.PublicKey, recipient.IdentitySigning.PublicKey);
        if (grant.RecipientAccountId != recipient.AccountId || !ConstantTime.Equals(grant.RecipientKeyFingerprint, ownFingerprint))
        {
            throw new InvalidDataException("This share was made for another account or another identity key.");
        }

        if (grant.IsExpired(now))
        {
            throw new InvalidDataException("This share has expired.");
        }

        var key = Open(recipient.IdentityAgreement, ShareGrant.Hash(share.Grant), share.SealedNodeKey);
        return (grant, NodeKey.FromMaterial(grant.NodeId, grant.NodeIsFolder ? NodeKind.Folder : NodeKind.File, grant.NodeKeyGeneration, key));
    }

    /// <summary>Seal with a given ephemeral key: golden vectors only.</summary>
    internal static byte[] SealWith(X25519KeyPair ephemeral, SecretBytes nodeKey, Hash256 grantHash, ReadOnlySpan<byte> recipientPublicKey)
    {
        if (recipientPublicKey.Length != X25519KeyPair.KeySize)
        {
            throw new ArgumentException("Invalid recipient public key.", nameof(recipientPublicKey));
        }

        var ephemeralPublic = ephemeral.PublicKey;
        using var key = ephemeral.DeriveSharedKey(recipientPublicKey, [.. ephemeralPublic, .. recipientPublicKey], KdfLabels.ShareSeal, grantHash.AsSpan());
        var output = new byte[SealedSize];
        output[0] = Version;
        ephemeralPublic.CopyTo(output, 1);
        Aes256Gcm.Seal(key, nodeKey.Span, Aad(grantHash), output.AsSpan(33));
        return output;
    }

    internal static SecretBytes Open(X25519KeyPair recipient, Hash256 grantHash, ReadOnlySpan<byte> sealedKey)
    {
        if (sealedKey.Length != SealedSize || sealedKey[0] != Version)
        {
            throw new KeyUnwrapException("Unrecognised sealed share key.");
        }

        var ephemeralPublic = sealedKey.Slice(1, 32);
        SecretBytes key;
        try
        {
            key = recipient.DeriveSharedKey(ephemeralPublic, [.. ephemeralPublic, .. recipient.PublicKey], KdfLabels.ShareSeal, grantHash.AsSpan());
        }
        catch (System.Security.Cryptography.CryptographicException ex)
        {
            throw new KeyUnwrapException("Invalid sealed share key.", ex);
        }

        using (key)
        {
            if (!Aes256Gcm.TryOpenSecret(key, sealedKey[33..], Aad(grantHash), out var nodeKey))
            {
                throw new KeyUnwrapException("The share key wasn't sealed to this recipient for this grant.");
            }

            return nodeKey;
        }
    }

    private static byte[] Aad(Hash256 grantHash) => [Version, .. "dsx/share/seal/v1\0"u8, .. grantHash.AsSpan()];
}
