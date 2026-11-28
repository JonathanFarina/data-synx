using DataSynx.Core.Accounts;
using DataSynx.Core.Crypto;
using DataSynx.Data;
using DataSynx.Mail;
using Npgsql;

namespace DataSynx.Api.Accounts;

/// <summary>Registration settings (<c>Registration</c>).</summary>
public sealed class RegistrationOptions
{
    /// <summary>Whether anyone may sign up (feature flag; off by default). Invitations arrive with sharing.</summary>
    public bool Open { get; set; }

    /// <summary>How long a verification link works.</summary>
    public TimeSpan VerificationTtl { get; set; } = TimeSpan.FromHours(48);

    /// <summary>Minimum gap between verification emails to one account (resend throttle).</summary>
    public TimeSpan ResendInterval { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>Public URL settings (<c>App</c>).</summary>
public sealed class AppOptions
{
    /// <summary>The base URL people reach DataSynx at, e.g. <c>https://datasynx.example.com</c> (used in email links).</summary>
    public Uri? PublicBaseUrl { get; set; }
}

/// <summary>A registration request after decoding (raw bytes as received).</summary>
public sealed record RegistrationInput(
    byte[] AccountId,
    string Email,
    uint KdfAlgorithm,
    uint KdfMemoryKiB,
    uint KdfIterations,
    byte[] KdfSalt,
    byte[] AuthKey,
    byte[] WrappedAmkPassword,
    byte[] WrappedAmkRecovery,
    byte[] IdentityX25519Public,
    byte[] IdentityEd25519Public,
    byte[] WrappedIdentityX25519,
    byte[] WrappedIdentityEd25519,
    byte[] RootFolderId,
    uint RootFolderGeneration,
    byte[] WrappedRootFolderKey,
    byte[] RegistrationSignature);

/// <summary>Why a request was refused. Messages are safe to return to the caller (no enumeration, no secrets).</summary>
public sealed class RegistrationRejectedException(RegistrationRejection reason, string message) : Exception(message)
{
    /// <summary>The reason.</summary>
    public RegistrationRejection Reason { get; } = reason;
}

/// <summary>Kinds of refusal.</summary>
public enum RegistrationRejection
{
    /// <summary>Malformed or invalid input.</summary>
    Invalid,

    /// <summary>Open sign-up is off.</summary>
    Closed,

    /// <summary>The client-chosen account or root-folder ID is taken (regenerate and retry).</summary>
    IdInUse,
}

/// <summary>Audit events (stored as numbers; never change a value).</summary>
public enum AuditEvent : short
{
    /// <summary>Account created.</summary>
    AccountRegistered = 1,

    /// <summary>Email address verified.</summary>
    EmailVerified = 2,

    /// <summary>Signed in (device in <c>device_id</c>).</summary>
    SignedIn = 3,

    /// <summary>A new device was added to the account.</summary>
    DeviceAdded = 4,

    /// <summary>A used refresh token was presented again; the session was revoked as possibly stolen.</summary>
    RefreshTokenReused = 5,

    /// <summary>Signed out.</summary>
    SignedOut = 6,

    /// <summary>Two-factor sign-in turned on.</summary>
    MfaEnabled = 7,

    /// <summary>Two-factor sign-in turned off.</summary>
    MfaDisabled = 8,

    /// <summary>A backup code was used to sign in.</summary>
    BackupCodeUsed = 9,

    /// <summary>New backup codes were generated (the old ones stopped working).</summary>
    BackupCodesRegenerated = 10,

    /// <summary>A wrong second-factor code was entered at sign-in.</summary>
    MfaFailed = 11,

    /// <summary>The password was changed (other sessions were signed out).</summary>
    PasswordChanged = 12,

    /// <summary>The account was recovered with the recovery key (all sessions were signed out, the recovery key replaced).</summary>
    AccountRecovered = 13,

    /// <summary>A recovery attempt failed (wrong recovery key or code).</summary>
    RecoveryFailed = 14,

    /// <summary>A device was revoked (its sessions were ended).</summary>
    DeviceRevoked = 15,

    /// <summary>A new device was approved from a signed-in device (<c>device_id</c> is the approver).</summary>
    DeviceApproved = 16,

    /// <summary>A device approval request was denied.</summary>
    DeviceApprovalDenied = 17,

    /// <summary>A device was renamed.</summary>
    DeviceRenamed = 18,

    /// <summary>An administrator suspended the account (all sessions ended).</summary>
    AccountSuspended = 19,

    /// <summary>An administrator lifted the suspension.</summary>
    AccountUnsuspended = 20,

    /// <summary>The recovery key was replaced while signed in (the old one stopped working).</summary>
    RecoveryKeyReplaced = 21,

    /// <summary>The account asked to be deleted (all sessions ended; shares and links paused) (F-3.9).</summary>
    AccountDeletionRequested = 22,

    /// <summary>The deletion was cancelled: by the account signing in, or by an administrator at its request.</summary>
    AccountKept = 23,
}

/// <summary>
/// Account registration and email verification (F-3.2). Keys are created on the client; the server stores the
/// peppered AuthKey verifier, wrapped keys it can't open, and public keys, after checking every length, the KDF
/// bounds (D-34) and the client's proof that it owns the identity key.
/// </summary>
public sealed class Registration(NpgsqlDataSource db, AuthPepper pepper, AuditLog audit, Admin.FeatureFlags flags, RegistrationOptions options, AppOptions app, TimeProvider time)
{
    /// <summary>Registers an account, or quietly notifies the owner if the address is taken (same outcome for the caller).</summary>
    /// <exception cref="RegistrationRejectedException">Closed, invalid, or ID collision.</exception>
    public async Task RegisterAsync(RegistrationInput r, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(r);
        if (!await flags.IsEnabledAsync(Admin.FeatureFlags.RegistrationOpen, cancellationToken).ConfigureAwait(false))
        {
            throw new RegistrationRejectedException(RegistrationRejection.Closed, "Sign-up is currently closed.");
        }

        var email = EmailAddresses.Normalize(r.Email) ?? throw Invalid("email is not a valid address");
        var accountId = Uuid(r.AccountId, "account_id");
        var rootFolderId = Uuid(r.RootFolderId, "root_folder_id");
        if (accountId == rootFolderId)
        {
            throw Invalid("account_id and root_folder_id must differ");
        }

        if (r.KdfAlgorithm != 1)
        {
            throw Invalid("kdf.algorithm must be 1 (Argon2id)");
        }

        try
        {
            _ = new Argon2idParameters((int)Math.Min(r.KdfMemoryKiB, int.MaxValue), (int)Math.Min(r.KdfIterations, int.MaxValue));
        }
        catch (ArgumentException)
        {
            throw Invalid("kdf parameters are outside the accepted range");
        }

        Exactly(r.KdfSalt, 16, "kdf.salt");
        Exactly(r.AuthKey, 32, "auth_key");
        Exactly(r.IdentityX25519Public, 32, "identity_x25519_public");
        Exactly(r.IdentityEd25519Public, 32, "identity_ed25519_public");
        Wrapped(r.WrappedAmkPassword, "wrapped_amk_password");
        Wrapped(r.WrappedAmkRecovery, "wrapped_amk_recovery");
        Wrapped(r.WrappedIdentityX25519, "wrapped_identity_x25519");
        Wrapped(r.WrappedIdentityEd25519, "wrapped_identity_ed25519");
        Wrapped(r.WrappedRootFolderKey, "wrapped_root_folder_key");
        if (r.RootFolderGeneration > 255)
        {
            throw Invalid("root_folder_generation must be 0–255");
        }

        if (!RegistrationProof.Verify(r.RegistrationSignature, accountId, email, r.IdentityX25519Public, r.IdentityEd25519Public, rootFolderId))
        {
            throw Invalid("registration_signature doesn't verify with the identity key");
        }

        var verifier = await pepper.VerifierAsync(r.AuthKey, cancellationToken).ConfigureAwait(false);
        await using var connection = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        if (await ExistsAsync(connection, tx, email, cancellationToken).ConfigureAwait(false))
        {
            await NotifyAlreadyRegisteredAsync(connection, tx, email, cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            await using (var insert = new NpgsqlCommand("""
                INSERT INTO accounts (id, email, email_normalized, kdf_algorithm, kdf_salt, kdf_memory_kib, kdf_iterations,
                    auth_verifier, auth_pepper_id, wrapped_amk_password, wrapped_amk_recovery, identity_x25519_pub, identity_ed25519_pub,
                    wrapped_identity_x25519, wrapped_identity_ed25519, root_folder_id, root_folder_generation, wrapped_root_folder_key)
                VALUES (@id, @email, @email_n, 1, @salt, @mem, @it, @verifier, @pepper_id, @amk_pw, @amk_rec, @x, @ed, @wx, @wed, @root, @root_gen, @root_key)
                """, connection, tx))
            {
                insert.Parameters.AddWithValue("id", accountId);
                insert.Parameters.AddWithValue("email", r.Email.Trim());
                insert.Parameters.AddWithValue("email_n", email);
                insert.Parameters.AddWithValue("salt", r.KdfSalt);
                insert.Parameters.AddWithValue("mem", (int)r.KdfMemoryKiB);
                insert.Parameters.AddWithValue("it", (int)r.KdfIterations);
                insert.Parameters.AddWithValue("verifier", verifier);
                insert.Parameters.AddWithValue("pepper_id", AuthPepper.CurrentId);
                insert.Parameters.AddWithValue("amk_pw", r.WrappedAmkPassword);
                insert.Parameters.AddWithValue("amk_rec", r.WrappedAmkRecovery);
                insert.Parameters.AddWithValue("x", r.IdentityX25519Public);
                insert.Parameters.AddWithValue("ed", r.IdentityEd25519Public);
                insert.Parameters.AddWithValue("wx", r.WrappedIdentityX25519);
                insert.Parameters.AddWithValue("wed", r.WrappedIdentityEd25519);
                insert.Parameters.AddWithValue("root", rootFolderId);
                insert.Parameters.AddWithValue("root_gen", (short)r.RootFolderGeneration);
                insert.Parameters.AddWithValue("root_key", r.WrappedRootFolderKey);
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            if (e.ConstraintName == "accounts_email_normalized_key")
            {
                // Lost a race with a concurrent registration for the same address: same outcome as "already registered".
                await using var tx2 = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await NotifyAlreadyRegisteredAsync(connection, tx2, email, cancellationToken).ConfigureAwait(false);
                await tx2.CommitAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            throw new RegistrationRejectedException(RegistrationRejection.IdInUse, "That account or folder ID is already in use; generate new IDs and retry.");
        }

        await Exec(connection, tx, "INSERT INTO identity_key_history (account_id, x25519_pub, ed25519_pub) VALUES (@a, @x, @e)", cancellationToken, ("a", accountId), ("x", r.IdentityX25519Public), ("e", r.IdentityEd25519Public)).ConfigureAwait(false);
        await audit.WriteAsync(connection, tx, accountId, null, AuditEvent.AccountRegistered, cancellationToken).ConfigureAwait(false);
        await SendVerificationAsync(connection, tx, accountId, email, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Confirms an address. Returns false for an unknown, used or expired token (indistinguishably).</summary>
    public async Task<bool> VerifyEmailAsync(string? token, CancellationToken cancellationToken)
    {
        if (!TryDecodeToken(token, out var raw))
        {
            return false;
        }

        var hash = Sha256.Hash(raw).AsSpan().ToArray();
        await using var connection = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        Guid accountId;
        string email;
        await using (var claim = new NpgsqlCommand("""
            UPDATE email_verifications SET used_at = @now
            WHERE token_hash = @h AND used_at IS NULL AND expires_at > @now
            RETURNING account_id, email_normalized
            """, connection, tx))
        {
            claim.Parameters.AddWithValue("h", hash);
            claim.Parameters.AddWithValue("now", time.GetUtcNow());
            await using var reader = await claim.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            accountId = reader.GetGuid(0);
            email = reader.GetString(1);
        }

        // Only if the address is still the one the link was sent to.
        await using (var verify = new NpgsqlCommand(
            "UPDATE accounts SET email_verified_at = COALESCE(email_verified_at, @now), updated_at = @now WHERE id = @a AND email_normalized = @e", connection, tx))
        {
            verify.Parameters.AddWithValue("now", time.GetUtcNow());
            verify.Parameters.AddWithValue("a", accountId);
            verify.Parameters.AddWithValue("e", email);
            if (await verify.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return false;
            }
        }

        await audit.WriteAsync(connection, tx, accountId, null, AuditEvent.EmailVerified, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Sends a new link if the address belongs to an unverified account (throttled). Silent either way.</summary>
    public async Task ResendVerificationAsync(string? email, CancellationToken cancellationToken)
    {
        var normalized = EmailAddresses.Normalize(email);
        if (normalized is null)
        {
            return;
        }

        await using var connection = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        Guid accountId;
        await using (var find = new NpgsqlCommand("""
            SELECT a.id FROM accounts a
            WHERE a.email_normalized = @e AND a.email_verified_at IS NULL
              AND NOT EXISTS (SELECT 1 FROM email_verifications v WHERE v.account_id = a.id AND v.created_at > @since)
            FOR UPDATE
            """, connection, tx))
        {
            find.Parameters.AddWithValue("e", normalized);
            find.Parameters.AddWithValue("since", time.GetUtcNow() - options.ResendInterval);
            if (await find.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not Guid id)
            {
                return;
            }

            accountId = id;
        }

        await SendVerificationAsync(connection, tx, accountId, normalized, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The gate for uploads (enforced by TransferService in F-4.4): only verified, unsuspended accounts may upload.</summary>
    public async Task<bool> MayUploadAsync(Guid accountId, CancellationToken cancellationToken)
    {
        await using var cmd = db.CreateCommand("SELECT email_verified_at IS NOT NULL AND suspended_at IS NULL FROM accounts WHERE id = @a");
        cmd.Parameters.AddWithValue("a", accountId);
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    internal static bool TryDecodeToken(string? token, out byte[] raw)
    {
        raw = [];
        if (token is not { Length: 43 } || token.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
        {
            return false;
        }

        try
        {
            raw = Convert.FromBase64String(token.Replace('-', '+').Replace('_', '/') + "=");
            return raw.Length == 32 && Base64Url(raw) == token;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string Base64Url(ReadOnlySpan<byte> b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static RegistrationRejectedException Invalid(string why) => new(RegistrationRejection.Invalid, "Invalid registration: " + why + ".");

    private static Guid Uuid(byte[] bytes, string field)
    {
        if (bytes is not { Length: 16 })
        {
            throw Invalid(field + " must be 16 bytes");
        }

        var id = new Guid(bytes, bigEndian: true);
        return id == Guid.Empty ? throw Invalid(field + " must not be empty") : id;
    }

    private static void Exactly(byte[] b, int n, string field)
    {
        if (b is null || b.Length != n)
        {
            throw Invalid($"{field} must be {n} bytes");
        }
    }

    private static void Wrapped(byte[] b, string field)
    {
        if (b is null || b.Length is < 32 or > 512)
        {
            throw Invalid($"{field} must be 32–512 bytes");
        }
    }

    private static async Task<bool> ExistsAsync(NpgsqlConnection c, NpgsqlTransaction tx, string email, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT 1 FROM accounts WHERE email_normalized = @e", c, tx);
        cmd.Parameters.AddWithValue("e", email);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null;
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

    private async Task SendVerificationAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid accountId, string email, CancellationToken ct)
    {
        var raw = SecureRandom.GetBytes(32);
        var token = Base64Url(raw);
        var now = time.GetUtcNow();
        await Exec(c, tx, "INSERT INTO email_verifications (token_hash, account_id, email_normalized, created_at, expires_at) VALUES (@h, @a, @e, @now, @exp)", ct,
            ("h", Sha256.Hash(raw).AsSpan().ToArray()), ("a", accountId), ("e", email), ("now", now), ("exp", now + options.VerificationTtl)).ConfigureAwait(false);
        await EmailOutbox.EnqueueAsync(c, tx, EmailKind.VerifyEmail, EmailTemplates.VerifyEmail(email, VerificationLink(token), options.VerificationTtl), ct).ConfigureAwait(false);
    }

    private async Task NotifyAlreadyRegisteredAsync(NpgsqlConnection c, NpgsqlTransaction tx, string email, CancellationToken ct) =>
        await EmailOutbox.EnqueueAsync(c, tx, EmailKind.AlreadyRegistered, EmailTemplates.AlreadyRegistered(email, Url("/")), ct).ConfigureAwait(false);

    // The token travels in the fragment, which browsers never send to the server, so it can't reach request logs (D-35).
    private Uri VerificationLink(string token) => new(Url("/verify-email") + "#" + token);

    private string Url(string path) =>
        (app.PublicBaseUrl ?? throw new InvalidOperationException("App:PublicBaseUrl is required to send email links.")).GetLeftPart(UriPartial.Path).TrimEnd('/') + path;
}

/// <summary>Email wording (plain text and HTML).</summary>
public static class EmailTemplates
{
    /// <summary>Confirm your address.</summary>
    public static EmailMessage VerifyEmail(string to, Uri link, TimeSpan ttl) => new(
        to,
        "Confirm your email for DataSynx",
        $"Welcome to DataSynx.\n\nConfirm your email address to start uploading:\n{link}\n\nThe link works for {(int)ttl.TotalHours} hours. If you didn't sign up, ignore this email.\n",
        $"<p>Welcome to DataSynx.</p><p><a href=\"{System.Net.WebUtility.HtmlEncode(link.AbsoluteUri)}\">Confirm your email address</a> to start uploading.</p><p>The link works for {(int)ttl.TotalHours} hours. If you didn't sign up, ignore this email.</p>");

    /// <summary>The password was changed.</summary>
    public static EmailMessage PasswordChanged(string to) => new(
        to,
        "Your DataSynx password was changed",
        "The password for your DataSynx account was just changed, and your other devices were signed out.\n\nIf this was you, there's nothing to do. If it wasn't, recover your account now with your recovery key: that replaces the password and signs everyone else out.\n",
        null);

    /// <summary>The recovery key was replaced.</summary>
    public static EmailMessage RecoveryKeyReplaced(string to) => new(
        to,
        "Your DataSynx recovery key was replaced",
        "A new recovery key was just made for your DataSynx account, and the old one no longer works. Keep the new one somewhere safe.\n\nIf this wasn't you, change your password now: someone who knows it could be using one of your devices.\n",
        null);

    /// <summary>A code to finish recovery when the second factor is lost.</summary>
    public static EmailMessage RecoveryCode(string to, string code, TimeSpan ttl) => new(
        to,
        "Your DataSynx recovery code",
        $"Someone (probably you) is recovering your DataSynx account with its recovery key and has lost their two-factor codes.\n\nYour code is: {code}\n\nIt works for {(int)ttl.TotalMinutes} minutes. Using it turns two-factor sign-in off; turn it back on afterwards. If this wasn't you, don't share this code, and keep your recovery key safe: someone may have it.\n",
        null);

    /// <summary>The account was recovered.</summary>
    public static EmailMessage AccountRecovered(string to, bool mfaReset) => new(
        to,
        "Your DataSynx account was recovered",
        "Your DataSynx account was just recovered with its recovery key. The password and recovery key were replaced and every device was signed out." +
        (mfaReset ? " Two-factor sign-in was turned off; turn it back on in Settings." : string.Empty) +
        "\n\nIf this wasn't you, someone has your recovery key. Contact support straight away.\n",
        null);

    /// <summary>Someone tried to register with an address that already has an account.</summary>
    public static EmailMessage AlreadyRegistered(string to, string signInUrl) => new(
        to,
        "You already have a DataSynx account",
        $"Someone (probably you) tried to create a DataSynx account with this email address, which already has one.\n\nSign in instead: {signInUrl}\nIf you've forgotten your password, use your recovery key. If this wasn't you, you can ignore this email; nothing has changed.\n",
        null);
}
