using System.Net;
using System.Net.Sockets;
using DataSynx.Core.Accounts;
using DataSynx.Core.Crypto;
using DataSynx.Secrets;
using Npgsql;

namespace DataSynx.Api.Accounts;

/// <summary>One rate-limit rule: at most <see cref="Limit"/> hits per <see cref="Window"/>.</summary>
public sealed class RateRule
{
    /// <summary>Hits allowed per window.</summary>
    public int Limit { get; set; }

    /// <summary>Window length.</summary>
    public TimeSpan Window { get; set; }
}

/// <summary>Abuse-control settings (<c>Abuse</c>). Rules can be overridden by name, e.g. <c>Abuse:Rules:login.ip:Limit</c>.</summary>
public sealed class AbuseOptions
{
    /// <summary>Rate limiting on/off (test hosts turn it off; never do so in production).</summary>
    public bool RateLimitsEnabled { get; set; } = true;

    /// <summary>Login lockout on/off (test hosts turn it off; never do so in production).</summary>
    public bool LockoutEnabled { get; set; } = true;

    /// <summary>Failed logins (or second-factor codes) for one address before lockouts start.</summary>
    public int LockoutThreshold { get; set; } = 5;

    /// <summary>First lockout; each further failure doubles it.</summary>
    public TimeSpan LockoutBase { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Longest lockout (kept short, since anyone can trigger one for any address).</summary>
    public TimeSpan LockoutMax { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Failures older than this are forgotten.</summary>
    public TimeSpan LockoutMemory { get; set; } = TimeSpan.FromHours(24);

    /// <summary>Per-scope overrides of <see cref="RateLimiter.DefaultRules"/>.</summary>
    public Dictionary<string, RateRule> Rules { get; } = new(StringComparer.Ordinal);
}

/// <summary>Too many attempts. <see cref="RetryAfter"/> says when to try again.</summary>
public sealed class RateLimitedException(TimeSpan retryAfter) : Exception($"Too many attempts. Try again in {Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds))} seconds.")
{
    /// <summary>How long until the next attempt can succeed.</summary>
    public TimeSpan RetryAfter { get; } = retryAfter;
}

/// <summary>
/// The client's network address, after trusted-proxy handling (<c>Network:TrustedProxies</c>), in the two shapes the
/// server uses: a <b>limit key</b> (the full IPv4 address, or the IPv6 /64, which is what one subscriber gets) and an
/// <b>audit prefix</b> (IPv4 /24, IPv6 /48: enough to recognise a network, not a household). Full addresses are never
/// stored.
/// </summary>
public static class ClientNetwork
{
    /// <summary>The remote address of the current request, or null (in-process callers, tests).</summary>
    public static IPAddress? Address(HttpContext? context)
    {
        var a = context?.Connection.RemoteIpAddress;
        return a is { IsIPv4MappedToIPv6: true } ? a.MapToIPv4() : a;
    }

    /// <summary>What rate limits count against.</summary>
    public static string LimitKey(IPAddress? address) => address switch
    {
        null => "unknown",
        { AddressFamily: AddressFamily.InterNetworkV6 } => Prefix(address, 64),
        _ => address.ToString(),
    };

    /// <summary>What the audit log records.</summary>
    public static string? AuditPrefix(IPAddress? address) => address switch
    {
        null => null,
        { AddressFamily: AddressFamily.InterNetworkV6 } => Prefix(address, 48),
        _ => Prefix(address, 24),
    };

    private static string Prefix(IPAddress address, int bits)
    {
        var bytes = address.GetAddressBytes();
        for (var i = 0; i < bytes.Length; i++)
        {
            var keep = Math.Clamp(bits - (i * 8), 0, 8);
            bytes[i] &= (byte)(0xff << (8 - keep));
        }

        return new IPAddress(bytes) + "/" + bits.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
}

/// <summary>
/// Fixed-window rate limits shared by all API instances (PostgreSQL). Each scope and key (an IP, an address) maps to a
/// bucket named by an HMAC under a server secret, so the table never holds an IP or an email address. One atomic
/// upsert per hit.
/// </summary>
public sealed class RateLimiter(NpgsqlDataSource db, ServerSecretStore secrets, AbuseOptions options, TimeProvider time)
{
    /// <summary>The built-in limits (overridable in <see cref="AbuseOptions.Rules"/>).</summary>
    public static readonly IReadOnlyDictionary<string, (int Limit, TimeSpan Window)> DefaultRules = new Dictionary<string, (int, TimeSpan)>(StringComparer.Ordinal)
    {
        ["register.ip"] = (10, TimeSpan.FromHours(1)),
        ["verify-email.ip"] = (30, TimeSpan.FromMinutes(1)),
        ["resend.ip"] = (10, TimeSpan.FromHours(1)),
        ["prelogin.ip"] = (60, TimeSpan.FromMinutes(1)),
        ["prelogin.email"] = (30, TimeSpan.FromMinutes(1)),
        ["login.ip"] = (30, TimeSpan.FromMinutes(1)),
        ["complete-mfa.ip"] = (30, TimeSpan.FromMinutes(1)),
        ["refresh.ip"] = (300, TimeSpan.FromMinutes(1)),
        ["start-recovery.ip"] = (10, TimeSpan.FromHours(1)),
        ["start-recovery.email"] = (5, TimeSpan.FromHours(1)),
        ["recovery-email-code.email"] = (3, TimeSpan.FromHours(1)),
        ["complete-recovery.ip"] = (20, TimeSpan.FromHours(1)),
        ["approval-request.ip"] = (10, TimeSpan.FromHours(1)),
        ["approval-request.email"] = (10, TimeSpan.FromHours(1)),
        ["approval-poll.ip"] = (240, TimeSpan.FromMinutes(1)),
        ["key-lookup.account"] = (120, TimeSpan.FromMinutes(1)), // the key directory (F-6.1): enough to share, too few to sweep for addresses
        ["share.account"] = (600, TimeSpan.FromHours(1)),         // sharing calls that change something (F-6.2)
        ["share-invite.account"] = (50, TimeSpan.FromDays(1)),    // invites email people who never signed up, so they're scarce
        ["link.account"] = (300, TimeSpan.FromHours(1)),          // creating and changing public links (F-6.7)
        ["diagnostics.ip"] = (30, TimeSpan.FromHours(1)),         // opt-in client crash reports and usage counts (F-8.14)
        ["link-info.ip"] = (120, TimeSpan.FromMinutes(1)),        // anonymous: is this link password-protected?
        ["link-report.ip"] = (10, TimeSpan.FromHours(1)),         // anonymous abuse reports, per network
        ["link-report.link"] = (50, TimeSpan.FromHours(1)),       // and per link, so one link can't flood the queue
        ["link-open.ip"] = (30, TimeSpan.FromMinutes(1)),         // anonymous LinkAuth guesses, per network
        ["link-open.link"] = (60, TimeSpan.FromMinutes(1)),       // and per link, so a botnet can't spread guesses
        ["link-browse.ip"] = (600, TimeSpan.FromMinutes(1)),      // listing folders and fetching tickets in an open link
        ["admin-login.ip"] = (10, TimeSpan.FromMinutes(1)),
        ["admin-setup.ip"] = (10, TimeSpan.FromHours(1)),
    };

    /// <summary>Counts a hit; throws <see cref="RateLimitedException"/> if the scope's limit for this key is exceeded.</summary>
    public async Task HitAsync(string scope, string key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(key);
        if (!options.RateLimitsEnabled)
        {
            return;
        }

        var (limit, window) = Rule(scope);
        var now = time.GetUtcNow();
        var windowStart = DateTimeOffset.FromUnixTimeMilliseconds(now.ToUnixTimeMilliseconds() / (long)window.TotalMilliseconds * (long)window.TotalMilliseconds);
        await using var cmd = db.CreateCommand("""
            INSERT INTO rate_limits (bucket, window_start, hits) VALUES (@b, @w, 1)
            ON CONFLICT (bucket) DO UPDATE SET
                hits = CASE WHEN rate_limits.window_start = EXCLUDED.window_start THEN rate_limits.hits + 1 ELSE 1 END,
                window_start = EXCLUDED.window_start
            RETURNING hits
            """);
        cmd.Parameters.AddWithValue("b", await BucketAsync(secrets, scope, key, cancellationToken).ConfigureAwait(false));
        cmd.Parameters.AddWithValue("w", windowStart);
        var hits = (int)(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        if (hits > limit)
        {
            throw new RateLimitedException(windowStart + window - now);
        }
    }

    /// <summary>The bucket for a scope and key: an HMAC, so the stored value reveals neither.</summary>
    internal static async Task<byte[]> BucketAsync(ServerSecretStore secrets, string scope, string key, CancellationToken ct)
    {
        var secret = await secrets.GetOrCreateAsync(SecretPurposes.AbuseKey, 32, ct).ConfigureAwait(false);
        return HmacSha256.Compute(secret, System.Text.Encoding.UTF8.GetBytes(scope + "\0" + key));
    }

    /// <summary>The canonical form of an email for keys: normalised if valid, otherwise trimmed and lower-cased.</summary>
    public static string EmailKey(string? email) => EmailAddresses.Normalize(email) ?? (email ?? string.Empty).Trim().ToLowerInvariant();

    private (int Limit, TimeSpan Window) Rule(string scope)
    {
        var (limit, window) = DefaultRules.TryGetValue(scope, out var d) ? d : throw new ArgumentException("Unknown rate-limit scope: " + scope, nameof(scope));
        if (options.Rules.TryGetValue(scope, out var o))
        {
            limit = o.Limit > 0 ? o.Limit : limit;
            window = o.Window > TimeSpan.Zero ? o.Window : window;
        }

        return (limit, window);
    }
}

/// <summary>
/// Exponential lockout on failed sign-ins (F-3.7), per email address: after <see cref="AbuseOptions.LockoutThreshold"/>
/// failures (wrong password or wrong second-factor code), each further failure locks the address for twice as long,
/// from <see cref="AbuseOptions.LockoutBase"/> up to <see cref="AbuseOptions.LockoutMax"/>. Keyed by the address
/// whether or not an account exists, so a lockout never reveals that. A success clears it.
/// </summary>
public sealed class LoginLockout(NpgsqlDataSource db, ServerSecretStore secrets, AbuseOptions options, TimeProvider time)
{
    private const string Scope = "login-failures.email";

    /// <summary>Throws <see cref="RateLimitedException"/> while the address is locked.</summary>
    public async Task ThrowIfLockedAsync(string normalizedEmail, CancellationToken cancellationToken)
    {
        if (!options.LockoutEnabled)
        {
            return;
        }

        await using var cmd = db.CreateCommand("SELECT locked_until FROM login_failures WHERE bucket = @b");
        cmd.Parameters.AddWithValue("b", await RateLimiter.BucketAsync(secrets, Scope, normalizedEmail, cancellationToken).ConfigureAwait(false));
        var until = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        if (until is DateTime t && new DateTimeOffset(t, TimeSpan.Zero) > now)
        {
            throw new RateLimitedException(new DateTimeOffset(t, TimeSpan.Zero) - now);
        }
    }

    /// <summary>Records a failure (in its own transaction, so it sticks even when the sign-in's transaction rolls back).</summary>
    public async Task RecordFailureAsync(string normalizedEmail, CancellationToken cancellationToken)
    {
        if (!options.LockoutEnabled)
        {
            return;
        }

        var now = time.GetUtcNow();
        await using var cmd = db.CreateCommand("""
            INSERT INTO login_failures (bucket, failures, last_failure_at) VALUES (@b, 1, @now)
            ON CONFLICT (bucket) DO UPDATE SET
                failures = CASE WHEN login_failures.last_failure_at < @forget THEN 1 ELSE login_failures.failures + 1 END,
                last_failure_at = @now
            RETURNING failures
            """);
        var bucket = await RateLimiter.BucketAsync(secrets, Scope, normalizedEmail, cancellationToken).ConfigureAwait(false);
        cmd.Parameters.AddWithValue("b", bucket);
        cmd.Parameters.AddWithValue("now", now);
        cmd.Parameters.AddWithValue("forget", now - options.LockoutMemory);
        var failures = (int)(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        if (failures < options.LockoutThreshold)
        {
            return;
        }

        var doublings = Math.Min(failures - options.LockoutThreshold, 20);
        var lockFor = TimeSpan.FromTicks(Math.Min(options.LockoutMax.Ticks, options.LockoutBase.Ticks << doublings));
        await using var lockCmd = db.CreateCommand("UPDATE login_failures SET locked_until = @until WHERE bucket = @b");
        lockCmd.Parameters.AddWithValue("until", now + lockFor);
        lockCmd.Parameters.AddWithValue("b", bucket);
        await lockCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Clears failures after a successful sign-in.</summary>
    public async Task ResetAsync(string normalizedEmail, CancellationToken cancellationToken)
    {
        if (!options.LockoutEnabled)
        {
            return;
        }

        await using var cmd = db.CreateCommand("DELETE FROM login_failures WHERE bucket = @b");
        cmd.Parameters.AddWithValue("b", await RateLimiter.BucketAsync(secrets, Scope, normalizedEmail, cancellationToken).ConfigureAwait(false));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// The account security log (<c>audit_log</c>): every security event, with the device and the client's network prefix
/// (never a full address). Shown to the user (<c>ListSecurityEvents</c>); never written to application logs.
/// </summary>
public sealed class AuditLog(IHttpContextAccessor http)
{
    /// <summary>Records an event inside the caller's transaction.</summary>
    public async Task WriteAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid accountId, Guid? deviceId, AuditEvent e, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("INSERT INTO audit_log (account_id, device_id, event, ip_prefix) VALUES (@a, @d, @ev, @ip::cidr)", connection, tx);
        cmd.Parameters.AddWithValue("a", accountId);
        cmd.Parameters.Add(new NpgsqlParameter<Guid?>("d", deviceId) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid });
        cmd.Parameters.AddWithValue("ev", (short)e);
        cmd.Parameters.Add(new NpgsqlParameter<string?>("ip", ClientNetwork.AuditPrefix(ClientNetwork.Address(http.HttpContext))) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One page of an account's events, newest first, before <paramref name="beforeId"/> (exclusive) if given.</summary>
    public static async Task<IReadOnlyList<(long Id, AuditEvent Event, Guid? DeviceId, string? IpPrefix, DateTimeOffset At)>> ListAsync(
        NpgsqlDataSource db, Guid accountId, long? beforeId, int pageSize, CancellationToken cancellationToken)
    {
        await using var cmd = db.CreateCommand("""
            SELECT id, event, device_id, host(ip_prefix) || '/' || masklen(ip_prefix), at FROM audit_log
            WHERE account_id = @a AND (@before::bigint IS NULL OR id < @before)
            ORDER BY id DESC LIMIT @n
            """);
        cmd.Parameters.AddWithValue("a", accountId);
        cmd.Parameters.Add(new NpgsqlParameter<long?>("before", beforeId) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bigint });
        cmd.Parameters.AddWithValue("n", pageSize);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<(long, AuditEvent, Guid?, string?, DateTimeOffset)>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add((r.GetInt64(0), (AuditEvent)r.GetInt16(1), r.IsDBNull(2) ? null : r.GetGuid(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetFieldValue<DateTimeOffset>(4)));
        }

        return list;
    }
}
