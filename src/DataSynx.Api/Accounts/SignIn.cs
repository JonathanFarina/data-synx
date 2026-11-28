using DataSynx.Core.Accounts;
using DataSynx.Core.Crypto;
using DataSynx.Mail;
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

    /// <summary>Signed out because the password was changed on another session.</summary>
    PasswordChanged = 4,

    /// <summary>Signed out because the account was recovered.</summary>
    AccountRecovered = 5,

    /// <summary>Signed out because the device was revoked.</summary>
    DeviceRevoked = 6,

    /// <summary>Signed out because an administrator suspended the account.</summary>
    AccountSuspended = 7,

    /// <summary>Signed out because the account asked to be deleted (F-3.9).</summary>
    AccountDeletionRequested = 8,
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

/// <summary>
/// A login: either complete (session and keys), or — when the account has two-factor sign-in on — a challenge to
/// complete with <see cref="SignIn.CompleteMfaAsync"/> (no session, no keys yet).
/// </summary>
/// <remarks>
/// For an account waiting to be deleted (F-3.9), a sign-in whose password (and second factor) are right yields neither
/// session nor keys: <see cref="DeletionScheduledAt"/> and a <see cref="KeepToken"/> for <see cref="SignIn.KeepAccountAsync"/>.
/// </remarks>
public sealed record LoginResult(
    SessionTokens? Session, AccountKeyMaterialRecord? Keys, bool EmailVerified, bool NewDevice, Guid DeviceId,
    string? MfaChallenge = null, DateTimeOffset? MfaChallengeExpiresAt = null, int? BackupCodesRemaining = null,
    DateTimeOffset? DeletionScheduledAt = null, string? KeepToken = null);

/// <summary>The signed-in account.</summary>
public sealed record AccountSummary(Guid AccountId, string Email, bool EmailVerified, int KeyMaterialVersion);

/// <summary>
/// Sign-in (F-3.3): PreLogin, split-key login with device registration, device-bound rotating refresh tokens with
/// reuse detection, sign-out, and the per-request session check behind access tokens.
/// </summary>
public sealed class SignIn(NpgsqlDataSource db, AuthPepper pepper, ServerSecretStore secrets, AccessTokens tokens, Mfa mfa, AuditLog audit, LoginLockout lockout, AuthOptions options, AccountDeletionEmails deletionEmails, TimeProvider time)
{
    /// <summary>Tokens for keeping an account that's waiting to be deleted start with this (F-3.9).</summary>
    public const string KeepTokenPrefix = "dsx_keep_";

    /// <summary>Refresh tokens start with this, so secret scanners and people can recognise them.</summary>
    public const string RefreshTokenPrefix = "dsx_rt_";

    /// <summary>Second-factor challenges start with this.</summary>
    public const string MfaChallengePrefix = "dsx_mfa_";

    /// <summary>How long a second-factor challenge lasts.</summary>
    public static readonly TimeSpan MfaChallengeLifetime = TimeSpan.FromMinutes(5);

    /// <summary>Wrong codes allowed per challenge (then the user starts again with the password).</summary>
    public const int MfaMaxAttempts = 5;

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

        // Locked addresses are refused before any password check (and alike whether or not an account exists).
        await lockout.ThrowIfLockedAsync(normalized, cancellationToken).ConfigureAwait(false);
        var verifier = await pepper.VerifierAsync(authKey, cancellationToken).ConfigureAwait(false);
        await using var connection = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var account = await ReadAccountAsync(connection, tx, "email_normalized = @k", normalized, cancellationToken).ConfigureAwait(false);
        if (account is null)
        {
            _ = ConstantTime.Equals(verifier, DummyVerifier); // same work as a real comparison
            await lockout.RecordFailureAsync(normalized, cancellationToken).ConfigureAwait(false);
            throw BadCredentials();
        }

        if (!ConstantTime.Equals(verifier, account.Verifier))
        {
            await lockout.RecordFailureAsync(normalized, cancellationToken).ConfigureAwait(false);
            throw BadCredentials();
        }

        if (account.Suspended)
        {
            throw new SignInRejectedException(SignInRejection.Suspended, "This account is suspended.");
        }

        var now = time.GetUtcNow();
        if (await Mfa.IsEnabledAsync(connection, tx, account.Keys.AccountId, cancellationToken).ConfigureAwait(false))
        {
            // Password right, second factor still needed: nothing about the device is stored and no keys leave yet.
            await CheckDeviceAsync(connection, tx, account.Keys.AccountId, deviceId, device, cancellationToken).ConfigureAwait(false);
            var challenge = MfaChallengePrefix + Base64Url.Encode(SecureRandom.GetBytes(32));
            var expires = now + MfaChallengeLifetime;
            await Exec(connection, tx, """
                INSERT INTO mfa_challenges (token_hash, account_id, device_id, device_enc_name, device_platform, device_x25519_pub, device_ed25519_pub, created_at, expires_at)
                VALUES (@h, @a, @d, @n, @p, @x, @e, @now, @exp)
                """, cancellationToken,
                ("h", HashToken(challenge)), ("a", account.Keys.AccountId), ("d", deviceId), ("n", device.EncName), ("p", (short)device.Platform),
                ("x", device.X25519Public), ("e", device.Ed25519Public), ("now", now), ("exp", expires)).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new LoginResult(null, null, account.EmailVerified, false, deviceId, challenge, expires);
        }

        return await FinishLoginAsync(connection, tx, account, deviceId, device, now, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Completes a login that needed a second factor, with a TOTP code or a backup code.</summary>
    /// <exception cref="SignInRejectedException">Wrong code, or the challenge is unknown, used, expired or out of attempts.</exception>
    public async Task<LoginResult> CompleteMfaAsync(string? challenge, string? totpCode, string? backupCode, CancellationToken cancellationToken)
    {
        if (challenge is null || !challenge.StartsWith(MfaChallengePrefix, StringComparison.Ordinal) ||
            !Base64Url.TryDecode(challenge[MfaChallengePrefix.Length..], out var raw) || raw.Length != 32)
        {
            throw ChallengeOver();
        }

        await using var connection = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        Guid accountId, deviceId;
        DeviceInput device;
        int attempts;
        string email;
        var hash = HashToken(challenge);
        await using (var find = new NpgsqlCommand("""
            SELECT c.account_id, c.device_id, c.device_enc_name, c.device_platform, c.device_x25519_pub, c.device_ed25519_pub, c.attempts, a.email_normalized
            FROM mfa_challenges c JOIN accounts a ON a.id = c.account_id
            WHERE c.token_hash = @h AND c.used_at IS NULL AND c.expires_at > @now
            FOR UPDATE OF c
            """, connection, tx))
        {
            find.Parameters.AddWithValue("h", hash);
            find.Parameters.AddWithValue("now", now);
            await using var r = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw ChallengeOver();
            }

            accountId = r.GetGuid(0);
            deviceId = r.GetGuid(1);
            var idBytes = new byte[16];
            _ = deviceId.TryWriteBytes(idBytes, bigEndian: true, out _);
            device = new DeviceInput(idBytes, (byte[])r[2], r.GetInt16(3), (byte[])r[4], (byte[])r[5], 0, []);
            attempts = r.GetInt16(6);
            email = r.GetString(7);
        }

        if (attempts >= MfaMaxAttempts)
        {
            throw ChallengeOver();
        }

        // Wrong codes count towards the same lockout as wrong passwords (otherwise knowing the password would allow
        // unlimited code guessing, five per challenge).
        await lockout.ThrowIfLockedAsync(email, cancellationToken).ConfigureAwait(false);

        var usedBackup = await mfa.VerifySecondFactorAsync(connection, tx, accountId, totpCode, backupCode, cancellationToken).ConfigureAwait(false);
        if (usedBackup is null)
        {
            await Exec(connection, tx, "UPDATE mfa_challenges SET attempts = attempts + 1 WHERE token_hash = @h", cancellationToken, ("h", hash)).ConfigureAwait(false);
            await AuditAsync(connection, tx, accountId, deviceId, AuditEvent.MfaFailed, cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            await lockout.RecordFailureAsync(email, cancellationToken).ConfigureAwait(false);
            throw new SignInRejectedException(SignInRejection.Unauthenticated, "That code isn't right.");
        }

        await Exec(connection, tx, "UPDATE mfa_challenges SET used_at = @now WHERE token_hash = @h", cancellationToken, ("now", now), ("h", hash)).ConfigureAwait(false);
        var account = await ReadAccountAsync(connection, tx, "id = @k", accountId, cancellationToken).ConfigureAwait(false);
        if (account is null || account.Suspended)
        {
            throw ChallengeOver();
        }

        if (usedBackup is true)
        {
            await AuditAsync(connection, tx, accountId, deviceId, AuditEvent.BackupCodeUsed, cancellationToken).ConfigureAwait(false);
        }

        int remaining;
        await using (var count = new NpgsqlCommand("SELECT count(*) FROM mfa_backup_codes WHERE account_id = @a AND used_at IS NULL", connection, tx))
        {
            count.Parameters.AddWithValue("a", accountId);
            remaining = (int)(long)(await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }

        return await FinishLoginAsync(connection, tx, account, deviceId, device, now, remaining, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Keeps an account that's waiting to be deleted (F-3.9), with the token its sign-in returned: cancels the deletion
    /// (its shares and links work again; the account and the people it shares with are emailed) and finishes the
    /// sign-in for the device that signed in.
    /// </summary>
    /// <exception cref="SignInRejectedException">The token is unknown, used or expired: sign in again.</exception>
    public async Task<LoginResult> KeepAccountAsync(string? token, CancellationToken cancellationToken)
    {
        if (token is null || !token.StartsWith(KeepTokenPrefix, StringComparison.Ordinal) ||
            !Base64Url.TryDecode(token[KeepTokenPrefix.Length..], out var raw) || raw.Length != 32)
        {
            throw ChallengeOver();
        }

        await using var connection = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var hash = HashToken(token);
        Guid accountId, deviceId;
        DeviceInput device;
        int? backupCodes;
        await using (var find = new NpgsqlCommand("""
            SELECT t.account_id, t.device_id, t.device_enc_name, t.device_platform, t.device_x25519_pub, t.device_ed25519_pub, t.backup_codes_remaining
            FROM account_keep_tokens t JOIN accounts a ON a.id = t.account_id
            WHERE t.token_hash = @h AND t.used_at IS NULL AND t.expires_at > @now
            FOR UPDATE OF t, a
            """, connection, tx))
        {
            find.Parameters.AddWithValue("h", hash);
            find.Parameters.AddWithValue("now", now);
            await using var r = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw ChallengeOver();
            }

            accountId = r.GetGuid(0);
            deviceId = r.GetGuid(1);
            var idBytes = new byte[16];
            _ = deviceId.TryWriteBytes(idBytes, bigEndian: true, out _);
            device = new DeviceInput(idBytes, (byte[])r[2], r.GetInt16(3), (byte[])r[4], (byte[])r[5], 0, []);
            backupCodes = r.IsDBNull(6) ? null : r.GetInt16(6);
        }

        await Exec(connection, tx, "UPDATE account_keep_tokens SET used_at = @now WHERE token_hash = @h", cancellationToken, ("now", now), ("h", hash)).ConfigureAwait(false);
        await AccountDeletion.CancelAsync(connection, tx, accountId, deletionEmails, audit, now, cancellationToken).ConfigureAwait(false);
        var account = await ReadAccountAsync(connection, tx, "id = @k", accountId, cancellationToken).ConfigureAwait(false);
        if (account is null || account.Suspended)
        {
            throw ChallengeOver();
        }

        return await FinishLoginAsync(connection, tx, account, deviceId, device, now, backupCodes, cancellationToken).ConfigureAwait(false);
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
                   s.revoked_at IS NOT NULL OR d.revoked_at IS NOT NULL OR a.suspended_at IS NOT NULL OR a.deletion_requested_at IS NOT NULL, d.ed25519_pub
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
    /// not suspended or waiting to be deleted. Checked on every authenticated call, so sign-out and revocation take effect immediately.
    /// </summary>
    public async Task<bool> IsSessionActiveAsync(AccessTokenClaims claims, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claims);
        await using var cmd = db.CreateCommand("""
            SELECT EXISTS (
              SELECT 1 FROM sessions s JOIN devices d ON d.id = s.device_id JOIN accounts a ON a.id = s.account_id
              WHERE s.family_id = @f AND s.account_id = @a AND s.device_id = @d AND s.revoked_at IS NULL AND s.expires_at > @now
                AND d.revoked_at IS NULL AND a.suspended_at IS NULL AND a.deletion_requested_at IS NULL)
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

    /// <summary>
    /// Starts a session for a device a signed-in device just approved (F-3.6), and commits <paramref name="tx"/>.
    /// The caller has already checked the approval and registered the device.
    /// </summary>
    internal async Task<LoginResult> StartApprovedSessionAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid accountId, Guid deviceId, CancellationToken ct)
    {
        var account = await ReadAccountAsync(c, tx, "id = @k", accountId, ct).ConfigureAwait(false);
        if (account is null || account.Suspended || account.DeletionRequestedAt is not null)
        {
            throw SignInAgain();
        }

        var now = time.GetUtcNow();
        var family = Guid.CreateVersion7();
        var (refresh, refreshExpires) = await InsertSessionAsync(c, tx, accountId, deviceId, family, now, ct).ConfigureAwait(false);
        await Exec(c, tx, "UPDATE devices SET last_seen_at = @now WHERE id = @d", ct, ("now", now), ("d", deviceId)).ConfigureAwait(false);
        await AuditAsync(c, tx, accountId, deviceId, AuditEvent.SignedIn, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        var (access, accessExpires) = await tokens.IssueAsync(accountId, deviceId, family, ct).ConfigureAwait(false);
        return new LoginResult(new SessionTokens(access, accessExpires, refresh, refreshExpires), account.Keys, account.EmailVerified, true, deviceId);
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

    private static SignInRejectedException ChallengeOver() => new(SignInRejection.Unauthenticated, "This sign-in has expired; start again with your password.");

    private static byte[] HashToken(string token) => Sha256.Hash(System.Text.Encoding.UTF8.GetBytes(token)).AsSpan().ToArray();

    private sealed record AccountRow(AccountKeyMaterialRecord Keys, byte[] Verifier, bool Suspended, bool EmailVerified, string Email, DateTimeOffset? DeletionRequestedAt);

    private static async Task<AccountRow?> ReadAccountAsync(NpgsqlConnection c, NpgsqlTransaction tx, string where, object key, CancellationToken ct)
    {
        await using var find = new NpgsqlCommand($"""
            SELECT id, auth_verifier, suspended_at IS NOT NULL, email_verified_at IS NOT NULL, kdf_memory_kib, kdf_iterations, kdf_salt,
                   wrapped_amk_password, identity_x25519_pub, identity_ed25519_pub, wrapped_identity_x25519, wrapped_identity_ed25519,
                   root_folder_id, root_folder_generation, wrapped_root_folder_key, key_material_version, email_normalized, deletion_requested_at
            FROM accounts WHERE {where}
            """, c, tx);
        find.Parameters.AddWithValue("k", key);
        await using var r = await find.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        var keys = new AccountKeyMaterialRecord(
            r.GetGuid(0), r.GetInt32(4), r.GetInt32(5), (byte[])r[6], (byte[])r[7], (byte[])r[8], (byte[])r[9], (byte[])r[10], (byte[])r[11],
            r.GetGuid(12), r.GetInt16(13), (byte[])r[14], r.GetInt32(15));
        return new AccountRow(keys, (byte[])r[1], r.GetBoolean(2), r.GetBoolean(3), r.GetString(16), r.IsDBNull(17) ? null : r.GetFieldValue<DateTimeOffset>(17));
    }

    private async Task<LoginResult> FinishLoginAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccountRow account, Guid deviceId, DeviceInput device, DateTimeOffset now, int? backupCodesRemaining, CancellationToken ct)
    {
        var accountId = account.Keys.AccountId;
        if (account.DeletionRequestedAt is { } requested)
        {
            // Waiting to be deleted (F-3.9): the password (and second factor) were right, so say when, and hand out a
            // token to keep the account with; no device is stored, no session starts and no keys leave yet.
            await CheckDeviceAsync(c, tx, accountId, deviceId, device, ct).ConfigureAwait(false);
            var keep = KeepTokenPrefix + Base64Url.Encode(SecureRandom.GetBytes(32));
            await Exec(c, tx, """
                INSERT INTO account_keep_tokens (token_hash, account_id, device_id, device_enc_name, device_platform, device_x25519_pub, device_ed25519_pub, backup_codes_remaining, created_at, expires_at)
                VALUES (@h, @a, @d, @n, @p, @x, @e, @b, @now, @exp)
                """, ct,
                ("h", HashToken(keep)), ("a", accountId), ("d", deviceId), ("n", device.EncName), ("p", (short)device.Platform),
                ("x", device.X25519Public), ("e", device.Ed25519Public), ("b", backupCodesRemaining is { } b ? (object)(short)b : DBNull.Value),
                ("now", now), ("exp", now + Data.AccountDeletionPolicy.KeepTokenLifetime)).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            await lockout.ResetAsync(account.Email, ct).ConfigureAwait(false);
            return new LoginResult(null, null, account.EmailVerified, false, deviceId, DeletionScheduledAt: Data.AccountDeletionPolicy.DeletesAt(requested), KeepToken: keep);
        }

        var newDevice = await AttachDeviceAsync(c, tx, accountId, deviceId, device, now, ct).ConfigureAwait(false);
        var family = Guid.CreateVersion7();
        var (refresh, refreshExpires) = await InsertSessionAsync(c, tx, accountId, deviceId, family, now, ct).ConfigureAwait(false);
        if (newDevice)
        {
            await AuditAsync(c, tx, accountId, deviceId, AuditEvent.DeviceAdded, ct).ConfigureAwait(false);
        }

        await AuditAsync(c, tx, accountId, deviceId, AuditEvent.SignedIn, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        await lockout.ResetAsync(account.Email, ct).ConfigureAwait(false); // only a complete sign-in clears failures

        var (access, accessExpires) = await tokens.IssueAsync(accountId, deviceId, family, ct).ConfigureAwait(false);
        return new LoginResult(new SessionTokens(access, accessExpires, refresh, refreshExpires), account.Keys, account.EmailVerified, newDevice, deviceId, BackupCodesRemaining: backupCodesRemaining);
    }

    /// <summary>A device signing in again must be this account's, with the same keys, and not revoked. Returns whether it exists.</summary>
    private static async Task<bool> CheckDeviceAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid accountId, Guid deviceId, DeviceInput d, CancellationToken ct)
    {
        await using var existing = new NpgsqlCommand("SELECT account_id, x25519_pub, ed25519_pub, revoked_at IS NOT NULL FROM devices WHERE id = @id FOR UPDATE", c, tx);
        existing.Parameters.AddWithValue("id", deviceId);
        await using var r = await existing.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false))
        {
            return false;
        }

        if (r.GetGuid(0) != accountId || !ConstantTime.Equals((byte[])r[1], d.X25519Public) || !ConstantTime.Equals((byte[])r[2], d.Ed25519Public))
        {
            throw new SignInRejectedException(SignInRejection.DeviceIdInUse, "That device ID is already in use; generate a new one and retry.");
        }

        return r.GetBoolean(3)
            ? throw new SignInRejectedException(SignInRejection.DeviceRevoked, "This device was signed out remotely. Sign in as a new device.")
            : true;
    }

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

    private Task AuditAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid accountId, Guid deviceId, AuditEvent e, CancellationToken ct) =>
        audit.WriteAsync(c, tx, accountId, deviceId, e, ct);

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
        _ = await CheckDeviceAsync(c, tx, accountId, deviceId, d, ct).ConfigureAwait(false);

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
