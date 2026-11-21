using DataSynx.Core.Accounts;
using DataSynx.Core.Crypto;
using Npgsql;

namespace DataSynx.Data.Admin;

/// <summary>Admin roles, most powerful first (stored as numbers; never renumber).</summary>
public enum AdminRole : short
{
    /// <summary>Everything, including managing admins.</summary>
    Owner = 1,

    /// <summary>Runs the service: suspends users, sets quotas and tiers, flips flags, exports usage.</summary>
    Operator = 2,

    /// <summary>Helps users: searches users and reads their account details and usage. Changes nothing.</summary>
    Support = 3,
}

/// <summary>Why provisioning was refused.</summary>
public sealed class AdminProvisioningException(string message) : Exception(message);

/// <summary>A new or reset admin's one-time setup token (shown once; only its hash is stored).</summary>
public sealed record AdminSetupToken(Guid AdminId, string Token, DateTimeOffset ExpiresAt);

/// <summary>
/// Creating admins and issuing setup tokens (F-3.10). A setup token lets its holder choose a password and enrol a
/// second factor, once, within 24 hours; nobody else ever sees the password. Used by the owner-only admin API and by
/// the server-side <c>create-admin</c> command that bootstraps the first owner.
/// </summary>
public static class AdminProvisioning
{
    /// <summary>Setup tokens start with this.</summary>
    public const string SetupTokenPrefix = "dsx_admsetup_";

    /// <summary>How long a setup token works.</summary>
    public static readonly TimeSpan SetupLifetime = TimeSpan.FromHours(24);

    /// <summary>Creates an admin who must complete setup. Refuses a duplicate address.</summary>
    public static async Task<AdminSetupToken> CreateAsync(NpgsqlDataSource db, string email, string displayName, AdminRole role, Guid? createdBy, TimeProvider time, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(time);
        var normalized = EmailAddresses.Normalize(email) ?? throw new AdminProvisioningException("That isn't a valid email address.");
        displayName = (displayName ?? string.Empty).Trim();
        if (displayName.Length is < 1 or > 100)
        {
            throw new AdminProvisioningException("The display name must be 1–100 characters.");
        }

        if (!Enum.IsDefined(role))
        {
            throw new AdminProvisioningException("Unknown role.");
        }

        var id = Guid.CreateVersion7();
        var (token, hash) = NewToken();
        var expires = time.GetUtcNow() + SetupLifetime;
        await using var cmd = db.CreateCommand("""
            INSERT INTO admins (id, email_normalized, display_name, role, setup_token_hash, setup_expires_at, created_by, created_at)
            VALUES (@id, @e, @n, @r, @h, @exp, @by, @now)
            ON CONFLICT (email_normalized) DO NOTHING
            """);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("e", normalized);
        cmd.Parameters.AddWithValue("n", displayName);
        cmd.Parameters.AddWithValue("r", (short)role);
        cmd.Parameters.AddWithValue("h", hash);
        cmd.Parameters.AddWithValue("exp", expires);
        cmd.Parameters.Add(new NpgsqlParameter<Guid?>("by", createdBy) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid });
        cmd.Parameters.AddWithValue("now", time.GetUtcNow());
        if (await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
        {
            throw new AdminProvisioningException("An admin with that address already exists.");
        }

        return new AdminSetupToken(id, token, expires);
    }

    /// <summary>
    /// Resets an admin to "must complete setup": clears password and second factor, ends their sessions, and issues a
    /// new setup token. For a forgotten password or a lost phone.
    /// </summary>
    public static async Task<AdminSetupToken> ResetAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid adminId, TimeProvider time, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(time);
        var (token, hash) = NewToken();
        var now = time.GetUtcNow();
        var expires = now + SetupLifetime;
        await using (var cmd = new NpgsqlCommand("""
            UPDATE admins SET password_hash = NULL, password_salt = NULL, kdf_memory_kib = NULL, kdf_iterations = NULL,
                   totp_secret_enc = NULL, totp_confirmed_at = NULL, totp_last_step = NULL, setup_token_hash = @h, setup_expires_at = @exp
            WHERE id = @id
            """, connection, tx))
        {
            cmd.Parameters.AddWithValue("h", hash);
            cmd.Parameters.AddWithValue("exp", expires);
            cmd.Parameters.AddWithValue("id", adminId);
            if (await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            {
                throw new AdminProvisioningException("No such admin.");
            }
        }

        await using (var end = new NpgsqlCommand("UPDATE admin_sessions SET revoked_at = @now WHERE admin_id = @id AND revoked_at IS NULL", connection, tx))
        {
            end.Parameters.AddWithValue("now", now);
            end.Parameters.AddWithValue("id", adminId);
            await end.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return new AdminSetupToken(adminId, token, expires);
    }

    /// <summary>SHA-256 of a token, as stored.</summary>
    public static byte[] HashToken(string token) => Sha256.Hash(System.Text.Encoding.UTF8.GetBytes(token)).AsSpan().ToArray();

    private static (string Token, byte[] Hash) NewToken()
    {
        var bytes = SecureRandom.GetBytes(32);
        var token = SetupTokenPrefix + Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return (token, HashToken(token));
    }
}
