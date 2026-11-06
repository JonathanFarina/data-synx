using System.Buffers.Binary;
using DataSynx.Core.Crypto;

namespace DataSynx.Core.Formats;

/// <summary>A share recipient's role: what they may do.</summary>
public enum ShareRole : byte
{
    /// <summary>Read only.</summary>
    Viewer = 1,

    /// <summary>Read and write.</summary>
    Editor = 2,
}

/// <summary>
/// A share grant v1 (encryption.md §4.7): the owner's signed statement that a recipient may access a
/// node. Signed with the granter's Ed25519 identity key, so the server and every client can check it
/// without any secret keys. The node key itself travels separately, sealed to the recipient
/// (<c>DataSynx.Keys.ShareSeal</c>), with this grant's hash as AAD.
/// </summary>
/// <param name="ShareId">Share ID.</param>
/// <param name="NodeId">Shared file or folder.</param>
/// <param name="NodeIsFolder">Whether the node is a folder.</param>
/// <param name="NodeKeyGeneration">Generation of the node key being shared.</param>
/// <param name="Role">Viewer or Editor.</param>
/// <param name="CanReshare">Whether the recipient may share onward.</param>
/// <param name="GranterAccountId">Account that signed the grant.</param>
/// <param name="RecipientAccountId">Account the grant is for.</param>
/// <param name="RecipientKeyFingerprint">Fingerprint of the recipient's identity keys the grant was made for (see <see cref="IdentityFingerprint"/>).</param>
/// <param name="CreatedAt">Creation time (millisecond precision).</param>
/// <param name="ExpiresAt">Optional expiry (millisecond precision).</param>
public sealed record ShareGrant(
    Guid ShareId,
    Guid NodeId,
    bool NodeIsFolder,
    byte NodeKeyGeneration,
    ShareRole Role,
    bool CanReshare,
    Guid GranterAccountId,
    Guid RecipientAccountId,
    byte[] RecipientKeyFingerprint,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ExpiresAt)
{
    /// <summary>Format version.</summary>
    public const byte Version = 1;

    /// <summary>Encoded size in bytes.</summary>
    public const int EncodedSize = 4 + 1 + 16 + 16 + 4 + 16 + 16 + 32 + 8 + 8;

    private static ReadOnlySpan<byte> Magic => "DSXG"u8;

    private static ReadOnlySpan<byte> SignaturePrefix => "dsx/share-grant/v1\0"u8;

    /// <summary>Whether the grant has expired at <paramref name="now"/>.</summary>
    public bool IsExpired(DateTimeOffset now) => ExpiresAt is { } e && now >= e;

    /// <summary>Canonical encoding (what is signed and hashed).</summary>
    public byte[] Encode()
    {
        if (RecipientKeyFingerprint is not { Length: 32 })
        {
            throw new InvalidOperationException("Recipient key fingerprint must be 32 bytes.");
        }

        if (!Enum.IsDefined(Role))
        {
            throw new InvalidOperationException("Unknown role.");
        }

        if (ExpiresAt is { } exp && exp <= CreatedAt)
        {
            throw new InvalidOperationException("A grant must expire after it is created.");
        }

        var b = new byte[EncodedSize];
        var s = b.AsSpan();
        Magic.CopyTo(s);
        s[4] = Version;
        WriteId(s[5..], ShareId);
        WriteId(s[21..], NodeId);
        s[37] = NodeIsFolder ? (byte)1 : (byte)2;
        s[38] = NodeKeyGeneration;
        s[39] = (byte)Role;
        s[40] = CanReshare ? (byte)1 : (byte)0;
        WriteId(s[41..], GranterAccountId);
        WriteId(s[57..], RecipientAccountId);
        RecipientKeyFingerprint.CopyTo(s[73..]);
        BinaryPrimitives.WriteInt64LittleEndian(s[105..], CreatedAt.ToUnixTimeMilliseconds());
        BinaryPrimitives.WriteInt64LittleEndian(s[113..], ExpiresAt?.ToUnixTimeMilliseconds() ?? 0);
        return b;
    }

    /// <summary>Parses a canonical encoding.</summary>
    /// <exception cref="InvalidDataException">Malformed.</exception>
    public static ShareGrant Decode(ReadOnlySpan<byte> encoded)
    {
        if (encoded.Length != EncodedSize || !encoded[..4].SequenceEqual(Magic) || encoded[4] != Version)
        {
            throw new InvalidDataException("Not a v1 share grant.");
        }

        if (encoded[37] is not (1 or 2) || encoded[39] is not (1 or 2) || encoded[40] > 1)
        {
            throw new InvalidDataException("Share grant has invalid fields.");
        }

        var expires = BinaryPrimitives.ReadInt64LittleEndian(encoded[113..]);
        var created = DateTimeOffset.FromUnixTimeMilliseconds(BinaryPrimitives.ReadInt64LittleEndian(encoded[105..]));
        var grant = new ShareGrant(
            ReadId(encoded[5..]),
            ReadId(encoded[21..]),
            encoded[37] == 1,
            encoded[38],
            (ShareRole)encoded[39],
            encoded[40] == 1,
            ReadId(encoded[41..]),
            ReadId(encoded[57..]),
            encoded.Slice(73, 32).ToArray(),
            created,
            expires == 0 ? null : DateTimeOffset.FromUnixTimeMilliseconds(expires));
        if (grant.ExpiresAt is { } e && e <= created)
        {
            throw new InvalidDataException("Share grant expires before it was created.");
        }

        return grant;
    }

    /// <summary>The hash the sealed node key is bound to: SHA-256 of the canonical encoding.</summary>
    public static Hash256 Hash(ReadOnlySpan<byte> encoded) => Sha256.Hash(encoded);

    /// <summary>Signs the canonical encoding with the granter's identity key.</summary>
    public static byte[] Sign(Ed25519KeyPair granter, ReadOnlySpan<byte> encoded)
    {
        ArgumentNullException.ThrowIfNull(granter);
        return granter.Sign([.. SignaturePrefix, .. encoded]);
    }

    /// <summary>Checks the signature and decodes (server and clients; no secret keys needed).</summary>
    /// <exception cref="InvalidDataException">Bad signature or malformed grant.</exception>
    public static ShareGrant Verify(ReadOnlySpan<byte> granterSigningPublicKey, ReadOnlySpan<byte> encoded, ReadOnlySpan<byte> signature)
    {
        if (!Ed25519KeyPair.Verify(granterSigningPublicKey, [.. SignaturePrefix, .. encoded], signature))
        {
            throw new InvalidDataException("Share grant signature doesn't match the granter's key.");
        }

        return Decode(encoded);
    }

    /// <summary>
    /// Fingerprint of an account's public identity keys: SHA-256("dsx/identity-fp/v1\0" ‖ X25519 ‖ Ed25519).
    /// Used for key pinning and safety numbers (F-6.1), and bound into grants.
    /// </summary>
    public static byte[] IdentityFingerprint(ReadOnlySpan<byte> agreementPublicKey, ReadOnlySpan<byte> signingPublicKey)
    {
        if (agreementPublicKey.Length != X25519KeyPair.KeySize || signingPublicKey.Length != Ed25519KeyPair.PublicKeySize)
        {
            throw new ArgumentException("Identity public keys must be 32 bytes each.");
        }

        return Sha256.Hash([.. "dsx/identity-fp/v1\0"u8, .. agreementPublicKey, .. signingPublicKey]).AsSpan().ToArray();
    }

    private static void WriteId(Span<byte> d, Guid id)
    {
        if (!id.TryWriteBytes(d, bigEndian: true, out _))
        {
            throw new InvalidOperationException("Could not encode ID.");
        }
    }

    private static Guid ReadId(ReadOnlySpan<byte> s) => new(s[..16], bigEndian: true);
}
