using DataSynx.Core.Crypto;
using DataSynx.Data;
using DataSynx.Mail;
using Npgsql;

namespace DataSynx.Api.Accounts;

/// <summary>Why a deletion call was refused. Messages are safe to return.</summary>
public sealed class AccountDeletionRejectedException(AccountDeletionRejection reason, string message) : Exception(message)
{
    /// <summary>The reason.</summary>
    public AccountDeletionRejection Reason { get; } = reason;
}

/// <summary>Kinds of refusal.</summary>
public enum AccountDeletionRejection
{
    /// <summary>The password, or the second factor, isn't right.</summary>
    WrongCredentials,

    /// <summary>The account has two-factor sign-in on and no code was given.</summary>
    CodeRequired,

    /// <summary>Not waiting to be deleted (nothing to cancel), or already asked.</summary>
    WrongState,
}

/// <summary>
/// Asking to delete an account, and cancelling it (F-3.9, D-69). Asking needs the password again (and, with two-factor
/// on, a code). It signs every device out and pauses the account's shares and links — they aren't ended, so keeping the
/// account puts everything back. The deletion itself happens after <see cref="AccountDeletionPolicy.GracePeriod"/>, in
/// the Workers host (<c>AccountPurger</c>). Signing in meanwhile is handled by <see cref="SignIn"/>.
/// </summary>
public sealed class AccountDeletion(NpgsqlDataSource db, AuthPepper pepper, Mfa mfa, AuditLog audit, LoginLockout lockout, AccountDeletionEmails emails, TimeProvider time)
{
    /// <summary>Asks to delete the caller's account. Returns when it will be deleted.</summary>
    /// <exception cref="AccountDeletionRejectedException">Wrong password or code, or a code is needed.</exception>
    public async Task<DateTimeOffset> RequestAsync(AccessTokenClaims claims, byte[]? authKey, string? code, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claims);
        await using var c = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        string email;
        byte[] stored;
        await using (var cmd = new NpgsqlCommand("SELECT email_normalized, auth_verifier, deletion_requested_at FROM accounts WHERE id = @a FOR UPDATE", c, tx))
        {
            cmd.Parameters.AddWithValue("a", claims.AccountId);
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await r.ReadAsync(cancellationToken).ConfigureAwait(false) || !r.IsDBNull(2))
            {
                throw new AccountDeletionRejectedException(AccountDeletionRejection.WrongState, "This account is already being deleted.");
            }

            email = r.GetString(0);
            stored = (byte[])r[1];
        }

        // Wrong passwords and codes count towards the same lockout as sign-in.
        await lockout.ThrowIfLockedAsync(email, cancellationToken).ConfigureAwait(false);
        var verifier = authKey is { Length: 32 } ? await pepper.VerifierAsync(authKey, cancellationToken).ConfigureAwait(false) : new byte[32];
        if (authKey is not { Length: 32 } || !ConstantTime.Equals(verifier, stored))
        {
            await lockout.RecordFailureAsync(email, cancellationToken).ConfigureAwait(false);
            throw new AccountDeletionRejectedException(AccountDeletionRejection.WrongCredentials, "Your password isn't right.");
        }

        if (await Mfa.IsEnabledAsync(c, tx, claims.AccountId, cancellationToken).ConfigureAwait(false))
        {
            var typed = code?.Trim() ?? string.Empty;
            if (typed.Length == 0)
            {
                throw new AccountDeletionRejectedException(AccountDeletionRejection.CodeRequired, "Enter a code from your authenticator app, or a backup code.");
            }

            var digits = typed.Replace(" ", string.Empty, StringComparison.Ordinal);
            var isTotp = digits.Length == 6 && digits.All(char.IsAsciiDigit);
            if (await mfa.VerifySecondFactorAsync(c, tx, claims.AccountId, isTotp ? digits : null, isTotp ? null : typed, cancellationToken).ConfigureAwait(false) is null)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                await lockout.RecordFailureAsync(email, cancellationToken).ConfigureAwait(false);
                throw new AccountDeletionRejectedException(AccountDeletionRejection.WrongCredentials, "That code isn't right.");
            }
        }

        var now = time.GetUtcNow();
        var deletesAt = AccountDeletionPolicy.DeletesAt(now);
        await Exec(c, tx, "UPDATE accounts SET deletion_requested_at = @now, deletion_reminded_at = NULL, updated_at = @now WHERE id = @a", cancellationToken, ("now", now), ("a", claims.AccountId)).ConfigureAwait(false);
        await Exec(c, tx, "UPDATE sessions SET revoked_at = @now, revoke_reason = @r WHERE account_id = @a AND revoked_at IS NULL", cancellationToken,
            ("now", now), ("r", (short)SessionRevokeReason.AccountDeletionRequested), ("a", claims.AccountId)).ConfigureAwait(false);
        await audit.WriteAsync(c, tx, claims.AccountId, claims.DeviceId, AuditEvent.AccountDeletionRequested, cancellationToken).ConfigureAwait(false);
        await EmailOutbox.EnqueueAsync(c, tx, EmailKind.AccountDeletionRequested, emails.Requested(email, now, deletesAt), cancellationToken).ConfigureAwait(false);
        foreach (var recipient in await RecipientsAsync(c, tx, claims.AccountId, now, cancellationToken).ConfigureAwait(false))
        {
            await EmailOutbox.EnqueueAsync(c, tx, EmailKind.SharedWithYouGoing, emails.SharedWithYouGoing(recipient, email, deletesAt), cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return deletesAt;
    }

    /// <summary>
    /// Cancels a pending deletion inside the caller's transaction (the account row must be locked by the caller or
    /// this statement). Its shares and links work again at once: access to them checks the account each time. Returns
    /// false if it wasn't waiting to be deleted.
    /// </summary>
    internal static async Task<bool> CancelAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid accountId, AccountDeletionEmails emails, AuditLog audit, DateTimeOffset now, CancellationToken ct)
    {
        string email;
        await using (var cmd = new NpgsqlCommand("""
            UPDATE accounts SET deletion_requested_at = NULL, deletion_reminded_at = NULL, updated_at = @now
            WHERE id = @a AND deletion_requested_at IS NOT NULL RETURNING email_normalized
            """, c, tx))
        {
            cmd.Parameters.AddWithValue("a", accountId);
            cmd.Parameters.AddWithValue("now", now);
            if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not string e)
            {
                return false;
            }

            email = e;
        }

        await audit.WriteAsync(c, tx, accountId, null, AuditEvent.AccountKept, ct).ConfigureAwait(false);
        await EmailOutbox.EnqueueAsync(c, tx, EmailKind.AccountKept, emails.Kept(email), ct).ConfigureAwait(false);
        foreach (var recipient in await RecipientsAsync(c, tx, accountId, now, ct).ConfigureAwait(false))
        {
            await EmailOutbox.EnqueueAsync(c, tx, EmailKind.SharedWithYouStaying, emails.SharedWithYouStaying(recipient, email), ct).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>The people this account shares with (as owner or re-sharer), live shares only, each address once.</summary>
    private static async Task<List<string>> RecipientsAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid accountId, DateTimeOffset now, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT DISTINCT r.email_normalized FROM shares s JOIN accounts r ON r.id = s.recipient_account_id
            WHERE (s.owner_account_id = @a OR s.granter_account_id = @a) AND s.status IN (2, 3) AND (s.expires_at IS NULL OR s.expires_at > @now)
              AND r.id <> @a AND r.deletion_requested_at IS NULL
            ORDER BY 1
            """, c, tx);
        cmd.Parameters.AddWithValue("a", accountId);
        cmd.Parameters.AddWithValue("now", now);
        var list = new List<string>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(r.GetString(0));
        }

        return list;
    }

    private static async Task Exec(NpgsqlConnection c, NpgsqlTransaction tx, string sql, CancellationToken ct, params (string Name, object Value)[] p)
    {
        await using var cmd = new NpgsqlCommand(sql, c, tx);
        foreach (var (name, value) in p)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
