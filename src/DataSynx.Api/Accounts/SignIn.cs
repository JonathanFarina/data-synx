using DataSynx.Core.Accounts;
using DataSynx.Core.Crypto;
using DataSynx.Secrets;
using Npgsql;

namespace DataSynx.Api.Accounts;

/// <summary>Why a sign-in call was refused. Messages are safe to return (no enumeration, no secrets).</summary>
public sealed class SignInRejectedException(SignInRejection reason, string message) : Exception(message)
{
    /// <summary>The reason.</summary>
    public SignInRejection Reason { get; } = reason;
}

/// <summary>Kinds of refusal.</summary>
public enum SignInRejection
{
    /// <summary>Malformed request, or a device proof that doesn't verify or whose clock is too far off.</summary>
    Invalid,

    /// <summary>Wrong email or password, or a refresh token that no longer works: sign in again.</summary>
    Unauthenticated,

    /// <summary>The account is suspended.</summary>
    Suspended,

    /// <summary>This device was signed out remotely; register as a new device.</summary>
    DeviceRevoked,

    /// <summary>The client-chosen device ID belongs to another device; generate a new one.</summary>
    DeviceIdInUse,
}

/// <summary>Why a session ended (stored as numbers; never change a value).</summary>
public enum SessionRevokeReason : short
{
    /// <summary>The user signed out.</summary>
    SignedOut = 1,

    /// <summary>A used refresh token was presented again.</summary>
    RefreshTokenReused = 2,

    /// <summary>Replaced by a retry within the grace window.</summary>
    Superseded = 3,
}

/// <summary>A device as presented at login (raw bytes as received).</summary>
public sealed record DeviceInput(byte[] DeviceId, byte[] EncName, int Platform, byte[] X25519Public, byte[] Ed25519Public, long ProofUnixSeconds, byte[] ProofSignature);

/// <summary>Tokens for one device session.</summary>
public sealed record SessionTokens(string AccessToken, DateTimeOffset AccessExpiresAt, string RefreshToken, DateTimeOffset RefreshExpiresAt);

/// <summary>The account's stored key material, returned to a signed-in client (all opaque to the server).</summary>
public sealed record AccountKeyMaterialRecord(
    Guid AccountId, int KdfMemoryKiB, int KdfIterations, byte[] KdfSalt, byte[] WrappedAmkPassword,
    byte[] IdentityX25519Public, byte[] IdentityEd25519Public, byte[] WrappedIdentityX25519, byte[] WrappedIdentityEd25519,
    Guid RootFolderId, int RootFolderGeneration, byte[] WrappedRootFolderKey, int KeyMaterialVersion);

/// <summary>A successful login.</summary>
public sealed record LoginResult(SessionTokens Session, AccountKeyMaterialRecord Keys, bool EmailVerified, bool NewDevice, Guid DeviceId);

/// <summary>The signed-in account.</summary>
public sealed record AccountSummary(Guid AccountId, string Email, bool EmailVerified, int KeyMaterialVersion);

/// <summary>
/// Sign-in (F-3.3): PreLogin, split-key login with device registration, device-bound rotating refresh tokens with
/// reuse detection, sign-out, and the per-request session check behind access tokens.
/// </summary>
public sealed class SignIn(NpgsqlDataSource db, AuthPepper pepper, ServerSecretStore secrets, AccessTokens tokens, AuthOptions options, TimeProvider time)
{
    /// <summary>Refresh tokens start with this, so secret scanners and people can recognise them.</summary>
    public const string RefreshTokenPrefix = "dsx_rt_";

    private static readonly byte[] DummyVerifier = SecureRandom.GetBytes(32);

    /// <summary>
    /// The KDF parameters and salt for <paramref name="email"/>. An unknown (or malformed) address gets the default
    /// parameters and a salt derived from a server secret: stable across calls, and shaped exactly like a real one.
    /// </summary>
    public async Task<(int MemoryKiB, int Iterations, byte[] Salt)> PreLoginAsync(string? email, CancellationToken cancellationToken)
    {
        var normalized = EmailAddresses.Normalize(email);
        if (normalized is not null)
        {
            await using var cmd = db.CreateCommand("SELECT kdf_memory_kib, kdf_iterations, kdf_salt FROM accounts WHERE email_normalized = @e");
            cmd.Parameters.AddWithValue("e", normalized);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return (reader.GetInt32(0), reader.GetInt32(1), (byte[])reader[2]);
            }
        }

        var key = await secrets.GetOrCreateAsync(SecretPurposes.PreLoginSaltKey, 32, cancellationToken).ConfigureAwait(false);
        var salt = HmacSha256.Compute(key, [.. "dsx/prelogin/salt/v1\0"u8, .. System.Text.Encoding.UTF8.GetBytes(normalized ?? email?.Trim() ?? string.Empty)]).AsSpan(0, Argon2id.SaltSize).ToArray();
        return (Argon2idParameters.Default.MemoryKiB, Argon2idParameters.Default.Iterations, salt);
    }

    /// <summary>Signs in and registers or re-attaches the device.</summary>
    /// <exception cref="SignInRejectedException">Refused (see <see cref="SignInRejection"/>).</exception>
    public async Task<LoginResult> LoginAsync(string? email, byte[]? authKey, DeviceInput? device, CancellationToken cancellationToken)
    {
        // Everything that can be checked without the account is checked first, so refusals never depend on whether
        // the address exists.
        var normalized = EmailAddresses.Normalize(email) ?? throw Invalid("email is not a valid address");
        if (authKey is not { Length: 32 })
        {
            throw Invalid("auth_key must be 32 bytes");
        }

        ArgumentNullException.ThrowIfNull(device);
        var deviceId = Uuid(device.DeviceId, "device.device_id");
        if (device.EncName is null || device.EncName.Length is < 1 or > 512)
        {
            throw Invalid("device.enc_name must be 1–512 bytes");
        }

        if (device.Platform is < 1 or > 4)
        {
            throw Invalid("device.platform must be set");
        }

        if (device.X25519Public is not { Length: 32 } || device.Ed25519Public is not { Length: 32 })
        {
            throw Invalid("device public keys must be 32 bytes");
        }

        CheckClock(device.ProofUnixSeconds);
        if (!DeviceProof.VerifyLogin(device.ProofSignature, normalized, deviceId, device.X25519Public, device.Ed25519Public, device.ProofUnixSeconds))
        {
            throw Invalid("device.proof_signature doesn't verify with the device key");
        }

        var verifier = await pepper.VerifierAsync(authKey, cancellationToken).ConfigureAwait(false);
        await using var connection = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        AccountKeyMaterialRecord keys;
        bool verified;
        await using (var find = new NpgsqlCommand("""
            SELECT id, auth_verifier, suspended_at IS NOT NULL, email_verified_at IS NOT NULL, kdf_memory_kib, kdf_iterations, kdf_salt,
                   wrapped_amk_password, identity_x25519_pub, identity_ed25519_pub, wrapped_identity_x25519, wrapped_identity_ed25519,
                   root_folder_id, root_folder_generation, wrapped_root_folder_key, key_material_version
            FROM accounts WHERE email_normalized = @e
            """, connection, tx))
        {
            find.Parameters.AddWithValue("e", normalized);
            await using var r = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                _ = ConstantTime.Equals(verifier, DummyVerifier); // same work as a real comparison
                throw BadCredentials();
            }

            if (!ConstantTime.Equals(verifier, (byte[])r[1]))
            {
                throw BadCredentials();
            }

            if (r.GetBoolean(2))
            {
                throw new SignInRejectedException(SignInRejection.Suspended, "This account is suspended.");
            }

            verified = r.GetBoolean(3);
            keys = new AccountKeyMaterialRecord(
                r.GetGuid(0), r.GetInt32(4), r.GetInt32(5), (byte[])r[6], (byte[])r[7], (byte[])r[8], (byte[])r[9], (byte[])r[10], (byte[])r[11],
                r.GetGuid(12), r.GetInt16(13), (byte[])r[14], r.GetInt32(15));
        }

        var now = time.GetUtcNow();
        var newDevice = await AttachDeviceAsync(connection, tx, keys.AccountId, deviceId, device, now, cancellationToken).ConfigureAwait(false);
        var family = Guid.CreateVersion7();
        var (refresh, refreshExpires) = await InsertSessionAsync(connection, tx, keys.AccountId, deviceId, family, now, cancellationToken).ConfigureAwait(false);
        if (newDevice)
        {
            await AuditAsync(connection, tx, keys.AccountId, deviceId, AuditEvent.DeviceAdded, cancellationToken).ConfigureAwait(false);
        }

        await AuditAsync(connection, tx, keys.AccountId, deviceId, AuditEvent.SignedIn, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);

        var (access, accessExpires) = await tokens.IssueAsync(keys.AccountId, deviceId, family, cancellationToken).ConfigureAwait(false);
        return new LoginResult(new SessionTokens(access, accessExpires, refresh, refreshExpires), keys, verified, newDevice, deviceId);
    }

    /// <summary>
    /// Rotates a refresh token. The device's signature is checked before anything else, so someone holding a stolen
    /// token but not the device key can neither use it nor (by tripping reuse detection) sign the user out.
    /// </summary>
    /// <exception cref="SignInRejectedException">Refused (see <see cref="SignInRejection"/>).</exception>
    public async Task<SessionTokens> RefreshAsync(string? refreshToken, byte[]? deviceIdBytes, long proofUnixSeconds, byte[]? proofSignature, CancellationToken cancellationToken)
    {
        if (!TryHashRefreshToken(refreshToken, out var hash))
        {
            throw SignInAgain();
        }

        var deviceId = Uuid(deviceIdBytes, "device_id");
        CheckClock(proofUnixSeconds);

        await using var connection = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        Guid sessionId, accountId, sessionDevice, family;
        DateTimeOffset expires;
        DateTimeOffset? replacedAt;
        Guid? replacedBy;
        bool dead;
        await using (var find = new NpgsqlCommand("""
            SELECT s.id, s.account_id, s.device_id, s.family_id, s.expires_at, s.replaced_at, s.replaced_by,
                   s.revoked_at IS NOT NULL OR d.revoked_at IS NOT NULL OR a.suspended_at IS NOT NULL, d.ed25519_pub
            FROM sessions s JOIN devices d ON d.id = s.device_id JOIN accounts a ON a.id = s.account_id
            WHERE s.refresh_hash = @h
            FOR UPDATE OF s
            """, connection, tx))
        {
            find.Parameters.AddWithValue("h", hash);
            await using var r = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw SignInAgain();
            }

            (sessionId, accountId, sessionDevice, family) = (r.GetGuid(0), r.GetGuid(1), r.GetGuid(2), r.GetGuid(3));
            expires = r.GetFieldValue<DateTimeOffset>(4);
            replacedAt = r.IsDBNull(5) ? null : r.GetFieldValue<DateTimeOffset>(5);
            replacedBy = r.IsDBNull(6) ? null : r.GetGuid(6);
            dead = r.GetBoolean(7);
            if (sessionDevice != deviceId || !DeviceProof.VerifyRefresh(proofSignature, refreshToken!, deviceId, (byte[])r[8], proofUnixSeconds))
            {
                throw SignInAgain();
            }
        }

        var now = time.GetUtcNow();
        if (dead || expires <= now)
        {
            throw SignInAgain();
        }

        if (replacedAt is { } usedAt)
        {
            // Used before. Allowed once more only if it's the same device retrying straight after a lost response: within
            // the grace window and while the token it was swapped for hasn't been used. Anything else is treated as theft.
            var successorUnused = false;
            await using (var successor = new NpgsqlCommand("SELECT replaced_at IS NULL AND revoked_at IS NULL FROM sessions WHERE id = @id FOR UPDATE", connection, tx))
            {
                successor.Parameters.AddWithValue("id", replacedBy!.Value);
                successorUnused = await successor.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
            }

            if (successorUnused && now - usedAt <= options.RefreshReuseGrace)
            {
                await Exec(connection, tx, "UPDATE sessions SET revoked_at = @now, revoke_reason = @r WHERE id = @id", cancellationToken,
                    ("now", now), ("r", (short)SessionRevokeReason.Superseded), ("id", replacedBy.Value)).ConfigureAwait(false);
            }
            else
            {
                await Exec(connection, tx, "UPDATE sessions SET revoked_at = @now, revoke_reason = @r WHERE family_id = @f AND revoked_at IS NULL", cancellationToken,
                    ("now", now), ("r", (short)SessionRevokeReason.RefreshTokenReused), ("f", family)).ConfigureAwait(false);
                await AuditAsync(connection, tx, accountId, deviceId, AuditEvent.RefreshTokenReused, cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                throw SignInAgain();
            }
        }

        var (refresh, refreshExpires, newId) = await InsertSessionRowAsync(connection, tx, accountId, deviceId, family, now, cancellationToken).ConfigureAwait(false);
        await Exec(connection, tx, "UPDATE sessions SET replaced_at = COALESCE(replaced_at, @now), replaced_by = @next WHERE id = @id", cancellationToken,
            ("now", now), ("next", newId), ("id", sessionId)).ConfigureAwait(false);
        await Exec(connection, tx, "UPDATE devices SET last_seen_at = @now WHERE id = @d", cancellationToken, ("now", now), ("d", deviceId)).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);

        var (access, accessExpires) = await tokens.IssueAsync(accountId, deviceId, family, cancellationToken).ConfigureAwait(false);
        return new SessionTokens(access, accessExpires, refresh, refreshExpires);
    }

    /// <summary>Ends the session family behind an access token (every refresh token it has issued stops working).</summary>
    public async Task LogoutAsync(AccessTokenClaims claims, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claims);
        await using var connection = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await Exec(connection, tx, "UPDATE sessions SET revoked_at = @now, revoke_reason = @r WHERE family_id = @f AND account_id = @a AND revoked_at IS NULL", cancellationToken,
            ("now", time.GetUtcNow()), ("r", (short)SessionRevokeReason.SignedOut), ("f", claims.SessionFamilyId), ("a", claims.AccountId)).ConfigureAwait(false);
        await AuditAsync(connection, tx, claims.AccountId, claims.DeviceId, AuditEvent.SignedOut, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the session behind an access token is still live: not signed out or revoked, device not revoked, account
    /// not suspended. Checked on every authenticated call, so sign-out and revocation take effect immediately.
    /// </summary>
    public async Task<bool> IsSessionActiveAsync(AccessTokenClaims claims, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claims);
        await using var cmd = db.CreateCommand("""
            SELECT EXISTS (
              SELECT 1 FROM sessions s JOIN devices d ON d.id = s.device_id JOIN accounts a ON a.id = s.account_id
              WHERE s.family_id = @f AND s.account_id = @a AND s.device_id = @d AND s.revoked_at IS NULL AND s.expires_at > @now
                AND d.revoked_at IS NULL AND a.suspended_at IS NULL)
            """);
        cmd.Parameters.AddWithValue("f", claims.SessionFamilyId);
        cmd.Parameters.AddWithValue("a", claims.AccountId);
        cmd.Parameters.AddWithValue("d", claims.DeviceId);
        cmd.Parameters.AddWithValue("now", time.GetUtcNow());
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    /// <summary>The signed-in account.</summary>
    public async Task<AccountSummary> GetAccountAsync(Guid accountId, CancellationToken cancellationToken)
    {
        await using var cmd = db.CreateCommand("SELECT email, email_verified_at IS NOT NULL, key_material_version FROM accounts WHERE id = @a");
        cmd.Parameters.AddWithValue("a", accountId);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await r.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new AccountSummary(accountId, r.GetString(0), r.GetBoolean(1), r.GetInt32(2))
            : throw SignInAgain();
    }

    internal static bool TryHashRefreshToken(string? token, out byte[] hash)
    {
        hash = [];
        if (token is null || !token.StartsWith(RefreshTokenPrefix, StringComparison.Ordinal) ||
            !Base64Url.TryDecode(token[RefreshTokenPrefix.Length..], out var raw) || raw.Length != 32)
        {
            return false;
        }

        hash = Sha256.Hash(System.Text.Encoding.UTF8.GetBytes(token)).AsSpan().ToArray();
        return true;
    }

    private static SignInRejectedException Invalid(string why) => new(SignInRejection.Invalid, "Invalid request: " + why + ".");

    private static SignInRejectedException BadCredentials() => new(SignInRejection.Unauthenticated, "Incorrect email or password.");

    private static SignInRejectedException SignInAgain() => new(SignInRejection.Unauthenticated, "This session has ended; sign in again.");

    private static Guid Uuid(byte[]? bytes, string field)
    {
        if (bytes is not { Length: 16 })
        {
            throw Invalid(field + " must be 16 bytes");
        }

        var id = new Guid(bytes, bigEndian: true);
        return id == Guid.Empty ? throw Invalid(field + " must not be empty") : id;
    }

    private static async Task Exec(NpgsqlConnection c, NpgsqlTransaction tx, string sql, CancellationToken ct, params (string Name, object Value)[] p)
    {
        await using var cmd = new NpgsqlCommand(sql, c, tx);
        foreach (var (n, v) in p)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static Task AuditAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid accountId, Guid deviceId, AuditEvent e, CancellationToken ct) =>
        Exec(c, tx, "INSERT INTO audit_log (account_id, device_id, event) VALUES (@a, @d, @ev)", ct, ("a", accountId), ("d", deviceId), ("ev", (short)e));

    private void CheckClock(long unixSeconds)
    {
        var drift = Math.Abs(time.GetUtcNow().ToUnixTimeSeconds() - unixSeconds);
        if (drift > (long)options.ProofClockSkew.TotalSeconds)
        {
            throw Invalid("the device clock is too far from the server's; correct the time and retry");
        }
    }

    private static async Task<bool> AttachDeviceAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid accountId, Guid deviceId, DeviceInput d, DateTimeOffset now, CancellationToken ct)
    {
        // Signing in with the password approves the device (approval from another device without a password is F-3.6).
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO devices (id, account_id, enc_name, platform, x25519_pub, ed25519_pub, approved_at, created_at, last_seen_at)
            VALUES (@id, @a, @n, @p, @x, @e, @now, @now, @now)
            ON CONFLICT (id) DO NOTHING
            """, c, tx))
        {
            insert.Parameters.AddWithValue("id", deviceId);
            insert.Parameters.AddWithValue("a", accountId);
            insert.Parameters.AddWithValue("n", d.EncName);
            insert.Parameters.AddWithValue("p", (short)d.Platform);
            insert.Parameters.AddWithValue("x", d.X25519Public);
            insert.Parameters.AddWithValue("e", d.Ed25519Public);
            insert.Parameters.AddWithValue("now", now);
            if (await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1)
            {
                return true;
            }
        }

        // A device signing in again: it must be this account's, with the same keys, and not revoked.
        await using (var existing = new NpgsqlCommand("SELECT account_id, x25519_pub, ed25519_pub, revoked_at IS NOT NULL FROM devices WHERE id = @id FOR UPDATE", c, tx))
        {
            existing.Parameters.AddWithValue("id", deviceId);
            await using var r = await existing.ExecuteReaderAsync(ct).ConfigureAwait(false);
            _ = await r.ReadAsync(ct).ConfigureAwait(false);
            if (r.GetGuid(0) != accountId || !ConstantTime.Equals((byte[])r[1], d.X25519Public) || !ConstantTime.Equals((byte[])r[2], d.Ed25519Public))
            {
                throw new SignInRejectedException(SignInRejection.DeviceIdInUse, "That device ID is already in use; generate a new one and retry.");
            }

            if (r.GetBoolean(3))
            {
                throw new SignInRejectedException(SignInRejection.DeviceRevoked, "This device was signed out remotely. Sign in as a new device.");
            }
        }

        await Exec(c, tx, "UPDATE devices SET enc_name = @n, platform = @p, last_seen_at = @now WHERE id = @id", ct,
            ("n", d.EncName), ("p", (short)d.Platform), ("now", now), ("id", deviceId)).ConfigureAwait(false);
        return false;
    }

    private async Task<(string Token, DateTimeOffset ExpiresAt)> InsertSessionAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid accountId, Guid deviceId, Guid family, DateTimeOffset now, CancellationToken ct)
    {
        var (token, expires, _) = await InsertSessionRowAsync(c, tx, accountId, deviceId, family, now, ct).ConfigureAwait(false);
        return (token, expires);
    }

    private async Task<(string Token, DateTimeOffset ExpiresAt, Guid Id)> InsertSessionRowAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid accountId, Guid deviceId, Guid family, DateTimeOffset now, CancellationToken ct)
    {
        var token = RefreshTokenPrefix + Base64Url.Encode(SecureRandom.GetBytes(32));
        var id = Guid.CreateVersion7();
        var expires = DateTimeOffset.FromUnixTimeSeconds((now + options.RefreshIdleLifetime).ToUnixTimeSeconds());
        await Exec(c, tx, "INSERT INTO sessions (id, account_id, device_id, family_id, refresh_hash, created_at, expires_at) VALUES (@id, @a, @d, @f, @h, @now, @exp)", ct,
            ("id", id), ("a", accountId), ("d", deviceId), ("f", family), ("h", Sha256.Hash(System.Text.Encoding.UTF8.GetBytes(token)).AsSpan().ToArray()), ("now", now), ("exp", expires)).ConfigureAwait(false);
        return (token, expires, id);
    }
}
