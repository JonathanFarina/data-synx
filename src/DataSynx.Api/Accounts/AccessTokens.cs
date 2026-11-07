using System.Buffers;
using System.Text;
using System.Text.Json;
using DataSynx.Core.Crypto;
using DataSynx.Secrets;

namespace DataSynx.Api.Accounts;

/// <summary>Sign-in settings (<c>Auth</c>).</summary>
public sealed class AuthOptions
{
    /// <summary>Token issuer (<c>iss</c>). Change it only together with every API instance.</summary>
    public string Issuer { get; set; } = "datasynx";

    /// <summary>Access-token lifetime (bearer, so keep it short).</summary>
    public TimeSpan AccessTokenLifetime { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>A session ends if it isn't refreshed for this long (each refresh restarts the clock).</summary>
    public TimeSpan RefreshIdleLifetime { get; set; } = TimeSpan.FromDays(30);

    /// <summary>
    /// How long a just-used refresh token may be presented again by the same device (a response lost on the network).
    /// After this, a used token counts as stolen and revokes the session.
    /// </summary>
    public TimeSpan RefreshReuseGrace { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Allowed gap between a device proof's timestamp and the server clock.</summary>
    public TimeSpan ProofClockSkew { get; set; } = TimeSpan.FromMinutes(5);
}

/// <summary>What a valid access token says.</summary>
public sealed record AccessTokenClaims(Guid AccountId, Guid DeviceId, Guid SessionFamilyId, DateTimeOffset ExpiresAt);

/// <summary>
/// Ed25519 token-signing keys (D-39), stored as server secrets. Every stored key verifies, so rotation never
/// invalidates tokens already issued. A new key is <b>published before it signs</b>: it becomes the signing key only
/// <see cref="ActivationDelay"/> after creation, and every instance reloads the key list at least every
/// <see cref="ReloadInterval"/>, so all instances know a key before any token signed with it reaches them. An unknown
/// key ID also triggers a (throttled) reload, as a backstop.
/// </summary>
public sealed class TokenSigningKeys(ServerSecretStore secrets, TimeProvider time) : IDisposable
{
    /// <summary>How long a new key waits before it starts signing.</summary>
    public static readonly TimeSpan ActivationDelay = TimeSpan.FromSeconds(60);

    /// <summary>How often each instance re-reads the key list.</summary>
    public static readonly TimeSpan ReloadInterval = TimeSpan.FromSeconds(30);

    private const string FirstKeyId = "initial";
    private static readonly TimeSpan UnknownKeyReloadThrottle = TimeSpan.FromSeconds(5);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile KeySet? _keys;
    private DateTimeOffset _lastReload = DateTimeOffset.MinValue;

    /// <summary>The key that signs new tokens: the newest key that has been published for at least the activation delay.</summary>
    public async Task<(string KeyId, Ed25519KeyPair Key)> ActiveAsync(CancellationToken cancellationToken)
    {
        var keys = await CurrentAsync(cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        for (var i = keys.All.Count - 1; i >= 0; i--)
        {
            if (keys.All[i].CreatedAt <= now - ActivationDelay)
            {
                return (keys.All[i].KeyId, keys.All[i].Key);
            }
        }

        return (keys.All[0].KeyId, keys.All[0].Key); // a brand-new install: its only (oldest) key signs straight away
    }

    /// <summary>The public key for <paramref name="keyId"/>, or null if no such key exists.</summary>
    public async Task<byte[]?> PublicKeyAsync(string keyId, CancellationToken cancellationToken)
    {
        var keys = await CurrentAsync(cancellationToken).ConfigureAwait(false);
        if (keys.Public.TryGetValue(keyId, out var pub))
        {
            return pub;
        }

        keys = await LoadAsync(UnknownKeyReloadThrottle, cancellationToken).ConfigureAwait(false);
        return keys.Public.GetValueOrDefault(keyId);
    }

    /// <summary>Publishes a new signing key. It starts signing after <see cref="ActivationDelay"/>, on every instance.</summary>
    public async Task<string> RotateAsync(CancellationToken cancellationToken)
    {
        var keyId = Convert.ToHexStringLower(SecureRandom.GetBytes(8));
        using (var seed = SecretBytes.Random(Ed25519KeyPair.PrivateKeySize))
        {
            await secrets.InsertIfAbsentAsync(SecretPurposes.TokenSigningKey(keyId), seed, cancellationToken, time.GetUtcNow()).ConfigureAwait(false);
        }

        await LoadAsync(TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
        return keyId;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _keys?.DisposeKeys();
        _gate.Dispose();
    }

    private Task<KeySet> CurrentAsync(CancellationToken ct) =>
        _keys is { } keys && time.GetUtcNow() - _lastReload < ReloadInterval ? Task.FromResult(keys) : LoadAsync(ReloadInterval, ct);

    private async Task<KeySet> LoadAsync(TimeSpan unlessLoadedWithin, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_keys is { } current && time.GetUtcNow() - _lastReload < unlessLoadedWithin)
            {
                return current;
            }

            var stored = await secrets.ListAsync(SecretPurposes.TokenSigningKeyPrefix, ct).ConfigureAwait(false);
            if (stored.Count == 0)
            {
                // First start ever. The first key has a fixed ID, so instances starting together all insert the same row
                // and exactly one wins; everyone then reads the winner.
                using (var seed = SecretBytes.Random(Ed25519KeyPair.PrivateKeySize))
                {
                    await secrets.InsertIfAbsentAsync(SecretPurposes.TokenSigningKey(FirstKeyId), seed, ct, time.GetUtcNow()).ConfigureAwait(false);
                }

                stored = await secrets.ListAsync(SecretPurposes.TokenSigningKeyPrefix, ct).ConfigureAwait(false);
            }

            var pairs = new List<(string, DateTimeOffset, Ed25519KeyPair)>();
            foreach (var (purpose, createdAt, value) in stored)
            {
                using (value)
                {
                    pairs.Add((purpose[SecretPurposes.TokenSigningKeyPrefix.Length..], createdAt, Ed25519KeyPair.FromPrivateKey(value)));
                }
            }

            // The previous set isn't disposed here: a signing call may still hold one of its keys. Reloads are
            // infrequent, and NSec keys free their native memory through safe handles when collected.
            _keys = new KeySet(pairs);
            _lastReload = time.GetUtcNow();
            return _keys;
        }
        finally
        {
            _gate.Release();
        }
    }

    private sealed class KeySet
    {
        public KeySet(List<(string KeyId, DateTimeOffset CreatedAt, Ed25519KeyPair Key)> all)
        {
            All = all; // oldest first
            Public = all.ToDictionary(k => k.KeyId, k => k.Key.PublicKey, StringComparer.Ordinal);
        }

        public List<(string KeyId, DateTimeOffset CreatedAt, Ed25519KeyPair Key)> All { get; }

        public Dictionary<string, byte[]> Public { get; }

        public void DisposeKeys()
        {
            foreach (var (_, _, key) in All)
            {
                key.Dispose();
            }
        }
    }
}

/// <summary>
/// Access tokens: compact JWTs, <c>{"alg":"EdDSA","typ":"at+jwt","kid":…}</c>, claims <c>iss</c>, <c>aud</c>,
/// <c>sub</c> (account), <c>did</c> (device), <c>sid</c> (session family), <c>iat</c>, <c>exp</c>, <c>jti</c>.
/// Validation is strict: exactly that header shape (no algorithm choice, so no "alg: none" or key confusion), a known
/// key ID, a valid signature, the right issuer and audience, and an unexpired, not-from-the-future token.
/// </summary>
public sealed class AccessTokens(TokenSigningKeys keys, AuthOptions options, TimeProvider time)
{
    /// <summary>The audience every DataSynx access token carries.</summary>
    public const string Audience = "datasynx-api";

    private const int MaxTokenLength = 2048;
    private static readonly TimeSpan Skew = TimeSpan.FromSeconds(30);

    /// <summary>Issues a token for a device session.</summary>
    public async Task<(string Token, DateTimeOffset ExpiresAt)> IssueAsync(Guid accountId, Guid deviceId, Guid sessionFamilyId, CancellationToken cancellationToken)
    {
        var (keyId, key) = await keys.ActiveAsync(cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var expires = now + options.AccessTokenLifetime;
        var header = Json(w =>
        {
            w.WriteString("alg", "EdDSA");
            w.WriteString("typ", "at+jwt");
            w.WriteString("kid", keyId);
        });
        var payload = Json(w =>
        {
            w.WriteString("iss", options.Issuer);
            w.WriteString("aud", Audience);
            w.WriteString("sub", accountId.ToString("D"));
            w.WriteString("did", deviceId.ToString("D"));
            w.WriteString("sid", sessionFamilyId.ToString("D"));
            w.WriteNumber("iat", now.ToUnixTimeSeconds());
            w.WriteNumber("exp", expires.ToUnixTimeSeconds());
            w.WriteString("jti", Base64Url.Encode(SecureRandom.GetBytes(12)));
        });
        var signingInput = Base64Url.Encode(header) + "." + Base64Url.Encode(payload);
        var signature = key.Sign(Encoding.ASCII.GetBytes(signingInput));
        return (signingInput + "." + Base64Url.Encode(signature), DateTimeOffset.FromUnixTimeSeconds(expires.ToUnixTimeSeconds()));
    }

    /// <summary>Validates a token. Returns null for anything that isn't a valid, current DataSynx access token.</summary>
    public async Task<AccessTokenClaims?> ValidateAsync(string? token, CancellationToken cancellationToken)
    {
        if (token is null || token.Length > MaxTokenLength)
        {
            return null;
        }

        var parts = token.Split('.');
        if (parts.Length != 3 ||
            !Base64Url.TryDecode(parts[0], out var header) ||
            !Base64Url.TryDecode(parts[1], out var payload) ||
            !Base64Url.TryDecode(parts[2], out var signature) ||
            signature.Length != Ed25519KeyPair.SignatureSize)
        {
            return null;
        }

        string? keyId;
        try
        {
            using var h = JsonDocument.Parse(header);
            var root = h.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 3 ||
                Str(root, "alg") != "EdDSA" || Str(root, "typ") != "at+jwt" || (keyId = Str(root, "kid")) is null)
            {
                return null;
            }
        }
        catch (JsonException)
        {
            return null;
        }

        var publicKey = await keys.PublicKeyAsync(keyId, cancellationToken).ConfigureAwait(false);
        if (publicKey is null || !Ed25519KeyPair.Verify(publicKey, Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), signature))
        {
            return null;
        }

        try
        {
            using var p = JsonDocument.Parse(payload);
            var c = p.RootElement;
            if (c.ValueKind != JsonValueKind.Object ||
                Str(c, "iss") != options.Issuer || Str(c, "aud") != Audience ||
                !Guid.TryParseExact(Str(c, "sub"), "D", out var account) ||
                !Guid.TryParseExact(Str(c, "did"), "D", out var device) ||
                !Guid.TryParseExact(Str(c, "sid"), "D", out var family) ||
                !c.TryGetProperty("iat", out var iatEl) || !iatEl.TryGetInt64(out var iat) ||
                !c.TryGetProperty("exp", out var expEl) || !expEl.TryGetInt64(out var exp))
            {
                return null;
            }

            var now = time.GetUtcNow().ToUnixTimeSeconds();
            var skew = (long)Skew.TotalSeconds;
            if (exp <= now - skew || iat > now + skew || exp <= iat || exp - iat > (long)options.AccessTokenLifetime.TotalSeconds + skew)
            {
                return null;
            }

            return new AccessTokenClaims(account, device, family, DateTimeOffset.FromUnixTimeSeconds(exp));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static byte[] Json(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            write(w);
            w.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }
}

/// <summary>Unpadded base64url (RFC 4648 §5), strict: decoding refuses padding, other alphabets and non-canonical input.</summary>
public static class Base64Url
{
    /// <summary>Encodes.</summary>
    public static string Encode(ReadOnlySpan<byte> bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Decodes, or returns false.</summary>
    public static bool TryDecode(string? s, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrEmpty(s) || s.Length % 4 == 1 || s.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
        {
            return false;
        }

        try
        {
            var padded = s.Replace('-', '+').Replace('_', '/') + new string('=', (4 - (s.Length % 4)) % 4);
            bytes = Convert.FromBase64String(padded);
            return Encode(bytes) == s;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
