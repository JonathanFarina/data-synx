using System.Text.Json;
using DataSynx.Api.Accounts;
using DataSynx.Core.Accounts;
using DataSynx.Core.Crypto;
using DataSynx.Core.Text;
using DataSynx.Data.Admin;
using DataSynx.Secrets;
using Npgsql;

namespace DataSynx.Api.Admin;

/// <summary>Admin settings (<c>Admin</c>).</summary>
public sealed class AdminOptions
{
    /// <summary>A session ends after this long without a call.</summary>
    public TimeSpan SessionIdleTimeout { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>A session ends this long after sign-in, whatever happens.</summary>
    public TimeSpan SessionMaxLifetime { get; set; } = TimeSpan.FromHours(12);

    /// <summary>If set, admin calls are accepted only from these networks (CIDR), e.g. a VPN range.</summary>
    public List<string> AllowedNetworks { get; } = [];

    /// <summary>Argon2id memory (KiB) for admin passwords.</summary>
    public int PasswordKdfMemoryKiB { get; set; } = Argon2idParameters.Default.MemoryKiB;

    /// <summary>Argon2id iterations for admin passwords.</summary>
    public int PasswordKdfIterations { get; set; } = Argon2idParameters.Default.Iterations;
}

/// <summary>Why an admin sign-in or setup call was refused. Messages are safe to return.</summary>
public sealed class AdminAuthException(string message) : Exception(message);

/// <summary>A signed-in admin, as the authentication handler sees them.</summary>
public sealed record AdminPrincipal(Guid AdminId, AdminRole Role, string Email);

/// <summary>The admin audit trail: every admin call, with outcome and network prefix.</summary>
public sealed class AdminAudit(NpgsqlDataSource db, IHttpContextAccessor http)
{
    /// <summary>Outcomes.</summary>
    public enum Outcome : short
    {
        /// <summary>Done.</summary>
        Ok = 1,

        /// <summary>Refused (role, network, credentials).</summary>
        Denied = 2,

        /// <summary>Attempted but failed (bad input, wrong state).</summary>
        Failed = 3,
    }

    /// <summary>Records an action (its own transaction: denials and failures are kept too).</summary>
    public async Task WriteAsync(Guid? adminId, string action, string? target, Outcome outcome, object? details, CancellationToken cancellationToken)
    {
        await using var cmd = db.CreateCommand("INSERT INTO admin_audit (admin_id, action, target, outcome, details, ip_prefix) VALUES (@a, @act, @t, @o, @d::jsonb, @ip::cidr)");
        cmd.Parameters.Add(new NpgsqlParameter<Guid?>("a", adminId) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid });
        cmd.Parameters.AddWithValue("act", action);
        cmd.Parameters.Add(new NpgsqlParameter<string?>("t", target) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
        cmd.Parameters.AddWithValue("o", (short)outcome);
        cmd.Parameters.Add(new NpgsqlParameter<string?>("d", details is null ? null : JsonSerializer.Serialize(details, JsonOptions)) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
        cmd.Parameters.Add(new NpgsqlParameter<string?>("ip", ClientNetwork.AuditPrefix(ClientNetwork.Address(http.HttpContext))) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
}

/// <summary>
/// Admin sign-in (F-3.10, D-45): one-time setup (choose a password, enrol TOTP), then password plus TOTP on every
/// sign-in. Sessions are opaque tokens (<c>dsx_adm_…</c>, stored hashed) with an idle timeout and an absolute limit,
/// checked against the database on every call. Wrong address, password or code all fail the same way, and count
/// towards the same lockout as user sign-ins (keyed separately).
/// </summary>
public sealed class AdminAuth(NpgsqlDataSource db, ServerSecretProtector protector, LoginLockout lockout, AdminAudit audit, AdminOptions options, TimeProvider time)
{
    /// <summary>Session tokens start with this.</summary>
    public const string SessionPrefix = "dsx_adm_";

    /// <summary>Shortest admin password.</summary>
    public const int MinPasswordLength = 12;

    private static readonly byte[] DummySalt = SecureRandom.GetBytes(16);

    /// <summary>Step 1 of setup: sets the password and starts TOTP enrolment. Returns the secret for the app.</summary>
    public async Task<(string SecretBase32, Uri OtpAuthUri)> SetupAsync(string? setupToken, string? newPassword, CancellationToken cancellationToken)
    {
        if (newPassword is null || newPassword.Length < MinPasswordLength || newPassword.Length > 1024)
        {
            throw new AdminAuthException($"Choose a password of at least {MinPasswordLength} characters.");
        }

        await using var connection = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (adminId, email) = await FindBySetupTokenAsync(connection, tx, setupToken, cancellationToken).ConfigureAwait(false);
        var salt = SecureRandom.GetBytes(16);
        var kdf = new Argon2idParameters(options.PasswordKdfMemoryKiB, options.PasswordKdfIterations);
        using var hash = Argon2id.DeriveKey(newPassword, salt, kdf, 32);
        using var secret = SecretBytes.Random(Totp.SecretSize);
        var envelope = await protector.ProtectAsync(SecretPurposes.AdminTotpSecret(adminId), secret.Span.ToArray(), cancellationToken).ConfigureAwait(false);
        await using (var cmd = new NpgsqlCommand("""
            UPDATE admins SET password_hash = @h, password_salt = @s, kdf_memory_kib = @m, kdf_iterations = @i,
                   totp_secret_enc = @t, totp_confirmed_at = NULL, totp_last_step = NULL
            WHERE id = @id
            """, connection, tx))
        {
            cmd.Parameters.AddWithValue("h", hash.Span.ToArray());
            cmd.Parameters.AddWithValue("s", salt);
            cmd.Parameters.AddWithValue("m", kdf.MemoryKiB);
            cmd.Parameters.AddWithValue("i", kdf.Iterations);
            cmd.Parameters.AddWithValue("t", envelope);
            cmd.Parameters.AddWithValue("id", adminId);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(adminId, "admin.setup", null, AdminAudit.Outcome.Ok, null, cancellationToken).ConfigureAwait(false);
        var b32 = Base32.Encode(secret.Span);
        return (b32, new Uri($"otpauth://totp/{Uri.EscapeDataString("DataSynx Admin:" + email)}?secret={b32}&issuer={Uri.EscapeDataString("DataSynx Admin")}&algorithm=SHA1&digits=6&period={Totp.StepSeconds}"));
    }

    /// <summary>Step 2 of setup: confirms TOTP with a code, retires the setup token, and signs in.</summary>
    public async Task<(string Token, DateTimeOffset ExpiresAt, AdminRole Role)> ConfirmSetupAsync(string? setupToken, string? totpCode, CancellationToken cancellationToken)
    {
        await using var connection = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (adminId, _) = await FindBySetupTokenAsync(connection, tx, setupToken, cancellationToken).ConfigureAwait(false);
        if (!await CheckTotpAsync(connection, tx, adminId, totpCode, requireConfirmed: false, cancellationToken).ConfigureAwait(false))
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            await audit.WriteAsync(adminId, "admin.setup_confirm", null, AdminAudit.Outcome.Denied, null, cancellationToken).ConfigureAwait(false);
            throw new AdminAuthException("That code isn't right. Check your authenticator app and try again.");
        }

        await using (var cmd = new NpgsqlCommand("UPDATE admins SET totp_confirmed_at = @now, setup_token_hash = NULL, setup_expires_at = NULL WHERE id = @id", connection, tx))
        {
            cmd.Parameters.AddWithValue("now", time.GetUtcNow());
            cmd.Parameters.AddWithValue("id", adminId);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var session = await StartSessionAsync(connection, tx, adminId, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(adminId, "admin.setup_confirm", null, AdminAudit.Outcome.Ok, null, cancellationToken).ConfigureAwait(false);
        return session;
    }

    /// <summary>Signs in with password and TOTP code.</summary>
    public async Task<(string Token, DateTimeOffset ExpiresAt, AdminRole Role)> LoginAsync(string? email, string? password, string? totpCode, CancellationToken cancellationToken)
    {
        var normalized = EmailAddresses.Normalize(email) ?? (email ?? string.Empty).Trim().ToLowerInvariant();
        var lockKey = "admin:" + normalized;
        await lockout.ThrowIfLockedAsync(lockKey, cancellationToken).ConfigureAwait(false);
        await using var connection = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        Guid? adminId = null;
        byte[]? stored = null, salt = null;
        Argon2idParameters kdf = new(options.PasswordKdfMemoryKiB, options.PasswordKdfIterations);
        await using (var find = new NpgsqlCommand("""
            SELECT id, password_hash, password_salt, kdf_memory_kib, kdf_iterations FROM admins
            WHERE email_normalized = @e AND disabled_at IS NULL AND totp_confirmed_at IS NOT NULL AND password_hash IS NOT NULL
            FOR NO KEY UPDATE
            """, connection, tx))
        {
            find.Parameters.AddWithValue("e", normalized);
            await using var r = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                adminId = r.GetGuid(0);
                stored = (byte[])r[1];
                salt = (byte[])r[2];
                kdf = new Argon2idParameters(r.GetInt32(3), r.GetInt32(4));
            }
        }

        // Always run the KDF, so an unknown address takes as long as a wrong password.
        using var hash = Argon2id.DeriveKey(password ?? string.Empty, salt ?? DummySalt, kdf, 32);
        var ok = adminId is { } id && stored is not null && ConstantTime.Equals(hash.Span, stored)
            && await CheckTotpAsync(connection, tx, id, totpCode, requireConfirmed: true, cancellationToken).ConfigureAwait(false);
        if (!ok)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            await lockout.RecordFailureAsync(lockKey, cancellationToken).ConfigureAwait(false);
            await audit.WriteAsync(adminId, "admin.login", null, AdminAudit.Outcome.Denied, null, cancellationToken).ConfigureAwait(false);
            throw new AdminAuthException("Incorrect email, password or code.");
        }

        await using (var seen = new NpgsqlCommand("UPDATE admins SET last_login_at = @now WHERE id = @id", connection, tx))
        {
            seen.Parameters.AddWithValue("now", time.GetUtcNow());
            seen.Parameters.AddWithValue("id", adminId!.Value);
            await seen.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var session = await StartSessionAsync(connection, tx, adminId!.Value, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        await lockout.ResetAsync(lockKey, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(adminId, "admin.login", null, AdminAudit.Outcome.Ok, null, cancellationToken).ConfigureAwait(false);
        return session;
    }

    /// <summary>Ends a session.</summary>
    public async Task LogoutAsync(string token, CancellationToken cancellationToken)
    {
        await using var cmd = db.CreateCommand("UPDATE admin_sessions SET revoked_at = @now WHERE token_hash = @h AND revoked_at IS NULL");
        cmd.Parameters.AddWithValue("now", time.GetUtcNow());
        cmd.Parameters.AddWithValue("h", AdminProvisioning.HashToken(token));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The admin behind a session token, or null if it's unknown, revoked, idle too long, past its absolute limit, or
    /// its admin is disabled or not fully set up. A valid call refreshes the idle timer.
    /// </summary>
    public async Task<AdminPrincipal?> ValidateSessionAsync(string? token, CancellationToken cancellationToken)
    {
        if (token is null || !token.StartsWith(SessionPrefix, StringComparison.Ordinal) || token.Length > 100)
        {
            return null;
        }

        var now = time.GetUtcNow();
        await using var cmd = db.CreateCommand("""
            UPDATE admin_sessions s SET last_used_at = @now
            FROM admins a
            WHERE s.token_hash = @h AND a.id = s.admin_id AND s.revoked_at IS NULL AND s.expires_at > @now AND s.last_used_at > @idle
              AND a.disabled_at IS NULL AND a.totp_confirmed_at IS NOT NULL
            RETURNING a.id, a.role, a.email_normalized
            """);
        cmd.Parameters.AddWithValue("now", now);
        cmd.Parameters.AddWithValue("h", AdminProvisioning.HashToken(token));
        cmd.Parameters.AddWithValue("idle", now - options.SessionIdleTimeout);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await r.ReadAsync(cancellationToken).ConfigureAwait(false) ? new AdminPrincipal(r.GetGuid(0), (AdminRole)r.GetInt16(1), r.GetString(2)) : null;
    }

    private async Task<(Guid Id, string Email)> FindBySetupTokenAsync(NpgsqlConnection c, NpgsqlTransaction tx, string? token, CancellationToken ct)
    {
        if (token is null || !token.StartsWith(AdminProvisioning.SetupTokenPrefix, StringComparison.Ordinal) || token.Length > 100)
        {
            throw new AdminAuthException("This setup link isn't valid or has expired. Ask an owner for a new one.");
        }

        await using var cmd = new NpgsqlCommand("SELECT id, email_normalized FROM admins WHERE setup_token_hash = @h AND setup_expires_at > @now AND disabled_at IS NULL FOR NO KEY UPDATE", c, tx);
        cmd.Parameters.AddWithValue("h", AdminProvisioning.HashToken(token));
        cmd.Parameters.AddWithValue("now", time.GetUtcNow());
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await r.ReadAsync(ct).ConfigureAwait(false)
            ? (r.GetGuid(0), r.GetString(1))
            : throw new AdminAuthException("This setup link isn't valid or has expired. Ask an owner for a new one.");
    }

    private async Task<bool> CheckTotpAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid adminId, string? code, bool requireConfirmed, CancellationToken ct)
    {
        byte[] envelope;
        long? last;
        await using (var cmd = new NpgsqlCommand("SELECT totp_secret_enc, totp_last_step, totp_confirmed_at IS NOT NULL FROM admins WHERE id = @id AND totp_secret_enc IS NOT NULL", c, tx))
        {
            cmd.Parameters.AddWithValue("id", adminId);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await r.ReadAsync(ct).ConfigureAwait(false) || (requireConfirmed && !r.GetBoolean(2)))
            {
                return false;
            }

            envelope = (byte[])r[0];
            last = r.IsDBNull(1) ? null : r.GetInt64(1);
        }

        using var secret = await protector.UnprotectAsync(SecretPurposes.AdminTotpSecret(adminId), envelope, ct).ConfigureAwait(false);
        var step = Totp.Match(secret, code?.Trim(), Totp.Step(time.GetUtcNow().ToUnixTimeSeconds()));
        if (step is not { } matched || (last is { } l && matched <= l))
        {
            return false; // wrong, or replayed
        }

        await using var save = new NpgsqlCommand("UPDATE admins SET totp_last_step = @s WHERE id = @id", c, tx);
        save.Parameters.AddWithValue("s", matched);
        save.Parameters.AddWithValue("id", adminId);
        await save.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return true;
    }

    private async Task<(string Token, DateTimeOffset ExpiresAt, AdminRole Role)> StartSessionAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid adminId, CancellationToken ct)
    {
        var token = SessionPrefix + Base64Url.Encode(SecureRandom.GetBytes(32));
        var now = time.GetUtcNow();
        var expires = now + options.SessionMaxLifetime;
        await using (var cmd = new NpgsqlCommand("INSERT INTO admin_sessions (token_hash, admin_id, created_at, last_used_at, expires_at) VALUES (@h, @a, @now, @now, @exp)", c, tx))
        {
            cmd.Parameters.AddWithValue("h", AdminProvisioning.HashToken(token));
            cmd.Parameters.AddWithValue("a", adminId);
            cmd.Parameters.AddWithValue("now", now);
            cmd.Parameters.AddWithValue("exp", expires);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using var role = new NpgsqlCommand("SELECT role FROM admins WHERE id = @a", c, tx);
        role.Parameters.AddWithValue("a", adminId);
        return (token, expires, (AdminRole)(short)(await role.ExecuteScalarAsync(ct).ConfigureAwait(false))!);
    }
}
