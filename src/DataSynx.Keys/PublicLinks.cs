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
    internal LinkAccess(SecretBytes kek, byte[] auth)
    {
        Kek = kek;
        Auth = auth;
    }

    /// <summary>LinkAuth: presented to the server to prove possession of the link (and password).</summary>
    public byte[] Auth { get; }

    internal SecretBytes Kek { get; }

    /// <inheritdoc />
    public void Dispose()
    {
        Kek.Dispose();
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
            return new LinkAccess(kek, auth.Span.ToArray());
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
