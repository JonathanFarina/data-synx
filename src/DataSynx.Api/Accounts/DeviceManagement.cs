using DataSynx.Core.Accounts;
using DataSynx.Core.Crypto;
using Npgsql;

namespace DataSynx.Api.Accounts;

/// <summary>Why a device call was refused. Messages are safe to return.</summary>
public sealed class DeviceRejectedException(DeviceRejection reason, string message) : Exception(message)
{
    /// <summary>The reason.</summary>
    public DeviceRejection Reason { get; } = reason;
}

/// <summary>Kinds of refusal.</summary>
public enum DeviceRejection
{
    /// <summary>Malformed request or proof.</summary>
    Invalid,

    /// <summary>No such device or request on this account.</summary>
    NotFound,

    /// <summary>The request isn't pending any more (decided or expired), or the device is revoked.</summary>
    WrongState,

    /// <summary>The device ID is already in use.</summary>
    DeviceIdInUse,
}

/// <summary>A device on the account, as listed.</summary>
public sealed record DeviceInfo(Guid Id, byte[] EncName, int Platform, byte[] X25519Public, byte[] Ed25519Public, DateTimeOffset CreatedAt, DateTimeOffset? LastSeenAt, DateTimeOffset? RevokedAt, bool Current);

/// <summary>A pending approval request, as shown to the account's signed-in devices.</summary>
public sealed record PendingApproval(Guid RequestId, int Platform, byte[] X25519Public, byte[] Ed25519Public, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt);

/// <summary>A new device's approval request.</summary>
public sealed record ApprovalRequest(Guid RequestId, string PollToken, DateTimeOffset ExpiresAt);

/// <summary>Where a request stands, from the new device's side.</summary>
public enum ApprovalState
{
    /// <summary>Waiting for a signed-in device.</summary>
    Pending = 1,

    /// <summary>Approved: the result carries the session, the key material and the sealed AMK (returned once).</summary>
    Approved = 2,

    /// <summary>Denied.</summary>
    Denied = 3,

    /// <summary>Expired, or already collected.</summary>
    Expired = 4,
}

/// <summary>The new device's view of its request.</summary>
public sealed record ApprovalPoll(ApprovalState State, LoginResult? Login = null, byte[]? SealedAmk = null);

/// <summary>
/// Devices (F-3.6): list, rename and revoke them, and approve a new device from a signed-in one without the password.
/// <list type="bullet">
/// <item>Approval hands the new device the AMK, sealed by the approving device to the new device's X25519 key; the
/// server relays an opaque seal. Both screens show <c>DeviceKeys.ComparisonPhrase</c> so the user can confirm the
/// server didn't swap the key.</item>
/// <item>Requests for unknown or suspended addresses are stored without an account and behave exactly like requests
/// nobody approves (pending, then expired), so requests don't reveal who has an account.</item>
/// <item>Revoking a device ends its sessions at once. Re-keying the folders it could read is the clients' job.</item>
/// </list>
/// </summary>
public sealed class DeviceManagement(NpgsqlDataSource db, SignIn signIn, AuthOptions options, TimeProvider time)
{
    /// <summary>How long a request waits for approval.</summary>
    public static readonly TimeSpan ApprovalLifetime = TimeSpan.FromMinutes(10);

    /// <summary>Open requests one account can have; more are stored without an account (never shown, never approvable).</summary>
    public const int MaxPendingPerAccount = 5;

    /// <summary>Poll tokens start with this.</summary>
    public const string PollTokenPrefix = "dsx_dap_";

    private const int SealedAmkSize = 93;

    /// <summary>The account's devices, newest first (revoked ones included, marked).</summary>
    public async Task<IReadOnlyList<DeviceInfo>> ListAsync(AccessTokenClaims claims, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claims);
        await using var cmd = db.CreateCommand("SELECT id, enc_name, platform, x25519_pub, ed25519_pub, created_at, last_seen_at, revoked_at FROM devices WHERE account_id = @a ORDER BY created_at DESC, id");
        cmd.Parameters.AddWithValue("a", claims.AccountId);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<DeviceInfo>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = r.GetGuid(0);
            list.Add(new DeviceInfo(id, (byte[])r[1], r.GetInt16(2), (byte[])r[3], (byte[])r[4], r.GetFieldValue<DateTimeOffset>(5),
                r.IsDBNull(6) ? null : r.GetFieldValue<DateTimeOffset>(6), r.IsDBNull(7) ? null : r.GetFieldValue<DateTimeOffset>(7), id == claims.DeviceId));
        }

        return list;
    }

    /// <summary>Renames a device (the name is sealed on the client).</summary>
    public async Task RenameAsync(AccessTokenClaims claims, byte[]? deviceIdBytes, byte[]? encName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claims);
        var deviceId = Uuid(deviceIdBytes, "device_id");
        CheckName(encName);
        await using var connection = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (await Exec(connection, tx, "UPDATE devices SET enc_name = @n WHERE id = @d AND account_id = @a AND revoked_at IS NULL", cancellationToken,
            ("n", encName!), ("d", deviceId), ("a", claims.AccountId)).ConfigureAwait(false) != 1)
        {
            throw NotFound();
        }

        await Audit(connection, tx, claims.AccountId, deviceId, AuditEvent.DeviceRenamed, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Revokes a device (it may be the current one): its sessions end immediately and it can't sign in again.</summary>
    public async Task RevokeAsync(AccessTokenClaims claims, byte[]? deviceIdBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claims);
        var deviceId = Uuid(deviceIdBytes, "device_id");
        var now = time.GetUtcNow();
        await using var connection = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (await Exec(connection, tx, "UPDATE devices SET revoked_at = @now WHERE id = @d AND account_id = @a AND revoked_at IS NULL", cancellationToken,
            ("now", now), ("d", deviceId), ("a", claims.AccountId)).ConfigureAwait(false) != 1)
        {
            throw NotFound();
        }

        await Exec(connection, tx, "UPDATE sessions SET revoked_at = @now, revoke_reason = @r WHERE device_id = @d AND revoked_at IS NULL", cancellationToken,
            ("now", now), ("r", (short)SessionRevokeReason.DeviceRevoked), ("d", deviceId)).ConfigureAwait(false);
        await Audit(connection, tx, claims.AccountId, deviceId, AuditEvent.DeviceRevoked, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A new device asks to be approved. It proves it holds its keys exactly as at login (the device name is ignored:
    /// a device without the AMK can't seal one, so the approver names it).
    /// </summary>
    public async Task<ApprovalRequest> RequestApprovalAsync(string? email, DeviceInput? device, CancellationToken cancellationToken)
    {
        var normalized = EmailAddresses.Normalize(email) ?? throw Invalid("email is not a valid address");
        ArgumentNullException.ThrowIfNull(device);
        var deviceId = Uuid(device.DeviceId, "device.device_id");
        if (device.Platform is < 1 or > 4 || device.X25519Public is not { Length: 32 } || device.Ed25519Public is not { Length: 32 })
        {
            throw Invalid("device platform and public keys are required");
        }

        var now = time.GetUtcNow();
        if (Math.Abs(now.ToUnixTimeSeconds() - device.ProofUnixSeconds) > (long)options.ProofClockSkew.TotalSeconds)
        {
            throw Invalid("the device clock is too far from the server's; correct the time and retry");
        }

        if (!DeviceProof.VerifyLogin(device.ProofSignature, normalized, deviceId, device.X25519Public, device.Ed25519Public, device.ProofUnixSeconds))
        {
            throw Invalid("device.proof_signature doesn't verify with the device key");
        }

        await using var connection = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var taken = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM devices WHERE id = @d) OR EXISTS (SELECT 1 FROM device_approvals WHERE device_id = @d AND status IN (1, 2) AND expires_at > @now)", connection, tx))
        {
            taken.Parameters.AddWithValue("d", deviceId);
            taken.Parameters.AddWithValue("now", now);
            if (await taken.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true)
            {
                throw new DeviceRejectedException(DeviceRejection.DeviceIdInUse, "That device ID is already in use; generate a new one and retry.");
            }
        }

        // Expired open requests for this device ID would block the partial unique index: close them first.
        await Exec(connection, tx, "UPDATE device_approvals SET status = 3, sealed_amk = NULL, decided_at = @now WHERE device_id = @d AND status IN (1, 2)", cancellationToken,
            ("now", now), ("d", deviceId)).ConfigureAwait(false);

        Guid? accountId = null;
        await using (var find = new NpgsqlCommand("""
            SELECT a.id, (SELECT count(*) FROM device_approvals p WHERE p.account_id = a.id AND p.status = 1 AND p.expires_at > @now)
            FROM accounts a WHERE a.email_normalized = @e AND a.suspended_at IS NULL
            """, connection, tx))
        {
            find.Parameters.AddWithValue("e", normalized);
            find.Parameters.AddWithValue("now", now);
            await using var r = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await r.ReadAsync(cancellationToken).ConfigureAwait(false) && r.GetInt64(1) < MaxPendingPerAccount)
            {
                accountId = r.GetGuid(0);
            }
        }

        var requestId = Guid.CreateVersion7();
        var pollToken = PollTokenPrefix + Base64Url.Encode(SecureRandom.GetBytes(32));
        var expires = now + ApprovalLifetime;
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO device_approvals (id, poll_token_hash, account_id, device_id, device_platform, device_x25519_pub, device_ed25519_pub, created_at, expires_at)
            VALUES (@id, @h, @a, @d, @p, @x, @e, @now, @exp)
            """, connection, tx))
        {
            insert.Parameters.AddWithValue("id", requestId);
            insert.Parameters.AddWithValue("h", Hash(pollToken));
            insert.Parameters.Add(new NpgsqlParameter<Guid?>("a", accountId) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid });
            insert.Parameters.AddWithValue("d", deviceId);
            insert.Parameters.AddWithValue("p", (short)device.Platform);
            insert.Parameters.AddWithValue("x", device.X25519Public);
            insert.Parameters.AddWithValue("e", device.Ed25519Public);
            insert.Parameters.AddWithValue("now", now);
            insert.Parameters.AddWithValue("exp", expires);
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new ApprovalRequest(requestId, pollToken, expires);
    }

    /// <summary>Pending requests for the account, for its signed-in devices to approve or deny.</summary>
    public async Task<IReadOnlyList<PendingApproval>> ListPendingAsync(AccessTokenClaims claims, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claims);
        await using var cmd = db.CreateCommand("""
            SELECT id, device_platform, device_x25519_pub, device_ed25519_pub, created_at, expires_at FROM device_approvals
            WHERE account_id = @a AND status = 1 AND expires_at > @now ORDER BY created_at
            """);
        cmd.Parameters.AddWithValue("a", claims.AccountId);
        cmd.Parameters.AddWithValue("now", time.GetUtcNow());
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<PendingApproval>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new PendingApproval(r.GetGuid(0), r.GetInt16(1), (byte[])r[2], (byte[])r[3], r.GetFieldValue<DateTimeOffset>(4), r.GetFieldValue<DateTimeOffset>(5)));
        }

        return list;
    }

    /// <summary>
    /// Approves a pending request: registers the device (approved, named by the approver) and stores the AMK the
    /// approving device sealed to it, for the new device to collect.
    /// </summary>
    public async Task ApproveAsync(AccessTokenClaims claims, byte[]? requestIdBytes, byte[]? sealedAmk, byte[]? encName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claims);
        var requestId = Uuid(requestIdBytes, "request_id");
        if (sealedAmk is not { Length: SealedAmkSize } || sealedAmk[0] != 1)
        {
            throw Invalid("sealed_amk must be a version-1 device-approval seal (93 bytes)");
        }

        CheckName(encName);
        var now = time.GetUtcNow();
        await using var connection = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (deviceId, platform, x25519, ed25519) = await OpenRequestAsync(connection, tx, claims.AccountId, requestId, now, cancellationToken).ConfigureAwait(false);
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO devices (id, account_id, enc_name, platform, x25519_pub, ed25519_pub, approved_at, approved_by_device, created_at)
            VALUES (@id, @a, @n, @p, @x, @e, @now, @by, @now)
            ON CONFLICT (id) DO NOTHING
            """, connection, tx))
        {
            insert.Parameters.AddWithValue("id", deviceId);
            insert.Parameters.AddWithValue("a", claims.AccountId);
            insert.Parameters.AddWithValue("n", encName!);
            insert.Parameters.AddWithValue("p", platform);
            insert.Parameters.AddWithValue("x", x25519);
            insert.Parameters.AddWithValue("e", ed25519);
            insert.Parameters.AddWithValue("now", now);
            insert.Parameters.AddWithValue("by", claims.DeviceId);
            if (await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            {
                throw new DeviceRejectedException(DeviceRejection.DeviceIdInUse, "That device ID was registered meanwhile; deny this request.");
            }
        }

        await Exec(connection, tx, "UPDATE device_approvals SET status = 2, sealed_amk = @s, decided_by_device = @by, decided_at = @now WHERE id = @id", cancellationToken,
            ("s", sealedAmk), ("by", claims.DeviceId), ("now", now), ("id", requestId)).ConfigureAwait(false);
        await Audit(connection, tx, claims.AccountId, claims.DeviceId, AuditEvent.DeviceApproved, cancellationToken).ConfigureAwait(false);
        await Audit(connection, tx, claims.AccountId, deviceId, AuditEvent.DeviceAdded, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Denies a pending request.</summary>
    public async Task DenyAsync(AccessTokenClaims claims, byte[]? requestIdBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claims);
        var requestId = Uuid(requestIdBytes, "request_id");
        var now = time.GetUtcNow();
        await using var connection = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        _ = await OpenRequestAsync(connection, tx, claims.AccountId, requestId, now, cancellationToken).ConfigureAwait(false);
        await Exec(connection, tx, "UPDATE device_approvals SET status = 3, decided_by_device = @by, decided_at = @now WHERE id = @id", cancellationToken,
            ("by", claims.DeviceId), ("now", now), ("id", requestId)).ConfigureAwait(false);
        await Audit(connection, tx, claims.AccountId, claims.DeviceId, AuditEvent.DeviceApprovalDenied, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The new device checks its request, signing with its key. Once approved, the first such call returns the session,
    /// the account's wrapped key material and the sealed AMK, and the seal is wiped from the server.
    /// </summary>
    public async Task<ApprovalPoll> PollAsync(byte[]? requestIdBytes, string? pollToken, long proofUnixSeconds, byte[]? proofSignature, CancellationToken cancellationToken)
    {
        var requestId = Uuid(requestIdBytes, "request_id");
        if (pollToken is null || !pollToken.StartsWith(PollTokenPrefix, StringComparison.Ordinal) ||
            !Base64Url.TryDecode(pollToken[PollTokenPrefix.Length..], out var raw) || raw.Length != 32)
        {
            throw NotFound();
        }

        var now = time.GetUtcNow();
        if (Math.Abs(now.ToUnixTimeSeconds() - proofUnixSeconds) > (long)options.ProofClockSkew.TotalSeconds)
        {
            throw Invalid("the device clock is too far from the server's; correct the time and retry");
        }

        await using var connection = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        Guid? accountId;
        Guid deviceId;
        short status;
        byte[]? sealedAmk;
        bool expired;
        await using (var find = new NpgsqlCommand("""
            SELECT account_id, device_id, device_ed25519_pub, status, sealed_amk, expires_at <= @now
            FROM device_approvals WHERE id = @id AND poll_token_hash = @h
            FOR UPDATE
            """, connection, tx))
        {
            find.Parameters.AddWithValue("id", requestId);
            find.Parameters.AddWithValue("h", Hash(pollToken));
            find.Parameters.AddWithValue("now", now);
            await using var r = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw NotFound();
            }

            accountId = r.IsDBNull(0) ? null : r.GetGuid(0);
            deviceId = r.GetGuid(1);
            if (!DeviceProof.VerifyApprovalPoll(proofSignature, pollToken, deviceId, (byte[])r[2], proofUnixSeconds))
            {
                throw Invalid("proof_signature doesn't verify with the device key");
            }

            status = r.GetInt16(3);
            sealedAmk = r.IsDBNull(4) ? null : (byte[])r[4];
            expired = r.GetBoolean(5);
        }

        switch (status)
        {
            case 3:
                return new ApprovalPoll(ApprovalState.Denied);
            case 4:
                return new ApprovalPoll(ApprovalState.Expired);
            case 1:
                return new ApprovalPoll(expired ? ApprovalState.Expired : ApprovalState.Pending);
        }

        // Approved: collect once. The device must still be live (it could have been revoked since).
        bool live;
        await using (var check = new NpgsqlCommand("SELECT revoked_at IS NULL FROM devices WHERE id = @d AND account_id = @a", connection, tx))
        {
            check.Parameters.AddWithValue("d", deviceId);
            check.Parameters.AddWithValue("a", accountId!.Value);
            live = await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
        }

        await Exec(connection, tx, "UPDATE device_approvals SET status = @s, sealed_amk = NULL, collected_at = @now WHERE id = @id", cancellationToken,
            ("s", (short)(live ? 4 : 3)), ("now", now), ("id", requestId)).ConfigureAwait(false);
        if (!live)
        {
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new ApprovalPoll(ApprovalState.Denied);
        }

        var login = await signIn.StartApprovedSessionAsync(connection, tx, accountId.Value, deviceId, cancellationToken).ConfigureAwait(false);
        return new ApprovalPoll(ApprovalState.Approved, login, sealedAmk);
    }

    private static DeviceRejectedException Invalid(string why) => new(DeviceRejection.Invalid, "Invalid request: " + why + ".");

    private static DeviceRejectedException NotFound() => new(DeviceRejection.NotFound, "No such device or request on this account.");

    private static byte[] Hash(string token) => Sha256.Hash(System.Text.Encoding.UTF8.GetBytes(token)).AsSpan().ToArray();

    private static void CheckName(byte[]? encName)
    {
        if (encName is null || encName.Length is < 1 or > 512)
        {
            throw Invalid("enc_name must be 1–512 bytes");
        }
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

    /// <summary>A pending, unexpired request of this account, locked; otherwise NotFound or WrongState.</summary>
    private static async Task<(Guid DeviceId, short Platform, byte[] X25519, byte[] Ed25519)> OpenRequestAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid accountId, Guid requestId, DateTimeOffset now, CancellationToken ct)
    {
        await using var find = new NpgsqlCommand("SELECT device_id, device_platform, device_x25519_pub, device_ed25519_pub, status, expires_at <= @now FROM device_approvals WHERE id = @id AND account_id = @a FOR UPDATE", c, tx);
        find.Parameters.AddWithValue("id", requestId);
        find.Parameters.AddWithValue("a", accountId);
        find.Parameters.AddWithValue("now", now);
        await using var r = await find.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false))
        {
            throw NotFound();
        }

        return r.GetInt16(4) != 1 || r.GetBoolean(5)
            ? throw new DeviceRejectedException(DeviceRejection.WrongState, "This request was already decided or has expired.")
            : (r.GetGuid(0), r.GetInt16(1), (byte[])r[2], (byte[])r[3]);
    }

    private static async Task<int> Exec(NpgsqlConnection c, NpgsqlTransaction tx, string sql, CancellationToken ct, params (string Name, object Value)[] p)
    {
        await using var cmd = new NpgsqlCommand(sql, c, tx);
        foreach (var (n, v) in p)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task Audit(NpgsqlConnection c, NpgsqlTransaction tx, Guid accountId, Guid deviceId, AuditEvent e, CancellationToken ct) =>
        await Exec(c, tx, "INSERT INTO audit_log (account_id, device_id, event) VALUES (@a, @d, @ev)", ct, ("a", accountId), ("d", deviceId), ("ev", (short)e)).ConfigureAwait(false);
}
