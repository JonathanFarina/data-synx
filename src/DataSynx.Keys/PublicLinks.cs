using DataSynx.Core.Crypto;

namespace DataSynx.Keys;

/// <summary>
/// A public link's 256-bit secret. It lives only in the URL fragment (<c>#…</c>), which browsers never
/// send to the server.
/// </summary>
public sealed class LinkSecret : IDisposable
{
    /// <summary>Secret size in bytes.</summary>
    public const int Size = 32;

    private LinkSecret(SecretBytes secret) => Secret = secret;

    internal SecretBytes Secret { get; }

    /// <summary>A new random link secret.</summary>
    public static LinkSecret Create() => new(SecretBytes.Random(Size));

    /// <summary>Parses the URL fragment (base64url, no padding, exactly 43 characters).</summary>
    /// <exception cref="FormatException">Not a valid link secret.</exception>
    public static LinkSecret FromFragment(string fragment)
    {
        ArgumentNullException.ThrowIfNull(fragment);
        var f = fragment.StartsWith('#') ? fragment[1..] : fragment;
        if (f.Length != 43 || f.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
        {
            throw new FormatException("Not a DataSynx link secret.");
        }

        var bytes = Convert.FromBase64String(f.Replace('-', '+').Replace('_', '/') + "=");
        try
        {
            // Reject non-canonical encodings (spare low bits set), so each secret has exactly one URL.
            if (ToBase64Url(bytes) != f)
            {
                throw new FormatException("Not a canonical link secret.");
            }

            return new LinkSecret(SecretBytes.CopyOf(bytes));
        }
        finally
        {
            Array.Clear(bytes);
        }
    }

    /// <summary>Internal: wrap known bytes (golden vectors).</summary>
    internal static LinkSecret FromBytes(ReadOnlySpan<byte> secret) => new(SecretBytes.CopyOf(secret));

    /// <summary>The URL fragment (without '#'): base64url, no padding.</summary>
    public string ToFragment() => ToBase64Url(Secret.Span);

    /// <inheritdoc />
    public void Dispose() => Secret.Dispose();

    /// <summary>Never reveals the secret.</summary>
    public override string ToString() => "LinkSecret(…)";

    private static string ToBase64Url(ReadOnlySpan<byte> b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>What the server stores for a public link (none of it secret).</summary>
/// <param name="LinkId">Link ID (chosen by the creating client).</param>
/// <param name="AuthVerifier">SHA-256 of LinkAuth: the server checks presented LinkAuth against it.</param>
/// <param name="WrappedNodeKey">The node key wrapped under LinkKEK.</param>
/// <param name="PasswordSalt">Argon2id salt if the link has a password, else null.</param>
/// <param name="PasswordKdf">Argon2id parameters if the link has a password, else null.</param>
public sealed record PublicLinkRecord(Guid LinkId, byte[] AuthVerifier, byte[] WrappedNodeKey, byte[]? PasswordSalt, Argon2idParameters? PasswordKdf)
{
    /// <summary>Whether opening the link needs a password.</summary>
    public bool HasPassword => PasswordSalt is not null;
}

/// <summary>The keys derived from a link secret (and password, if any).</summary>
public sealed class LinkAccess : IDisposable
{
    internal LinkAccess(SecretBytes kek, byte[] auth, SecretBytes meta)
    {
        Kek = kek;
        Auth = auth;
        Meta = meta;
    }

    /// <summary>LinkAuth: presented to the server to prove possession of the link (and password).</summary>
    public byte[] Auth { get; }

    internal SecretBytes Kek { get; }

    internal SecretBytes Meta { get; }

    /// <inheritdoc />
    public void Dispose()
    {
        Kek.Dispose();
        Meta.Dispose();
        Array.Clear(Auth);
    }
}

/// <summary>
/// Public links (encryption.md §6.2). From the link secret S (and optional password):
/// <list type="bullet">
/// <item>with a password, S' = HKDF(S ‖ Argon2id(password, salt), "dsx/link/password/v1", linkId), else S' = S;</item>
/// <item>LinkKEK = HKDF(S', "dsx/link/kek/v1", linkId) wraps the node key;</item>
/// <item>LinkAuth = HKDF(S', "dsx/link/auth/v1", linkId); the server stores only SHA-256(LinkAuth).</item>
/// </list>
/// Binding the link ID means one link's secret can't open another link's record.
/// </summary>
public static class PublicLinks
{
    /// <summary>Password salt size.</summary>
    public const int SaltSize = 16;

    /// <summary>
    /// Default Argon2id cost for link passwords: the floor (64 MiB × 2), because links are opened
    /// in browsers, including on phones. The 256-bit secret is the main protection; the password is
    /// a second factor against someone who already has the URL.
    /// </summary>
    public static Argon2idParameters DefaultPasswordKdf => Argon2idParameters.Minimum;

    /// <summary>Creates a link to <paramref name="node"/>, returning the server record and the secret for the URL.</summary>
    public static (PublicLinkRecord Record, LinkSecret Secret) Create(NodeKey node, Guid linkId, string? password = null, Argon2idParameters? passwordKdf = null)
    {
        ArgumentNullException.ThrowIfNull(node);
        var secret = LinkSecret.Create();
        byte[]? salt = null;
        Argon2idParameters? kdf = null;
        if (password is not null)
        {
            salt = SecureRandom.GetBytes(SaltSize);
            kdf = passwordKdf ?? DefaultPasswordKdf;
        }

        using var access = Derive(secret, linkId, password, salt, kdf);
        var wrapped = KeyWrap.Wrap(access.Kek, node.Key, WrapPurpose.NodeByLink, node.NodeId, node.Generation, linkId);
        return (new PublicLinkRecord(linkId, AuthVerifier(access.Auth), wrapped, salt, kdf), secret);
    }

    /// <summary>Derives LinkAuth and LinkKEK from the secret (and the password, if the record has one).</summary>
    /// <exception cref="ArgumentException">A password is required but missing, or given but not expected.</exception>
    public static LinkAccess Derive(LinkSecret secret, Guid linkId, string? password, byte[]? passwordSalt, Argon2idParameters? passwordKdf)
    {
        ArgumentNullException.ThrowIfNull(secret);
        if ((password is null) != (passwordSalt is null) || (passwordSalt is null) != (passwordKdf is null))
        {
            throw new ArgumentException(password is null ? "This link needs a password." : "This link has no password.");
        }

        var context = Ids.Bytes(linkId);
        SecretBytes? combined = null;
        try
        {
            var root = secret.Secret;
            if (password is not null)
            {
                if (passwordSalt!.Length != SaltSize)
                {
                    throw new ArgumentException("Invalid link password salt.", nameof(passwordSalt));
                }

                using var stretched = Argon2id.DeriveKey(password, passwordSalt, passwordKdf!, 32);
                var buffer = new byte[LinkSecret.Size + 32];
                try
                {
                    secret.Secret.Span.CopyTo(buffer);
                    stretched.Span.CopyTo(buffer.AsSpan(LinkSecret.Size));
                    using var ikm = SecretBytes.CopyOf(buffer);
                    combined = Hkdf.DeriveKey(ikm, [], KdfLabels.LinkPassword, context);
                }
                finally
                {
                    Array.Clear(buffer);
                }

                root = combined;
            }

            var kek = Hkdf.DeriveKey(root, [], KdfLabels.LinkKek, context);
            using var auth = Hkdf.DeriveKey(root, [], KdfLabels.LinkAuth, context);
            return new LinkAccess(kek, auth.Span.ToArray(), Hkdf.DeriveKey(root, [], KdfLabels.LinkMeta, context));
        }
        finally
        {
            combined?.Dispose();
        }
    }

    /// <summary>Derives access for an existing link record.</summary>
    public static LinkAccess Derive(LinkSecret secret, PublicLinkRecord record, string? password)
    {
        ArgumentNullException.ThrowIfNull(record);
        return Derive(secret, record.LinkId, password, record.PasswordSalt, record.PasswordKdf);
    }

    /// <summary>What the server stores: SHA-256(LinkAuth).</summary>
    public static byte[] AuthVerifier(ReadOnlySpan<byte> linkAuth) => Sha256.Hash(linkAuth).AsSpan().ToArray();

    /// <summary>Server-side check of a presented LinkAuth, in constant time.</summary>
    public static bool CheckAuth(ReadOnlySpan<byte> storedVerifier, ReadOnlySpan<byte> presentedAuth) =>
        presentedAuth.Length == 32 && ConstantTime.Equals(storedVerifier, Sha256.Hash(presentedAuth).AsSpan());

    /// <summary>
    /// Seals link metadata v1: what the link points at (kind and name), for the viewer, which can't read the name from the
    /// parent folder. <c>1 ‖ nonce ‖ AES-256-GCM(meta key, kind ‖ name ‖ 0x80 ‖ 0…)</c>, padded to 32 bytes, with
    /// AAD <c>1 ‖ "dsx/link/meta/v1\0" ‖ linkId ‖ nodeId</c>.
    /// </summary>
    public static byte[] SealMetadata(LinkAccess access, Guid linkId, Guid nodeId, bool folder, string name)
    {
        ArgumentNullException.ThrowIfNull(access);
        var utf8 = System.Text.Encoding.UTF8.GetBytes(Core.Text.NodeNames.Normalize(name));
        var plain = new byte[(utf8.Length + 2 + 31) / 32 * 32];
        plain[0] = folder ? (byte)1 : (byte)2;
        utf8.CopyTo(plain, 1);
        plain[utf8.Length + 1] = 0x80;
        var sealedMeta = new byte[1 + plain.Length + Aes256Gcm.Overhead];
        sealedMeta[0] = 1;
        Aes256Gcm.Seal(access.Meta, plain, MetadataAad(linkId, nodeId), sealedMeta.AsSpan(1));
        return sealedMeta;
    }

    /// <summary>Opens link metadata v1.</summary>
    /// <exception cref="InvalidDataException">Wrong secret, link or node, tampered, or malformed.</exception>
    public static (bool Folder, string Name) OpenMetadata(LinkAccess access, Guid linkId, Guid nodeId, ReadOnlySpan<byte> sealedMeta)
    {
        ArgumentNullException.ThrowIfNull(access);
        var bodyLength = sealedMeta.Length - 1 - Aes256Gcm.Overhead;
        if (sealedMeta.Length > 1024 || bodyLength < 32 || bodyLength % 32 != 0 || sealedMeta[0] != 1)
        {
            throw new InvalidDataException("Not link metadata v1.");
        }

        var plain = new byte[bodyLength];
        if (!Aes256Gcm.TryOpen(access.Meta, sealedMeta[1..], MetadataAad(linkId, nodeId), plain, out _))
        {
            throw new InvalidDataException("Link metadata failed authentication.");
        }

        var end = Array.LastIndexOf(plain, (byte)0x80);
        if (end < 2 || plain.AsSpan(end + 1).ContainsAnyExcept((byte)0) || plain.Length - end > 32 || plain[0] is not (1 or 2))
        {
            throw new InvalidDataException("Link metadata is malformed.");
        }

        string name;
        try
        {
            name = new System.Text.UTF8Encoding(false, true).GetString(plain, 1, end - 1);
        }
        catch (System.Text.DecoderFallbackException e)
        {
            throw new InvalidDataException("Link metadata isn't UTF-8.", e);
        }

        return Core.Text.NodeNames.IsNormalized(name) ? (plain[0] == 1, name) : throw new InvalidDataException("Link metadata breaks the name rules.");
    }

    private static byte[] MetadataAad(Guid linkId, Guid nodeId) => [1, .. "dsx/link/meta/v1\0"u8, .. Ids.Bytes(linkId), .. Ids.Bytes(nodeId)];

    /// <summary>Opens the shared node's key (after the server has released the record).</summary>
    /// <exception cref="KeyUnwrapException">Wrong secret or password, or the record doesn't match the node.</exception>
    public static NodeKey OpenNodeKey(LinkAccess access, PublicLinkRecord record, Guid nodeId, NodeKind kind, byte generation)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(record);
        var key = KeyWrap.Unwrap(access.Kek, record.WrappedNodeKey, WrapPurpose.NodeByLink, nodeId, generation, record.LinkId);
        return NodeKey.FromMaterial(nodeId, kind, generation, key);
    }
}
