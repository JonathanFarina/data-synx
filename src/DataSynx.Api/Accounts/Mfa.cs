using DataSynx.Core.Crypto;
using DataSynx.Core.Text;
using DataSynx.Secrets;
using Npgsql;

namespace DataSynx.Api.Accounts;

/// <summary>Why an MFA call was refused. Messages are safe to return.</summary>
public sealed class MfaRejectedException(MfaRejection reason, string message) : Exception(message)
{
    /// <summary>The reason.</summary>
    public MfaRejection Reason { get; } = reason;
}

/// <summary>Kinds of refusal.</summary>
public enum MfaRejection
{
    /// <summary>The code (or password) is wrong.</summary>
    WrongCode,

    /// <summary>The operation doesn't fit the current state (not enrolling, already on, not on).</summary>
    WrongState,
}

/// <summary>A started TOTP enrollment: the secret to put in the authenticator app.</summary>
public sealed record TotpEnrollment(string SecretBase32, Uri OtpAuthUri);

/// <summary>
/// Two-factor sign-in (F-3.4): TOTP (RFC 6238, the authenticator-app standard) plus single-use backup codes.
/// <list type="bullet">
/// <item>The TOTP secret is a server-held authentication factor, not a data key: it's envelope-encrypted under the
/// master key (F-2.6) with a per-account purpose, and is never returned again after enrollment.</item>
/// <item>Codes are accepted for the current step ±1 (clock drift), and each step works once (replay protection).</item>
/// <item>Backup codes (10, about 49 bits each) are stored as <c>HMAC(server secret, account ‖ code)</c>, so a database
/// leak alone can't brute-force them. Each works once.</item>
/// <item>Turning MFA off or regenerating backup codes needs the password (AuthKey) <i>and</i> a second-factor code.</item>
/// </list>
/// </summary>
public sealed class Mfa(NpgsqlDataSource db, ServerSecretProtector protector, ServerSecretStore secrets, AuthPepper pepper, TimeProvider time)
{
    /// <summary>Backup codes issued at a time.</summary>
    public const int BackupCodeCount = 10;

    private const string BackupAlphabet = "ABCDEFGHJKMNPQRSTVWXYZ23456789"; // no 0/O, 1/I/L, U
    private const int BackupCodeLength = 10;

    /// <summary>Starts (or restarts) TOTP enrollment. Refused while MFA is already on.</summary>
    public async Task<TotpEnrollment> BeginTotpAsync(Guid accountId, CancellationToken cancellationToken)
    {
        using var secret = SecretBytes.Random(Totp.SecretSize);
        var envelope = await protector.ProtectAsync(SecretPurposes.TotpSecret(accountId), secret.Span.ToArray(), cancellationToken).ConfigureAwait(false);
        await using var connection = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        string email;
        await using (var cmd = new NpgsqlCommand("SELECT email_normalized FROM accounts WHERE id = @a", connection, tx))
        {
            cmd.Parameters.AddWithValue("a", accountId);
            email = (string)(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }

        await using (var upsert = new NpgsqlCommand("""
            INSERT INTO mfa_totp (account_id, secret_enc, created_at) VALUES (@a, @s, @now)
            ON CONFLICT (account_id) DO UPDATE SET secret_enc = EXCLUDED.secret_enc, created_at = EXCLUDED.created_at, last_used_step = NULL
            WHERE mfa_totp.confirmed_at IS NULL
            """, connection, tx))
        {
            upsert.Parameters.AddWithValue("a", accountId);
            upsert.Parameters.AddWithValue("s", envelope);
            upsert.Parameters.AddWithValue("now", time.GetUtcNow());
            if (await upsert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            {
                throw new MfaRejectedException(MfaRejection.WrongState, "Two-factor sign-in is already on.");
            }
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        var b32 = Base32.Encode(secret.Span);
        var label = Uri.EscapeDataString("DataSynx:" + email);
        return new TotpEnrollment(b32, new Uri($"otpauth://totp/{label}?secret={b32}&issuer=DataSynx&algorithm=SHA1&digits=6&period={Totp.StepSeconds}"));
    }

    /// <summary>Confirms enrollment with a code from the app, turns MFA on, and returns the first backup codes.</summary>
    public async Task<IReadOnlyList<string>> ConfirmTotpAsync(Guid accountId, Guid deviceId, string? code, CancellationToken cancellationToken)
    {
        await using var connection = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var state = await TotpStateAsync(connection, tx, accountId, cancellationToken).ConfigureAwait(false);
        if (state is not { Confirmed: false })
        {
            throw new MfaRejectedException(MfaRejection.WrongState, state is null ? "Start two-factor setup first." : "Two-factor sign-in is already on.");
        }

        if (!await CheckTotpAsync(connection, tx, accountId, state, code, cancellationToken).ConfigureAwait(false))
        {
            throw WrongCode();
        }

        await Exec(connection, tx, "UPDATE mfa_totp SET confirmed_at = @now WHERE account_id = @a", cancellationToken, ("now", time.GetUtcNow()), ("a", accountId)).ConfigureAwait(false);
        var codes = await ReplaceBackupCodesAsync(connection, tx, accountId, cancellationToken).ConfigureAwait(false);
        await Audit(connection, tx, accountId, deviceId, AuditEvent.MfaEnabled, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return codes;
    }

    /// <summary>Turns MFA off. Needs the AuthKey and a TOTP or backup code.</summary>
    public async Task DisableAsync(Guid accountId, Guid deviceId, byte[]? authKey, string? totpCode, string? backupCode, CancellationToken cancellationToken)
    {
        await using var connection = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await StepUpAsync(connection, tx, accountId, authKey, totpCode, backupCode, cancellationToken).ConfigureAwait(false);
        await Exec(connection, tx, "DELETE FROM mfa_totp WHERE account_id = @a", cancellationToken, ("a", accountId)).ConfigureAwait(false);
        await Exec(connection, tx, "DELETE FROM mfa_backup_codes WHERE account_id = @a", cancellationToken, ("a", accountId)).ConfigureAwait(false);
        await Audit(connection, tx, accountId, deviceId, AuditEvent.MfaDisabled, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Replaces the backup codes. Needs the AuthKey and a TOTP or backup code.</summary>
    public async Task<IReadOnlyList<string>> RegenerateBackupCodesAsync(Guid accountId, Guid deviceId, byte[]? authKey, string? totpCode, string? backupCode, CancellationToken cancellationToken)
    {
        await using var connection = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await StepUpAsync(connection, tx, accountId, authKey, totpCode, backupCode, cancellationToken).ConfigureAwait(false);
        var codes = await ReplaceBackupCodesAsync(connection, tx, accountId, cancellationToken).ConfigureAwait(false);
        await Audit(connection, tx, accountId, deviceId, AuditEvent.BackupCodesRegenerated, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return codes;
    }

    /// <summary>Whether MFA is on, and how many unused backup codes remain.</summary>
    public async Task<(bool Enabled, int BackupCodesRemaining)> StatusAsync(Guid accountId, CancellationToken cancellationToken)
    {
        await using var cmd = db.CreateCommand("""
            SELECT EXISTS (SELECT 1 FROM mfa_totp WHERE account_id = @a AND confirmed_at IS NOT NULL),
                   (SELECT count(*) FROM mfa_backup_codes WHERE account_id = @a AND used_at IS NULL)
            """);
        cmd.Parameters.AddWithValue("a", accountId);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await r.ReadAsync(cancellationToken).ConfigureAwait(false);
        return (r.GetBoolean(0), (int)r.GetInt64(1));
    }

    /// <summary>Whether the account has MFA on (inside a transaction).</summary>
    internal static async Task<bool> IsEnabledAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid accountId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM mfa_totp WHERE account_id = @a AND confirmed_at IS NOT NULL)", c, tx);
        cmd.Parameters.AddWithValue("a", accountId);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
    }

    /// <summary>
    /// Checks a second factor: a TOTP code (current step ±1, each step once) or an unused backup code (then spent).
    /// Returns null if neither matches; otherwise whether a backup code was used.
    /// </summary>
    internal async Task<bool?> VerifySecondFactorAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid accountId, string? totpCode, string? backupCode, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(totpCode))
        {
            var state = await TotpStateAsync(c, tx, accountId, ct).ConfigureAwait(false);
            return state is { Confirmed: true } && await CheckTotpAsync(c, tx, accountId, state, totpCode, ct).ConfigureAwait(false) ? false : null;
        }

        if (NormalizeBackupCode(backupCode) is { } normalized)
        {
            await using var use = new NpgsqlCommand("UPDATE mfa_backup_codes SET used_at = @now WHERE account_id = @a AND code_hash = @h AND used_at IS NULL", c, tx);
            use.Parameters.AddWithValue("now", time.GetUtcNow());
            use.Parameters.AddWithValue("a", accountId);
            use.Parameters.AddWithValue("h", await BackupHashAsync(accountId, normalized, ct).ConfigureAwait(false));
            return await use.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1 ? true : null;
        }

        return null;
    }

    /// <summary>Canonical form of a backup code as typed (case, spaces and dashes ignored), or null if it can't be one.</summary>
    internal static string? NormalizeBackupCode(string? typed)
    {
        if (typed is null)
        {
            return null;
        }

        var s = new string(typed.Where(ch => ch is not ('-' or ' ')).Select(char.ToUpperInvariant).ToArray());
        return s.Length == BackupCodeLength && s.All(ch => BackupAlphabet.Contains(ch, StringComparison.Ordinal)) ? s : null;
    }

    private static MfaRejectedException WrongCode() => new(MfaRejection.WrongCode, "That code isn't right.");

    private async Task StepUpAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid accountId, byte[]? authKey, string? totpCode, string? backupCode, CancellationToken ct)
    {
        if (!await IsEnabledAsync(c, tx, accountId, ct).ConfigureAwait(false))
        {
            throw new MfaRejectedException(MfaRejection.WrongState, "Two-factor sign-in is off.");
        }

        var verifier = authKey is { Length: 32 } ? await pepper.VerifierAsync(authKey, ct).ConfigureAwait(false) : new byte[32];
        await using (var cmd = new NpgsqlCommand("SELECT auth_verifier FROM accounts WHERE id = @a FOR UPDATE", c, tx))
        {
            cmd.Parameters.AddWithValue("a", accountId);
            var stored = (byte[])(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
            if (authKey is not { Length: 32 } || !ConstantTime.Equals(verifier, stored))
            {
                throw new MfaRejectedException(MfaRejection.WrongCode, "Your password or code isn't right.");
            }
        }

        if (await VerifySecondFactorAsync(c, tx, accountId, totpCode, backupCode, ct).ConfigureAwait(false) is null)
        {
            throw new MfaRejectedException(MfaRejection.WrongCode, "Your password or code isn't right.");
        }
    }

    private sealed record TotpState(byte[] Envelope, bool Confirmed, long? LastUsedStep);

    private static async Task<TotpState?> TotpStateAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid accountId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT secret_enc, confirmed_at IS NOT NULL, last_used_step FROM mfa_totp WHERE account_id = @a FOR UPDATE", c, tx);
        cmd.Parameters.AddWithValue("a", accountId);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await r.ReadAsync(ct).ConfigureAwait(false) ? new TotpState((byte[])r[0], r.GetBoolean(1), r.IsDBNull(2) ? null : r.GetInt64(2)) : null;
    }

    private async Task<bool> CheckTotpAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid accountId, TotpState state, string? code, CancellationToken ct)
    {
        using var secret = await protector.UnprotectAsync(SecretPurposes.TotpSecret(accountId), state.Envelope, ct).ConfigureAwait(false);
        var step = Totp.Match(secret, code?.Trim(), Totp.Step(time.GetUtcNow().ToUnixTimeSeconds()));
        if (step is not { } matched || (state.LastUsedStep is { } last && matched <= last))
        {
            return false; // wrong, or a code from a step already used (replay)
        }

        await Exec(c, tx, "UPDATE mfa_totp SET last_used_step = @s WHERE account_id = @a", ct, ("s", matched), ("a", accountId)).ConfigureAwait(false);
        return true;
    }

    private async Task<IReadOnlyList<string>> ReplaceBackupCodesAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid accountId, CancellationToken ct)
    {
        await Exec(c, tx, "DELETE FROM mfa_backup_codes WHERE account_id = @a", ct, ("a", accountId)).ConfigureAwait(false);
        var codes = new List<string>(BackupCodeCount);
        while (codes.Count < BackupCodeCount)
        {
            var code = NewBackupCode();
            if (codes.Contains(code, StringComparer.Ordinal))
            {
                continue;
            }

            await Exec(c, tx, "INSERT INTO mfa_backup_codes (account_id, code_hash) VALUES (@a, @h)", ct, ("a", accountId), ("h", await BackupHashAsync(accountId, code, ct).ConfigureAwait(false))).ConfigureAwait(false);
            codes.Add(code[..5] + "-" + code[5..]);
        }

        return codes;
    }

    private static string NewBackupCode()
    {
        var chars = new char[BackupCodeLength];
        var i = 0;
        while (i < chars.Length)
        {
            foreach (var b in SecureRandom.GetBytes(16))
            {
                if (b < 240 && i < chars.Length) // 240 = 8 × 30: rejection sampling keeps it uniform
                {
                    chars[i++] = BackupAlphabet[b % 30];
                }
            }
        }

        return new string(chars);
    }

    private async Task<byte[]> BackupHashAsync(Guid accountId, string normalizedCode, CancellationToken ct)
    {
        var key = await secrets.GetOrCreateAsync(SecretPurposes.BackupCodeKey, 32, ct).ConfigureAwait(false);
        var id = new byte[16];
        _ = accountId.TryWriteBytes(id, bigEndian: true, out _);
        return HmacSha256.Compute(key, [.. "dsx/mfa/backup/v1\0"u8, .. id, .. System.Text.Encoding.ASCII.GetBytes(normalizedCode)]);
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

    private static Task Audit(NpgsqlConnection c, NpgsqlTransaction tx, Guid accountId, Guid deviceId, AuditEvent e, CancellationToken ct) =>
        Exec(c, tx, "INSERT INTO audit_log (account_id, device_id, event) VALUES (@a, @d, @ev)", ct, ("a", accountId), ("d", deviceId), ("ev", (short)e));
}
