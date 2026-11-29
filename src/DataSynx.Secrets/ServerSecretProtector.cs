using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using DataSynx.Core.Crypto;

namespace DataSynx.Secrets;

/// <summary>Well-known purposes for server secrets (each binds its ciphertext so rows can't be swapped).</summary>
public static class SecretPurposes
{
    /// <summary>Credentials of a configured store, e.g. <c>store-credentials:aws-euw2-primary</c>.</summary>
    public static string StoreCredentials(string storeId) => "store-credentials:" + storeId;

    /// <summary>The server-side pepper for password-auth verifiers (F-3.2).</summary>
    public const string AuthPepper = "auth-pepper";

    /// <summary>Keys the stable fake PreLogin salts for unknown addresses (F-3.3).</summary>
    public const string PreLoginSaltKey = "prelogin-salt-key";

    /// <summary>Keys the HMACs that stand in for IPs and email addresses in rate limits and lockouts (F-3.7).</summary>
    public const string AbuseKey = "abuse-control-key";

    /// <summary>Keys the decoy replies StartRecovery gives for unknown addresses (F-3.5).</summary>
    public const string RecoveryDecoyKey = "recovery-decoy-key";

    /// <summary>Keys the hashes of MFA backup codes (F-3.4).</summary>
    public const string BackupCodeKey = "mfa-backup-code-key";

    /// <summary>An account's TOTP secret (F-3.4); stored in <c>mfa_totp</c>, enveloped with this purpose.</summary>
    public static string TotpSecret(Guid accountId) => "mfa-totp:" + accountId.ToString("D");

    /// <summary>An admin's TOTP secret (F-3.10).</summary>
    public static string AdminTotpSecret(Guid adminId) => "admin-totp:" + adminId.ToString("D");

    /// <summary>Prefix of every token-signing key's purpose.</summary>
    public const string TokenSigningKeyPrefix = "token-signing-key:";

    /// <summary>A token-signing key, by key ID (F-3.3).</summary>
    public static string TokenSigningKey(string keyId) => TokenSigningKeyPrefix + keyId;
}

/// <summary>
/// Envelope encryption for server secrets (store credentials, auth pepper, token-signing keys):
/// <list type="bullet">
/// <item>each secret gets a fresh 256-bit data key and is sealed with AES-256-GCM, AAD bound to its purpose;</item>
/// <item>the data key is wrapped by the <see cref="IServerKeyProvider"/>'s active master key, with the purpose as context;</item>
/// <item>rotation re-wraps only the data key (<see cref="RewrapAsync"/>); the sealed payload is untouched.</item>
/// </list>
/// Envelope v1: <c>"DSXS" | 1 | providerLen u8 | provider | keyIdLen u8 | keyId | wrappedLen u16 | wrapped | nonce | ciphertext | tag</c>.
/// <para>
/// Moving to another provider (F-2.10): the new one is <see cref="Provider"/> and the old one <see cref="Previous"/>.
/// Envelopes from either open; new ones, and re-wrapped ones, use the new provider. Once every stored secret has been
/// re-wrapped (the maintenance step <c>SecretRewrapper</c>), the previous provider is removed.
/// </para>
/// </summary>
public sealed partial class ServerSecretProtector
{
    private const byte Version = 1;
    private const int MaxSecretBytes = 64 * 1024;

    /// <summary>Protects with <paramref name="provider"/> only.</summary>
    public ServerSecretProtector(IServerKeyProvider provider)
        : this(provider, null)
    {
    }

    /// <summary>Protects with <paramref name="provider"/>; envelopes from <paramref name="previous"/> still open, and re-wrap onto <paramref name="provider"/>.</summary>
    public ServerSecretProtector(IServerKeyProvider provider, IServerKeyProvider? previous)
    {
        Provider = provider ?? throw new ArgumentNullException(nameof(provider));
        Previous = previous;
    }

    private static ReadOnlySpan<byte> Magic => "DSXS"u8;

    /// <summary>The provider in use.</summary>
    public IServerKeyProvider Provider { get; }

    /// <summary>The provider being moved away from, if any: its envelopes still open, but nothing new uses it.</summary>
    public IServerKeyProvider? Previous { get; }

    /// <summary>
    /// The envelope prefix every current envelope starts with (magic, version, provider and active key), so the
    /// re-wrap step can find the others in the database without opening each one.
    /// </summary>
    public byte[] CurrentPrefix()
    {
        var p = Encoding.ASCII.GetBytes(Provider.Name);
        var k = Encoding.ASCII.GetBytes(Provider.ActiveKeyId);
        return [.. Magic, Version, (byte)p.Length, .. p, (byte)k.Length, .. k];
    }

    /// <summary>Encrypts <paramref name="plaintext"/> for <paramref name="purpose"/>.</summary>
    public async ValueTask<byte[]> ProtectAsync(string purpose, ReadOnlyMemory<byte> plaintext, CancellationToken cancellationToken = default)
    {
        ValidatePurpose(purpose);
        if (plaintext.Length > MaxSecretBytes)
        {
            throw new ArgumentException("Server secrets are limited to 64 KiB.", nameof(plaintext));
        }

        using var dataKey = SecretBytes.Random(32);
        var wrapped = await Provider.WrapAsync(dataKey, purpose, cancellationToken).ConfigureAwait(false);
        var sealedPayload = new byte[plaintext.Length + Aes256Gcm.Overhead];
        Aes256Gcm.Seal(dataKey, plaintext.Span, PayloadAad(purpose), sealedPayload);
        return Encode(Provider.Name, wrapped, sealedPayload);
    }

    /// <summary>Encrypts a UTF-8 string secret.</summary>
    public ValueTask<byte[]> ProtectAsync(string purpose, string plaintext, CancellationToken cancellationToken = default) =>
        ProtectAsync(purpose, Encoding.UTF8.GetBytes(plaintext ?? throw new ArgumentNullException(nameof(plaintext))), cancellationToken);

    /// <summary>Decrypts an envelope made for <paramref name="purpose"/>.</summary>
    /// <exception cref="ServerSecretException">Wrong purpose or provider, unknown master key, tampered or malformed.</exception>
    public async ValueTask<SecretBytes> UnprotectAsync(string purpose, ReadOnlyMemory<byte> envelope, CancellationToken cancellationToken = default)
    {
        ValidatePurpose(purpose);
        var e = Decode(envelope);
        using var dataKey = await ProviderFor(e).UnwrapAsync(e.Wrapped, purpose, cancellationToken).ConfigureAwait(false);
        if (!Aes256Gcm.TryOpenSecret(dataKey, envelope.Span[e.PayloadOffset..], PayloadAad(purpose), out var plaintext))
        {
            throw new ServerSecretException("Secret failed authentication (wrong purpose, or tampered).");
        }

        return plaintext;
    }

    /// <summary>Decrypts a UTF-8 string secret.</summary>
    public async ValueTask<string> UnprotectStringAsync(string purpose, ReadOnlyMemory<byte> envelope, CancellationToken cancellationToken = default)
    {
        using var s = await UnprotectAsync(purpose, envelope, cancellationToken).ConfigureAwait(false);
        return Encoding.UTF8.GetString(s.Span);
    }

    /// <summary>Whether the envelope already uses the provider's active master key (else it should be re-wrapped).</summary>
    public bool IsCurrent(ReadOnlyMemory<byte> envelope)
    {
        var e = Decode(envelope);
        return e.Provider == Provider.Name && e.Wrapped.KeyId == Provider.ActiveKeyId;
    }

    /// <summary>
    /// Re-wraps the envelope's data key under the active master key (key rotation, or moving from
    /// <see cref="Previous"/>). The sealed payload is copied unchanged; the secret is never decrypted.
    /// </summary>
    public async ValueTask<byte[]> RewrapAsync(string purpose, ReadOnlyMemory<byte> envelope, CancellationToken cancellationToken = default)
    {
        ValidatePurpose(purpose);
        var e = Decode(envelope);
        using var dataKey = await ProviderFor(e).UnwrapAsync(e.Wrapped, purpose, cancellationToken).ConfigureAwait(false);
        var rewrapped = await Provider.WrapAsync(dataKey, purpose, cancellationToken).ConfigureAwait(false);
        return Encode(Provider.Name, rewrapped, envelope.Span[e.PayloadOffset..]);
    }

    /// <summary>The master key an envelope's data key is wrapped with (for rotation reports).</summary>
    public static string KeyIdOf(ReadOnlyMemory<byte> envelope) => Decode(envelope).Wrapped.KeyId;

    /// <summary>The provider that protected an envelope (for reports).</summary>
    public static string ProviderOf(ReadOnlyMemory<byte> envelope) => Decode(envelope).Provider;

    // The configured provider whose envelope this is: the current one, or the one being moved away from. With the same
    // name on both (say two AWS keys), the one that owns the key ID; the current one otherwise, which explains the miss.
    private IServerKeyProvider ProviderFor((string Provider, WrappedDataKey Wrapped, int PayloadOffset) e)
    {
        if (e.Provider == Provider.Name && Provider.Owns(e.Wrapped.KeyId))
        {
            return Provider;
        }

        if (Previous is { } previous && e.Provider == previous.Name && previous.Owns(e.Wrapped.KeyId))
        {
            return previous;
        }

        if (e.Provider == Provider.Name)
        {
            return Provider;
        }

        var configured = Previous is null ? $"'{Provider.Name}' is configured" : $"'{Provider.Name}' and '{Previous.Name}' are configured";
        throw new ServerSecretException($"Secret was protected by key provider '{e.Provider}', but {configured}.");
    }

    private static byte[] PayloadAad(string purpose) => [.. "dsx/server-secret/v1\0"u8, .. Encoding.UTF8.GetBytes(purpose)];

    private static void ValidatePurpose(string purpose)
    {
        if (purpose is null || !PurposePattern().IsMatch(purpose))
        {
            throw new ArgumentException("Purpose must be 1–200 characters of a–z 0–9 and : . _ / -.", nameof(purpose));
        }
    }

    private static byte[] Encode(string providerName, WrappedDataKey wrapped, ReadOnlySpan<byte> sealedPayload)
    {
        var p = Encoding.ASCII.GetBytes(providerName);
        var k = Encoding.ASCII.GetBytes(wrapped.KeyId);
        if (p.Length is 0 or > 255 || k.Length is 0 or > 255 || wrapped.Ciphertext.Length > ushort.MaxValue)
        {
            throw new InvalidOperationException("Provider name, key ID or wrapped key out of range.");
        }

        var output = new byte[4 + 1 + 1 + p.Length + 1 + k.Length + 2 + wrapped.Ciphertext.Length + sealedPayload.Length];
        var span = output.AsSpan();
        Magic.CopyTo(span);
        span[4] = Version;
        var at = 5;
        span[at++] = (byte)p.Length;
        p.CopyTo(span[at..]);
        at += p.Length;
        span[at++] = (byte)k.Length;
        k.CopyTo(span[at..]);
        at += k.Length;
        BinaryPrimitives.WriteUInt16LittleEndian(span[at..], (ushort)wrapped.Ciphertext.Length);
        at += 2;
        wrapped.Ciphertext.CopyTo(span[at..]);
        at += wrapped.Ciphertext.Length;
        sealedPayload.CopyTo(span[at..]);
        return output;
    }

    private static (string Provider, WrappedDataKey Wrapped, int PayloadOffset) Decode(ReadOnlyMemory<byte> envelope)
    {
        var s = envelope.Span;
        try
        {
            if (!s[..4].SequenceEqual(Magic) || s[4] != Version)
            {
                throw new ServerSecretException("Not a v1 server secret.");
            }

            var at = 5;
            var p = Encoding.ASCII.GetString(s.Slice(at + 1, s[at]));
            at += 1 + s[at];
            var k = Encoding.ASCII.GetString(s.Slice(at + 1, s[at]));
            at += 1 + s[at];
            var wl = BinaryPrimitives.ReadUInt16LittleEndian(s[at..]);
            at += 2;
            var wrapped = s.Slice(at, wl).ToArray();
            at += wl;
            if (s.Length - at < Aes256Gcm.Overhead || p.Length == 0 || k.Length == 0)
            {
                throw new ServerSecretException("Server secret is truncated.");
            }

            return (p, new WrappedDataKey(k, wrapped), at);
        }
        catch (ArgumentOutOfRangeException e)
        {
            throw new ServerSecretException("Server secret is truncated.", e);
        }
        catch (IndexOutOfRangeException e)
        {
            throw new ServerSecretException("Server secret is truncated.", e);
        }
    }

    [GeneratedRegex("^[a-z0-9:._/-]{1,200}$", RegexOptions.CultureInvariant)]
    private static partial Regex PurposePattern();
}
