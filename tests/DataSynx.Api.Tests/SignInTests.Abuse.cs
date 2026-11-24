using System.Net;
using DataSynx.Api.Accounts;
using DataSynx.Core.Crypto;
using DataSynx.Protocol.Account.V1;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace DataSynx.Api.Tests;

/// <summary>Abuse controls and the security log (F-3.7).</summary>
public sealed partial class SignInTests
{
    /// <summary>A second API instance on the same database, with abuse controls on (and any overrides).</summary>
    private sealed class AbuseHost(WebApplicationFactory<Program> factory) : IAsyncDisposable
    {
        private readonly GrpcChannel _channel = Channel(factory);

        public WebApplicationFactory<Program> Factory { get; } = factory;

        public AccountService.AccountServiceClient Accounts => new(_channel);

        public DeviceService.DeviceServiceClient Devices => new(_channel);

        public DataSynx.Protocol.Sharing.V1.LinkService.LinkServiceClient Links => new(_channel);

        public DataSynx.Protocol.Diagnostics.V1.DiagnosticsService.DiagnosticsServiceClient Diagnostics => new(_channel);

        public async ValueTask DisposeAsync()
        {
            _channel.Dispose();
            await Factory.DisposeAsync();
        }
    }

    private AbuseHost Abuse(params (string Key, string Value)[] overrides)
    {
        var settings = new Dictionary<string, string?> { ["Abuse:RateLimitsEnabled"] = "true", ["Abuse:LockoutEnabled"] = "true" };
        foreach (var (k, v) in overrides)
        {
            settings[k] = v;
        }

        return new AbuseHost(Factory(settings));
    }

    private static Metadata From(string ip, string? accessToken = null)
    {
        var m = new Metadata { { "x-test-client-ip", ip } };
        if (accessToken is not null)
        {
            m.Add("authorization", "Bearer " + accessToken);
        }

        return m;
    }

    private static async Task<(StatusCode Status, int RetryAfter, string Detail)> Refused(Func<Task> call)
    {
        var e = await Assert.ThrowsAsync<RpcException>(call);
        var retry = e.Trailers.GetValue("retry-after");
        return (e.StatusCode, retry is null ? -1 : int.Parse(retry, System.Globalization.CultureInfo.InvariantCulture), e.Status.Detail);
    }

    // ---- Lockout ----

    [Fact]
    public async Task Failed_logins_lock_an_address_with_doubling_delays_whether_or_not_it_has_an_account()
    {
        await using var host = Abuse();
        var real = await RegisterAsync("locked@example.com");
        var ghost = new TestAccount("ghost-locked@example.com", Guid.Empty, real.Keys);
        Task Wrong(TestAccount a) => host.Accounts.LoginAsync(LoginRequest(a, NewDevice(), authKey: new byte[32]), From("192.0.2.1"), cancellationToken: Ct).ResponseAsync;
        Task Right(TestAccount a) => host.Accounts.LoginAsync(LoginRequest(a, NewDevice()), From("192.0.2.1"), cancellationToken: Ct).ResponseAsync;

        foreach (var a in new[] { real, ghost })
        {
            for (var i = 0; i < 5; i++)
            {
                Assert.Equal(StatusCode.Unauthenticated, (await Refused(() => Wrong(a))).Status);
            }
        }

        // Both addresses are now locked for a minute, identically, even to the right password.
        var realLocked = await Refused(() => Right(real));
        var ghostLocked = await Refused(() => Right(ghost));
        Assert.Equal(StatusCode.ResourceExhausted, realLocked.Status);
        Assert.Equal((realLocked.Status, realLocked.Detail[..20]), (ghostLocked.Status, ghostLocked.Detail[..20]));
        Assert.InRange(realLocked.RetryAfter, 50, 60);

        // After it, one more failure locks for two minutes; the cap is 15.
        _time.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(StatusCode.Unauthenticated, (await Refused(() => Wrong(real))).Status);
        Assert.InRange((await Refused(() => Right(real))).RetryAfter, 110, 120);
        for (var i = 0; i < 6; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(16));
            _ = await Refused(() => Wrong(real));
        }

        Assert.InRange((await Refused(() => Right(real))).RetryAfter, 14 * 60, 15 * 60);

        // Once it lapses, the right password works and clears the count.
        _time.Advance(TimeSpan.FromMinutes(16));
        Assert.NotNull(await host.Accounts.LoginAsync(LoginRequest(real, NewDevice()), From("192.0.2.1"), cancellationToken: Ct));
        Assert.Equal(StatusCode.Unauthenticated, (await Refused(() => Wrong(real))).Status); // counting from zero again
        Assert.NotNull(await host.Accounts.LoginAsync(LoginRequest(real, NewDevice()), From("192.0.2.1"), cancellationToken: Ct));
    }

    [Fact]
    public async Task Wrong_two_factor_codes_count_and_a_correct_password_alone_does_not_clear_them()
    {
        var mfa = await EnrolledAsync("mfa-lock@example.com");
        await using var host = Abuse();
        async Task<string> Challenge() => (await host.Accounts.LoginAsync(LoginRequest(mfa.Account, NewDevice()), From("192.0.2.2"), cancellationToken: Ct)).MfaChallenge;
        Task Code(string c, string code) => host.Accounts.CompleteMfaAsync(new CompleteMfaRequest { MfaChallenge = c, Factor = new SecondFactor { TotpCode = code } }, From("192.0.2.2"), cancellationToken: Ct).ResponseAsync;

        var first = await Challenge();
        for (var i = 0; i < 4; i++)
        {
            _ = await Refused(() => Code(first, "000000"));
        }

        var second = await Challenge(); // the password was right: still 4 failures on the books
        _ = await Refused(() => Code(second, "000000"));
        Assert.Equal(StatusCode.ResourceExhausted, (await Refused(() => Challenge())).Status);
        Assert.Equal(StatusCode.ResourceExhausted, (await Refused(() => Code(second, CodeAt(mfa.Secret)))).Status);
    }

    // ---- Rate limits ----

    [Fact]
    public async Task Sign_in_attempts_are_limited_per_network_address()
    {
        await using var host = Abuse(("Abuse:Rules:login.ip:Limit", "3"), ("Abuse:Rules:login.ip:Window", "00:01:00"));
        var a = await RegisterAsync("iplimit@example.com");
        Task Login(string ip) => host.Accounts.LoginAsync(LoginRequest(a, NewDevice()), From(ip), cancellationToken: Ct).ResponseAsync;

        for (var i = 0; i < 3; i++)
        {
            await Login("198.51.100.7");
        }

        var refused = await Refused(() => Login("198.51.100.7"));
        Assert.Equal(StatusCode.ResourceExhausted, refused.Status);
        Assert.InRange(refused.RetryAfter, 1, 60);
        await Login("198.51.100.8"); // a different address has its own allowance

        // IPv6: one /64 is one subscriber, so addresses inside it share a limit.
        for (var i = 1; i <= 3; i++)
        {
            await Login($"2001:db8:1:2::{i}");
        }

        Assert.Equal(StatusCode.ResourceExhausted, (await Refused(() => Login("2001:db8:1:2:ffff::9"))).Status);
        await Login("2001:db8:1:3::1");

        _time.Advance(TimeSpan.FromMinutes(1));
        await Login("198.51.100.7"); // a new window
    }

    [Fact]
    public async Task Per_address_limits_hold_across_networks_for_known_and_unknown_addresses()
    {
        await using var host = Abuse(("Abuse:Rules:prelogin.email:Limit", "2"));
        _ = await RegisterAsync("prelimit@example.com");
        foreach (var email in new[] { "prelimit@example.com", "nobody-prelimit@example.com" })
        {
            _ = await host.Accounts.PreLoginAsync(new PreLoginRequest { Email = email }, From("203.0.113.1"), cancellationToken: Ct);
            _ = await host.Accounts.PreLoginAsync(new PreLoginRequest { Email = email.ToUpperInvariant() }, From("203.0.113.2"), cancellationToken: Ct);
            Assert.Equal(StatusCode.ResourceExhausted, (await Refused(() => host.Accounts.PreLoginAsync(new PreLoginRequest { Email = email }, From("203.0.113.3"), cancellationToken: Ct).ResponseAsync)).Status);
        }
    }

    [Fact]
    public async Task Emailed_recovery_codes_are_limited_separately()
    {
        await using var host = Abuse(("Abuse:Rules:recovery-email-code.email:Limit", "1"));
        var mfa = await EnrolledAsync("codelimit@example.com");
        Task Start(bool code) => host.Accounts.StartRecoveryAsync(new StartRecoveryRequest { Email = mfa.Account.Email, SendEmailCode = code }, From("203.0.113.9"), cancellationToken: Ct).ResponseAsync;
        await Start(code: true);
        Assert.Equal(StatusCode.ResourceExhausted, (await Refused(() => Start(code: true))).Status);
        await Start(code: false);
        Assert.Equal(1L, await Count("SELECT count(*) FROM email_outbox WHERE kind = 4"));
    }

    [Fact]
    public async Task The_verification_page_endpoint_answers_429_with_retry_after()
    {
        await using var host = Abuse(("Abuse:Rules:verify-email.ip:Limit", "2"));
        using var http = host.Factory.CreateClient();
        async Task<HttpResponseMessage> Post()
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/verify-email") { Content = System.Net.Http.Json.JsonContent.Create(new { token = "x" }) };
            req.Headers.Add("x-test-client-ip", "203.0.113.50");
            return await http.SendAsync(req, Ct);
        }

        using (var r1 = await Post())
        {
            Assert.Equal(HttpStatusCode.BadRequest, r1.StatusCode);
        }

        using (var r2 = await Post())
        {
            Assert.Equal(HttpStatusCode.BadRequest, r2.StatusCode);
        }

        using var r3 = await Post();
        Assert.Equal(HttpStatusCode.TooManyRequests, r3.StatusCode);
        Assert.NotNull(r3.Headers.RetryAfter);
    }

    [Fact]
    public async Task Counters_never_store_an_address_or_an_ip()
    {
        await using var host = Abuse();
        var a = await RegisterAsync("stored@example.com");
        _ = await Refused(() => host.Accounts.LoginAsync(LoginRequest(a, NewDevice(), authKey: new byte[32]), From("192.0.2.77"), cancellationToken: Ct).ResponseAsync);
        _ = await host.Accounts.PreLoginAsync(new PreLoginRequest { Email = a.Email }, From("192.0.2.77"), cancellationToken: Ct);

        var buckets = new List<byte[]>();
        await using (var cmd = _db.DataSource.CreateCommand("SELECT bucket FROM rate_limits UNION ALL SELECT bucket FROM login_failures"))
        await using (var r = await cmd.ExecuteReaderAsync(Ct))
        {
            while (await r.ReadAsync(Ct))
            {
                buckets.Add((byte[])r[0]);
            }
        }

        Assert.True(buckets.Count >= 3);
        var plain = new[] { System.Text.Encoding.UTF8.GetBytes(a.Email), System.Text.Encoding.UTF8.GetBytes("192.0.2.77"), Sha256.Hash(System.Text.Encoding.UTF8.GetBytes(a.Email)).AsSpan().ToArray() };
        Assert.All(buckets, b => Assert.All(plain, p => Assert.Equal(-1, b.AsSpan().IndexOf(p))));
    }

    // ---- Security log ----

    [Fact]
    public async Task The_security_log_lists_the_accounts_events_newest_first_with_network_prefixes()
    {
        await using var host = Abuse();
        var a = await RegisterAsync("seclog@example.com");
        var other = await RegisterAsync("seclog-other@example.com");
        var v4 = (await host.Accounts.LoginAsync(LoginRequest(a, NewDevice()), From("203.0.113.77"), cancellationToken: Ct)).Session;
        var phone = NewDevice();
        var v6 = (await host.Accounts.LoginAsync(LoginRequest(a, phone), From("2001:db8:aaaa:bbbb::5"), cancellationToken: Ct)).Session;
        _ = await host.Accounts.LoginAsync(LoginRequest(other, NewDevice()), From("198.51.100.1"), cancellationToken: Ct);

        var page1 = await host.Accounts.ListSecurityEventsAsync(new ListSecurityEventsRequest { PageSize = 2 }, From("203.0.113.77", v4.AccessToken), cancellationToken: Ct);
        Assert.Equal(2, page1.Events.Count);
        Assert.Equal(SecurityEventType.SignedIn, page1.Events[0].Type);
        Assert.Equal("2001:db8:aaaa::/48", page1.Events[0].IpPrefix);
        Assert.Equal(Id(phone.Id), page1.Events[0].DeviceId);
        Assert.Equal(SecurityEventType.DeviceAdded, page1.Events[1].Type);
        Assert.NotEmpty(page1.NextPageToken);

        var rest = await host.Accounts.ListSecurityEventsAsync(new ListSecurityEventsRequest { PageSize = 100, PageToken = page1.NextPageToken }, From("203.0.113.77", v4.AccessToken), cancellationToken: Ct);
        Assert.Equal([SecurityEventType.SignedIn, SecurityEventType.DeviceAdded, SecurityEventType.AccountRegistered], rest.Events.Select(e => e.Type));
        Assert.Equal("203.0.113.0/24", rest.Events[0].IpPrefix);
        Assert.Equal(string.Empty, rest.Events[2].IpPrefix); // registered through a host with no address
        Assert.Empty(rest.NextPageToken);
        Assert.DoesNotContain(page1.Events.Concat(rest.Events), e => e.IpPrefix.StartsWith("198.51.100", StringComparison.Ordinal)); // only this account's

        Assert.Equal(StatusCode.InvalidArgument, (await Refused(() => host.Accounts.ListSecurityEventsAsync(new ListSecurityEventsRequest { PageToken = "-1" }, From("203.0.113.77", v4.AccessToken), cancellationToken: Ct).ResponseAsync)).Status);
        Assert.Equal(StatusCode.Unauthenticated, (await Refused(() => host.Accounts.ListSecurityEventsAsync(new ListSecurityEventsRequest(), From("203.0.113.77"), cancellationToken: Ct).ResponseAsync)).Status);
        Assert.Equal(0L, await Count("SELECT count(*) FROM audit_log WHERE host(ip_prefix) IN ('203.0.113.77', '2001:db8:aaaa:bbbb::5')")); // never a full address
        _ = v6;
    }

    [Fact]
    public async Task Behind_a_trusted_proxy_the_forwarded_client_address_is_used_and_otherwise_ignored()
    {
        await using var host = Abuse(("Network:TrustedProxies:0", "10.0.0.1"));
        var a = await RegisterAsync("proxy@example.com");
        async Task<string> LoginVia(string proxy, string forwardedFor)
        {
            var m = From(proxy);
            m.Add("x-forwarded-for", forwardedFor);
            var s = (await host.Accounts.LoginAsync(LoginRequest(a, NewDevice()), m, cancellationToken: Ct)).Session;
            var events = await host.Accounts.ListSecurityEventsAsync(new ListSecurityEventsRequest { PageSize = 1 }, From(proxy, s.AccessToken), cancellationToken: Ct);
            return events.Events[0].IpPrefix;
        }

        Assert.Equal("203.0.113.0/24", await LoginVia("10.0.0.1", "203.0.113.9"));  // trusted proxy: its client counts
        Assert.Equal("10.0.0.0/24", await LoginVia("10.0.0.2", "203.0.113.9"));     // anyone else can't spoof an address
    }

    [Theory]
    [InlineData("203.0.113.77", "203.0.113.77", "203.0.113.0/24")]
    [InlineData("::ffff:203.0.113.77", "203.0.113.77", "203.0.113.0/24")]
    [InlineData("2001:db8:1:2:3:4:5:6", "2001:db8:1:2::/64", "2001:db8:1::/48")]
    public void Client_addresses_become_limit_keys_and_audit_prefixes(string address, string limitKey, string auditPrefix)
    {
        var ip = ClientNetwork.Address(new Microsoft.AspNetCore.Http.DefaultHttpContext { Connection = { RemoteIpAddress = IPAddress.Parse(address) } });
        Assert.Equal(limitKey, ClientNetwork.LimitKey(ip));
        Assert.Equal(auditPrefix, ClientNetwork.AuditPrefix(ip));
        Assert.Equal("unknown", ClientNetwork.LimitKey(null));
        Assert.Null(ClientNetwork.AuditPrefix(null));
    }
}
