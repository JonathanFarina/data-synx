using System.Buffers.Binary;
using DataSynx.Core.Accounts;
using DataSynx.Core.Crypto;
using DataSynx.Mail;
using DataSynx.Secrets;
using Npgsql;

namespace DataSynx.Api.Accounts;

/// <summary>Why a password change or recovery was refused. Messages are safe to return.</summary>
public sealed class KeyChangeRejectedException(KeyChangeRejection reason, string message) : Exception(message)
{
    /// <summary>The reason.</summary>
    public KeyChangeRejection Reason { get; } = reason;
}

/// <summary>Kinds of refusal.</summary>
public enum KeyChangeRejection
{
    /// <summary>Malformed request.</summary>
    Invalid,

    /// <summary>Wrong password, recovery key or code; or the recovery has expired.</summary>
    Unauthenticated,

    /// <summary>The account's keys changed since the client read them (another device changed the password): start again.</summary>
    Conflict,
}

/// <summary>New password material from the client (raw bytes as received). The AMK itself never changes.</summary>
public sealed record NewPasswordMaterial(uint KdfAlgorithm, uint KdfMemoryKiB, uint KdfIterations, byte[] KdfSalt, byte[] AuthKey, byte[] WrappedAmkPassword);

/// <summary>
/// What StartRecovery returns: everything the client needs to unlock with its recovery key. <c>Keys.WrappedAmkPassword</c>
/// is always empty: it's the one wrap a password guesser could attack offline, so it's only released after sign-in.
/// </summary>
public sealed record RecoveryStart(string Challenge, AccountKeyMaterialRecord Keys, byte[] WrappedAmkRecovery, bool SecondFactorRequired, DateTimeOffset ExpiresAt);

/// <summary>
/// Changing the password and recovering with the recovery key (F-3.5). Neither touches the account master key (AMK),
/// so every file, folder and received share stays decryptable: only the AMK's password wrap (and, on recovery, its
/// recovery wrap) is replaced. Both bump <c>key_material_version</c>, sign other sessions out and email the owner.
/// </summary>
public sealed class AccountKeyChanges(NpgsqlDataSource db, AuthPepper pepper, ServerSecretStore secrets, Mfa mfa, SignIn signIn, AuditLog audit, TimeProvider time)
{
    /// <summary>How long a recovery challenge lasts.</summary>
    public static readonly TimeSpan RecoveryLifetime = TimeSpan.FromMinutes(15);

    /// <summary>Failed completions allowed per recovery challenge.</summary>
    public const int RecoveryMaxAttempts = 5;

    /// <summary>Recovery challenges start with this.</summary>
    public const string RecoveryPrefix = "dsx_rec_";

    /// <summary>Size of a key wrapped by the client's KeyWrap v1 (version ‖ nonce ‖ ciphertext ‖ tag); decoys match it.</summary>
    internal const int WrappedKeySize = 1 + 12 + 32 + 16;

    /// <summary>Changes the password for a signed-in session. Other sessions are signed out.</summary>
    /// <exception cref="KeyChangeRejectedException">Wrong current password, malformed material, or a concurrent change.</exception>
    public async Task<int> ChangePasswordAsync(AccessTokenClaims claims, byte[]? currentAuthKey, NewPasswordMaterial material, int expectedKeyMaterialVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claims);
        Validate(material);
        if (currentAuthKey is not { Length: 32 })
        {
            throw Invalid("current_auth_key must be 32 bytes");
        }

        var currentVerifier = await pepper.VerifierAsync(currentAuthKey, cancellationToken).ConfigureAwait(false);
        var newVerifier = await pepper.VerifierAsync(material.AuthKey, cancellationToken).ConfigureAwait(false);
        await using var connection = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        string email;
        await using (var find = new NpgsqlCommand("SELECT auth_verifier, key_material_version, email_normalized FROM accounts WHERE id = @a FOR UPDATE", connection, tx))
        {
            find.Parameters.AddWithValue("a", claims.AccountId);
            await using var r = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await r.ReadAsync(cancellationToken).ConfigureAwait(false) || !ConstantTime.Equals(currentVerifier, (byte[])r[0]))
            {
                throw new KeyChangeRejectedException(KeyChangeRejection.Unauthenticated, "Your current password isn't right.");
            }

            if (r.GetInt32(1) != expectedKeyMaterialVersion)
            {
                throw Conflict();
            }

            email = r.GetString(2);
        }

        var version = await UpdatePasswordAsync(connection, tx, claims.AccountId, material, newVerifier, null, cancellationToken).ConfigureAwait(false);
        await Exec(connection, tx, "UPDATE sessions SET revoked_at = @now, revoke_reason = @r WHERE account_id = @a AND family_id <> @f AND revoked_at IS NULL", cancellationToken,
            ("now", time.GetUtcNow()), ("r", (short)SessionRevokeReason.PasswordChanged), ("a", claims.AccountId), ("f", claims.SessionFamilyId)).ConfigureAwait(false);
        await Audit(connection, tx, claims.AccountId, claims.DeviceId, AuditEvent.PasswordChanged, cancellationToken).ConfigureAwait(false);
        await EmailOutbox.EnqueueAsync(connection, tx, EmailKind.PasswordChanged, EmailTemplates.PasswordChanged(email), cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return version;
    }

    /// <summary>
    /// Replaces the recovery wrap of the AMK while signed in (F-8.6): the current password is checked as for a password
    /// change, and the key material moves on a version. Other sessions carry on (the password didn't change).
    /// </summary>
    public async Task<int> ReplaceRecoveryKeyAsync(AccessTokenClaims claims, byte[]? currentAuthKey, byte[]? wrappedAmkRecovery, int expectedKeyMaterialVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claims);
        if (currentAuthKey is not { Length: 32 })
        {
            throw Invalid("current_auth_key must be 32 bytes");
        }

        if (wrappedAmkRecovery is null || wrappedAmkRecovery.Length is < 32 or > 512)
        {
            throw Invalid("wrapped_amk_recovery must be 32–512 bytes");
        }

        var currentVerifier = await pepper.VerifierAsync(currentAuthKey, cancellationToken).ConfigureAwait(false);
        await using var connection = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        string email;
        await using (var find = new NpgsqlCommand("SELECT auth_verifier, key_material_version, email_normalized FROM accounts WHERE id = @a FOR UPDATE", connection, tx))
        {
            find.Parameters.AddWithValue("a", claims.AccountId);
            await using var r = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await r.ReadAsync(cancellationToken).ConfigureAwait(false) || !ConstantTime.Equals(currentVerifier, (byte[])r[0]))
            {
                throw new KeyChangeRejectedException(KeyChangeRejection.Unauthenticated, "Your current password isn't right.");
            }

            if (r.GetInt32(1) != expectedKeyMaterialVersion)
            {
                throw Conflict();
            }

            email = r.GetString(2);
        }

        int version;
        await using (var update = new NpgsqlCommand("UPDATE accounts SET wrapped_amk_recovery = @w, key_material_version = key_material_version + 1, updated_at = @now WHERE id = @a RETURNING key_material_version", connection, tx))
        {
            update.Parameters.AddWithValue("w", wrappedAmkRecovery);
            update.Parameters.AddWithValue("now", time.GetUtcNow());
            update.Parameters.AddWithValue("a", claims.AccountId);
            version = (int)(await update.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }

        await Audit(connection, tx, claims.AccountId, claims.DeviceId, AuditEvent.RecoveryKeyReplaced, cancellationToken).ConfigureAwait(false);
        await EmailOutbox.EnqueueAsync(connection, tx, EmailKind.RecoveryKeyReplaced, EmailTemplates.RecoveryKeyReplaced(email), cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return version;
    }

    /// <summary>
    /// Starts a recovery. Unknown addresses get a decoy of the same shape (stable per address, from a server secret),
    /// so the reply doesn't reveal whether an account exists. With <paramref name="emailCode"/>, an account with
    /// two-factor on is also sent a one-time code that can stand in for the lost second factor.
    /// </summary>
    public async Task<RecoveryStart> StartRecoveryAsync(string? email, bool emailCode, CancellationToken cancellationToken)
    {
        var normalized = EmailAddresses.Normalize(email) ?? throw Invalid("email is not a valid address");
        var challenge = RecoveryPrefix + Base64Url.Encode(SecureRandom.GetBytes(32));
        var now = time.GetUtcNow();
        var expires = now + RecoveryLifetime;
        await using var connection = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        AccountKeyMaterialRecord keys;
        byte[] wrappedRecovery;
        await using (var find = new NpgsqlCommand("""
            SELECT id, kdf_memory_kib, kdf_iterations, kdf_salt, identity_x25519_pub, identity_ed25519_pub, wrapped_identity_x25519, wrapped_identity_ed25519,
                   root_folder_id, root_folder_generation, wrapped_root_folder_key, key_material_version, wrapped_amk_recovery
            FROM accounts WHERE email_normalized = @e AND suspended_at IS NULL
            """, connection, tx))
        {
            find.Parameters.AddWithValue("e", normalized);
            AccountKeyMaterialRecord? found = null;
            wrappedRecovery = [];
            await using (var r = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                if (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    found = new AccountKeyMaterialRecord(r.GetGuid(0), r.GetInt32(1), r.GetInt32(2), (byte[])r[3], [], (byte[])r[4], (byte[])r[5], (byte[])r[6], (byte[])r[7],
                        r.GetGuid(8), r.GetInt16(9), (byte[])r[10], r.GetInt32(11));
                    wrappedRecovery = (byte[])r[12];
                }
            }

            if (found is null)
            {
                return await DecoyAsync(normalized, challenge, expires, cancellationToken).ConfigureAwait(false);
            }

            keys = found;
        }

        var accountId = keys.AccountId;
        var mfaOn = await Mfa.IsEnabledAsync(connection, tx, accountId, cancellationToken).ConfigureAwait(false);
        byte[]? codeHash = null;
        if (mfaOn && emailCode)
        {
            var code = (BinaryPrimitives.ReadUInt32BigEndian(SecureRandom.GetBytes(4)) % 100_000_000).ToString("D8", System.Globalization.CultureInfo.InvariantCulture);
            codeHash = EmailCodeHash(challenge, code);
            await EmailOutbox.EnqueueAsync(connection, tx, EmailKind.RecoveryCode, EmailTemplates.RecoveryCode(normalized, code, RecoveryLifetime), cancellationToken).ConfigureAwait(false);
        }

        await using (var insert = new NpgsqlCommand("INSERT INTO recovery_challenges (token_hash, account_id, email_code_hash, created_at, expires_at) VALUES (@h, @a, @c, @now, @exp)", connection, tx))
        {
            insert.Parameters.AddWithValue("h", Hash(challenge));
            insert.Parameters.AddWithValue("a", accountId);
            insert.Parameters.Add(new NpgsqlParameter<byte[]?>("c", codeHash) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bytea });
            insert.Parameters.AddWithValue("now", now);
            insert.Parameters.AddWithValue("exp", expires);
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new RecoveryStart(challenge, keys, wrappedRecovery, mfaOn, expires);
    }

    /// <summary>
    /// Completes a recovery: the identity-key signature proves the client unlocked the AMK with the recovery key. Sets
    /// the new password and recovery key, signs every session out and emails the owner. With two-factor on, a TOTP or
    /// backup code is needed, or the emailed code (which also turns two-factor off, since the user has lost it).
    /// </summary>
    /// <exception cref="KeyChangeRejectedException">Refused.</exception>
    public async Task CompleteRecoveryAsync(string? challenge, NewPasswordMaterial material, byte[]? wrappedAmkRecovery, byte[]? signature,
        string? totpCode, string? backupCode, string? emailCode, CancellationToken cancellationToken)
    {
        Validate(material);
        if (wrappedAmkRecovery is null || wrappedAmkRecovery.Length is < 32 or > 512)
        {
            throw Invalid("wrapped_amk_recovery must be 32–512 bytes (recovery replaces the recovery key)");
        }

        if (challenge is null || !challenge.StartsWith(RecoveryPrefix, StringComparison.Ordinal) ||
            !Base64Url.TryDecode(challenge[RecoveryPrefix.Length..], out var raw) || raw.Length != 32)
        {
            throw Expired();
        }

        var newVerifier = await pepper.VerifierAsync(material.AuthKey, cancellationToken).ConfigureAwait(false);
        await using var connection = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var hash = Hash(challenge);
        Guid accountId;
        byte[]? emailCodeHash;
        byte[] identityPublic;
        string email;
        await using (var find = new NpgsqlCommand("""
            SELECT c.account_id, c.email_code_hash, c.attempts, a.identity_ed25519_pub, a.email_normalized
            FROM recovery_challenges c JOIN accounts a ON a.id = c.account_id
            WHERE c.token_hash = @h AND c.used_at IS NULL AND c.expires_at > @now AND a.suspended_at IS NULL
            FOR UPDATE OF c
            """, connection, tx))
        {
            find.Parameters.AddWithValue("h", hash);
            find.Parameters.AddWithValue("now", now);
            await using var r = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await r.ReadAsync(cancellationToken).ConfigureAwait(false) || r.GetInt16(2) >= RecoveryMaxAttempts)
            {
                throw Expired();
            }

            accountId = r.GetGuid(0);
            emailCodeHash = r.IsDBNull(1) ? null : (byte[])r[1];
            identityPublic = (byte[])r[3];
            email = r.GetString(4);
        }

        var proven = RecoveryProof.Verify(signature, identityPublic, accountId, challenge, (int)material.KdfMemoryKiB, (int)material.KdfIterations,
            material.KdfSalt, material.AuthKey, material.WrappedAmkPassword, wrappedAmkRecovery);
        var resetMfa = false;
        if (proven && await Mfa.IsEnabledAsync(connection, tx, accountId, cancellationToken).ConfigureAwait(false))
        {
            if (!string.IsNullOrEmpty(emailCode))
            {
                proven = emailCodeHash is not null && emailCode.Length == 8 && ConstantTime.Equals(EmailCodeHash(challenge, emailCode), emailCodeHash);
                resetMfa = proven;
            }
            else
            {
                proven = await mfa.VerifySecondFactorAsync(connection, tx, accountId, totpCode, backupCode, cancellationToken).ConfigureAwait(false) is not null;
            }
        }

        if (!proven)
        {
            await Exec(connection, tx, "UPDATE recovery_challenges SET attempts = attempts + 1 WHERE token_hash = @h", cancellationToken, ("h", hash)).ConfigureAwait(false);
            await Audit(connection, tx, accountId, null, AuditEvent.RecoveryFailed, cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            throw new KeyChangeRejectedException(KeyChangeRejection.Unauthenticated, RecoveryFailedMessage);
        }

        await Exec(connection, tx, "UPDATE recovery_challenges SET used_at = @now WHERE token_hash = @h", cancellationToken, ("now", now), ("h", hash)).ConfigureAwait(false);
        await UpdatePasswordAsync(connection, tx, accountId, material, newVerifier, wrappedAmkRecovery, cancellationToken).ConfigureAwait(false);
        await Exec(connection, tx, "UPDATE sessions SET revoked_at = @now, revoke_reason = @r WHERE account_id = @a AND revoked_at IS NULL", cancellationToken,
            ("now", now), ("r", (short)SessionRevokeReason.AccountRecovered), ("a", accountId)).ConfigureAwait(false);
        if (resetMfa)
        {
            await Exec(connection, tx, "DELETE FROM mfa_totp WHERE account_id = @a", cancellationToken, ("a", accountId)).ConfigureAwait(false);
            await Exec(connection, tx, "DELETE FROM mfa_backup_codes WHERE account_id = @a", cancellationToken, ("a", accountId)).ConfigureAwait(false);
            await Audit(connection, tx, accountId, null, AuditEvent.MfaDisabled, cancellationToken).ConfigureAwait(false);
        }

        await Audit(connection, tx, accountId, null, AuditEvent.AccountRecovered, cancellationToken).ConfigureAwait(false);
        await EmailOutbox.EnqueueAsync(connection, tx, EmailKind.AccountRecovered, EmailTemplates.AccountRecovered(email, resetMfa), cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static KeyChangeRejectedException Invalid(string why) => new(KeyChangeRejection.Invalid, "Invalid request: " + why + ".");

    private static KeyChangeRejectedException Conflict() => new(KeyChangeRejection.Conflict, "Your account's keys were changed on another device. Sign in again and retry.");

    // One message for "expired or unknown" and "wrong key or code": a decoy's challenge is never stored, so different
    // messages would tell decoys from real accounts.
    private static KeyChangeRejectedException Expired() => new(KeyChangeRejection.Unauthenticated, RecoveryFailedMessage);

    private const string RecoveryFailedMessage = "The recovery key or code isn't right, or this recovery has expired. Start again if needed.";

    private static byte[] Hash(string token) => Sha256.Hash(System.Text.Encoding.UTF8.GetBytes(token)).AsSpan().ToArray();

    private static byte[] EmailCodeHash(string challenge, string code) =>
        Sha256.Hash([.. "dsx/recovery-email-code/v1\0"u8, .. Hash(challenge), .. System.Text.Encoding.ASCII.GetBytes(code)]).AsSpan().ToArray();

    private static void Validate(NewPasswordMaterial m)
    {
        ArgumentNullException.ThrowIfNull(m);
        if (m.KdfAlgorithm != 1)
        {
            throw Invalid("kdf.algorithm must be 1 (Argon2id)");
        }

        try
        {
            _ = new Argon2idParameters((int)Math.Min(m.KdfMemoryKiB, int.MaxValue), (int)Math.Min(m.KdfIterations, int.MaxValue));
        }
        catch (ArgumentException)
        {
            throw Invalid("kdf parameters are outside the accepted range");
        }

        if (m.KdfSalt is not { Length: 16 })
        {
            throw Invalid("kdf.salt must be 16 bytes");
        }

        if (m.AuthKey is not { Length: 32 })
        {
            throw Invalid("auth_key must be 32 bytes");
        }

        if (m.WrappedAmkPassword is null || m.WrappedAmkPassword.Length is < 32 or > 512)
        {
            throw Invalid("wrapped_amk_password must be 32–512 bytes");
        }
    }

    private async Task<int> UpdatePasswordAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid accountId, NewPasswordMaterial m, byte[] verifier, byte[]? wrappedAmkRecovery, CancellationToken ct)
    {
        await using var update = new NpgsqlCommand("""
            UPDATE accounts SET kdf_salt = @salt, kdf_memory_kib = @mem, kdf_iterations = @it, auth_verifier = @v, auth_pepper_id = @pid,
                   wrapped_amk_password = @w, wrapped_amk_recovery = COALESCE(@wr, wrapped_amk_recovery),
                   key_material_version = key_material_version + 1, updated_at = @now
            WHERE id = @a
            RETURNING key_material_version
            """, c, tx);
        update.Parameters.AddWithValue("salt", m.KdfSalt);
        update.Parameters.AddWithValue("mem", (int)m.KdfMemoryKiB);
        update.Parameters.AddWithValue("it", (int)m.KdfIterations);
        update.Parameters.AddWithValue("v", verifier);
        update.Parameters.AddWithValue("pid", AuthPepper.CurrentId);
        update.Parameters.AddWithValue("w", m.WrappedAmkPassword);
        update.Parameters.Add(new NpgsqlParameter<byte[]?>("wr", wrappedAmkRecovery) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bytea });
        update.Parameters.AddWithValue("now", time.GetUtcNow());
        update.Parameters.AddWithValue("a", accountId);
        return (int)(await update.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    /// <summary>
    /// A plausible reply for an address with no account: a UUIDv7-shaped ID and random-looking wrapped keys, all derived
    /// from a server secret so repeated calls agree. Nothing is stored, so completing it always fails.
    /// </summary>
    private async Task<RecoveryStart> DecoyAsync(string normalizedEmail, string challenge, DateTimeOffset expires, CancellationToken ct)
    {
        var key = await secrets.GetOrCreateAsync(SecretPurposes.RecoveryDecoyKey, 32, ct).ConfigureAwait(false);
        byte[] Derive(string label, int length)
        {
            var output = new List<byte>(length);
            for (byte block = 0; output.Count < length; block++)
            {
                output.AddRange(HmacSha256.Compute(key, [.. System.Text.Encoding.UTF8.GetBytes("dsx/recovery-decoy/v1\0" + label + "\0" + normalizedEmail), block]));
            }

            return output.GetRange(0, length).ToArray();
        }

        Guid V7(string label)
        {
            // UUIDv7: a 48-bit millisecond timestamp (placed in a fixed past window), version 7, RFC 4122 variant.
            var id = Derive(label, 16);
            var windowStart = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
            var ms = windowStart + (long)(BinaryPrimitives.ReadUInt64BigEndian(id) % (ulong)TimeSpan.FromDays(150).TotalMilliseconds);
            for (var i = 0; i < 6; i++)
            {
                id[i] = (byte)(ms >> (40 - (8 * i)));
            }

            id[6] = (byte)(0x70 | (id[6] & 0x0f));
            id[8] = (byte)(0x80 | (id[8] & 0x3f));
            return new Guid(id, bigEndian: true);
        }

        byte[] Wrapped(string label)
        {
            var w = Derive(label, WrappedKeySize);
            w[0] = 1; // KeyWrap version byte
            return w;
        }

        // The KDF parameters and salt match what PreLogin says for this address, so the two can't be played off each other.
        var (memory, iterations, salt) = await signIn.PreLoginAsync(normalizedEmail, ct).ConfigureAwait(false);
        var keys = new AccountKeyMaterialRecord(
            V7("account"), memory, iterations, salt, [], Derive("identity-x25519-pub", 32), Derive("identity-ed25519-pub", 32),
            Wrapped("identity-x25519"), Wrapped("identity-ed25519"), V7("root"), 0, Wrapped("root-folder"), 1);
        var mfaOn = Derive("mfa", 1)[0] < 64; // a quarter of decoys "have two-factor"
        return new RecoveryStart(challenge, keys, Wrapped("amk-recovery"), mfaOn, expires);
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

    private Task Audit(NpgsqlConnection c, NpgsqlTransaction tx, Guid accountId, Guid? deviceId, AuditEvent e, CancellationToken ct) =>
        audit.WriteAsync(c, tx, accountId, deviceId, e, ct);
}
