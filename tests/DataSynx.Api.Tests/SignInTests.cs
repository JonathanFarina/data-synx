using System.Text;
using System.Text.Json;
using DataSynx.Api.Accounts;
using DataSynx.Core.Accounts;
using DataSynx.Core.Crypto;
using DataSynx.Keys;
using DataSynx.Protocol.Account.V1;
using DataSynx.Testing;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using KeyMaterial = DataSynx.Keys.AccountKeyMaterial;

namespace DataSynx.Api.Tests;

/// <summary>Sign-in, device registration and sessions end to end: real client keys, gRPC and PostgreSQL.</summary>
public sealed partial class SignInTests : IAsyncLifetime
{
    private const string Password = "correct horse battery staple";
    private readonly SmtpSink _smtp = new();
    private readonly ManualTime _time = new();
    private readonly List<IDisposable> _disposables = [];
    private readonly List<string> _cleanupDirectories = [];
    private readonly string _keyring = DataSynx.Secrets.LocalKeyringProvider.NewKeyringJson("test");
    private PostgresTestDatabase _db = null!;
    private WebApplicationFactory<Program> _factory = null!;
    private GrpcChannel _channel = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private AccountService.AccountServiceClient Client => new(_channel);

    public async ValueTask InitializeAsync()
    {
        _db = await PostgresTestDatabase.CreateAsync();
        _factory = Factory();
        _channel = Channel(_factory);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var d in _disposables)
        {
            d.Dispose();
        }

        _channel.Dispose();
        await _factory.DisposeAsync();
        await _db.DisposeAsync();
        await _smtp.DisposeAsync();
        foreach (var dir in _cleanupDirectories.Where(Directory.Exists))
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static GrpcChannel Channel(WebApplicationFactory<Program> f) =>
        GrpcChannel.ForAddress(f.Server.BaseAddress, new GrpcChannelOptions { HttpHandler = f.Server.CreateHandler() });

    private WebApplicationFactory<Program> Factory(IDictionary<string, string?>? settings = null) => new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
    {
        ApiTestHost.Configure(web, _db, _smtp.Port, _keyring);
        web.ConfigureAppConfiguration((_, c) =>
        {
            c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Logging:LogLevel:Default"] = "Trace",
                ["Logging:LogLevel:Microsoft.AspNetCore"] = "Trace",
            });
            if (settings is not null)
            {
                c.AddInMemoryCollection(settings);
            }
        });
        web.ConfigureTestServices(s =>
        {
            s.AddSingleton<TimeProvider>(_time);
            s.AddSingleton<Microsoft.AspNetCore.Hosting.IStartupFilter, TestClientAddress>();
        });
        web.ConfigureLogging(l =>
        {
            l.SetMinimumLevel(LogLevel.Trace);
            l.AddFilter(_ => true);
            l.AddFakeLogging();
        });
    });

    // ---- Client side, as an app would do it ----

    private sealed record TestAccount(string Email, Guid AccountId, NewAccount Keys);

    private sealed record TestDevice(Guid Id, DeviceKeys Keys);

    private async Task<TestAccount> RegisterAsync(string email)
    {
        var (request, account) = RegistrationTests.NewRegistration(email);
        _disposables.Add(account.Keys);
        await Client.RegisterAsync(request, cancellationToken: Ct);
        return new TestAccount(EmailAddresses.Normalize(email)!, new Guid(request.AccountId.ToByteArray(), bigEndian: true), account);
    }

    private TestDevice NewDevice()
    {
        var keys = DeviceKeys.Generate();
        _disposables.Add(keys);
        return new TestDevice(Guid.CreateVersion7(), keys);
    }

    private long Now => _time.GetUtcNow().ToUnixTimeSeconds();

    private LoginRequest LoginRequest(TestAccount a, TestDevice d, byte[]? authKey = null, string? email = null, long? proofTime = null)
    {
        var ts = proofTime ?? Now;
        var x = d.Keys.Agreement.PublicKey;
        return new LoginRequest
        {
            Email = email ?? a.Email,
            AuthKey = ByteString.CopyFrom(authKey ?? a.Keys.PasswordKeys.AuthKey.Span.ToArray()),
            Device = new DeviceRegistration
            {
                DeviceId = Id(d.Id),
                EncName = ByteString.CopyFrom(SecureRandom.GetBytes(40)),
                Platform = DevicePlatform.Macos,
                X25519Public = ByteString.CopyFrom(x),
                Ed25519Public = ByteString.CopyFrom(d.Keys.Signing.PublicKey),
                ProofUnixSeconds = ts,
                ProofSignature = ByteString.CopyFrom(DeviceProof.SignLogin(d.Keys.Signing, EmailAddresses.Normalize(email ?? a.Email)!, d.Id, x, ts)),
            },
        };
    }

    private async Task<LoginResponse> LoginAsync(TestAccount a, TestDevice d) => await Client.LoginAsync(LoginRequest(a, d), cancellationToken: Ct);

    private RefreshRequest RefreshRequest(string token, TestDevice d, long? proofTime = null, Ed25519KeyPair? signer = null)
    {
        var ts = proofTime ?? Now;
        return new RefreshRequest
        {
            RefreshToken = token,
            DeviceId = Id(d.Id),
            ProofUnixSeconds = ts,
            ProofSignature = ByteString.CopyFrom(DeviceProof.SignRefresh(signer ?? d.Keys.Signing, token, d.Id, ts)),
        };
    }

    private async Task<Session> RefreshAsync(string token, TestDevice d) => (await Client.RefreshAsync(RefreshRequest(token, d), cancellationToken: Ct)).Session;

    private async Task<GetAccountResponse> WhoAmI(string accessToken) =>
        await Client.GetAccountAsync(new GetAccountRequest(), new Metadata { { "authorization", "Bearer " + accessToken } }, cancellationToken: Ct);

    private static async Task<StatusCode> Status(Func<Task> call)
    {
        var e = await Assert.ThrowsAsync<RpcException>(call);
        return e.StatusCode;
    }

    private async Task<StatusCode> WhoAmIStatus(string accessToken) => await Status(() => WhoAmI(accessToken));

    private static ByteString Id(Guid g)
    {
        var b = new byte[16];
        _ = g.TryWriteBytes(b, bigEndian: true, out _);
        return ByteString.CopyFrom(b);
    }

    private async Task<long> Count(string sql, params (string, object)[] p)
    {
        await using var cmd = _db.DataSource.CreateCommand(sql);
        foreach (var (k, v) in p)
        {
            cmd.Parameters.AddWithValue(k, v);
        }

        return (long)(await cmd.ExecuteScalarAsync(Ct))!;
    }

    private async Task Exec(string sql, params (string, object)[] p)
    {
        await using var cmd = _db.DataSource.CreateCommand(sql);
        foreach (var (k, v) in p)
        {
            cmd.Parameters.AddWithValue(k, v);
        }

        await cmd.ExecuteNonQueryAsync(Ct);
    }

    // ---- Login ----

    [Fact]
    public async Task A_new_device_signs_in_with_the_password_and_unlocks_the_account()
    {
        var account = await RegisterAsync("Signer@Example.com");
        var device = NewDevice();

        // What the app does: PreLogin, derive keys locally, log in, unlock with what comes back.
        var pre = (await Client.PreLoginAsync(new PreLoginRequest { Email = "signer@example.COM" }, cancellationToken: Ct)).Kdf;
        Assert.Equal(account.Keys.Material.KdfSalt, pre.Salt.ToByteArray());
        using var derived = PasswordKeys.Derive(Password, pre.Salt.Span, new Argon2idParameters((int)pre.MemoryKib, (int)pre.Iterations));
        var login = await Client.LoginAsync(LoginRequest(account, device, authKey: derived.AuthKey.Span.ToArray()), cancellationToken: Ct);

        Assert.True(login.NewDevice);
        Assert.False(login.EmailVerified);
        var k = login.Keys;
        var material = new KeyMaterial
        {
            AccountId = new Guid(k.AccountId.ToByteArray(), bigEndian: true),
            KdfSalt = k.Kdf.Salt.ToByteArray(),
            KdfMemoryKiB = (int)k.Kdf.MemoryKib,
            KdfIterations = (int)k.Kdf.Iterations,
            WrappedAmkByPassword = k.WrappedAmkPassword.ToByteArray(),
            WrappedAmkByRecovery = account.Keys.Material.WrappedAmkByRecovery, // not sent at login; unused by Unlock
            IdentityAgreementPublicKey = k.IdentityX25519Public.ToByteArray(),
            IdentitySigningPublicKey = k.IdentityEd25519Public.ToByteArray(),
            WrappedIdentityAgreementKey = k.WrappedIdentityX25519.ToByteArray(),
            WrappedIdentitySigningKey = k.WrappedIdentityEd25519.ToByteArray(),
            RootFolderId = new Guid(k.RootFolderId.ToByteArray(), bigEndian: true),
            RootFolderGeneration = (byte)k.RootFolderGeneration,
            WrappedRootFolderKey = k.WrappedRootFolderKey.ToByteArray(),
        };
        using (var unlocked = AccountKeys.Unlock(material, derived))
        {
            Assert.Equal(account.Keys.Keys.IdentitySigning.PublicKey, unlocked.IdentitySigning.PublicKey);
        }

        var me = await WhoAmI(login.Session.AccessToken);
        Assert.Equal(account.AccountId, new Guid(me.AccountId.ToByteArray(), bigEndian: true));
        Assert.Equal(device.Id, new Guid(me.DeviceId.ToByteArray(), bigEndian: true));
        Assert.InRange(login.Session.AccessExpiresUnixSeconds - _time.GetUtcNow().AddMinutes(15).ToUnixTimeSeconds(), -2, 2);
        Assert.InRange(login.Session.RefreshExpiresUnixSeconds - _time.GetUtcNow().AddDays(30).ToUnixTimeSeconds(), -2, 2);

        // Stored: the device (approved, keys as sent), the refresh token only as a hash, and audit events.
        Assert.Equal(1L, await Count("SELECT count(*) FROM devices WHERE id = @d AND account_id = @a AND approved_at IS NOT NULL AND ed25519_pub = @e",
            ("d", device.Id), ("a", account.AccountId), ("e", device.Keys.Signing.PublicKey)));
        Assert.Equal(1L, await Count("SELECT count(*) FROM sessions WHERE refresh_hash = @h", ("h", Sha256.Hash(Encoding.UTF8.GetBytes(login.Session.RefreshToken)).AsSpan().ToArray())));
        Assert.StartsWith(SignIn.RefreshTokenPrefix, login.Session.RefreshToken, StringComparison.Ordinal);
        Assert.Equal(1L, await Count("SELECT count(*) FROM audit_log WHERE account_id = @a AND event = 4 AND device_id = @d", ("a", account.AccountId), ("d", device.Id)));
        Assert.Equal(1L, await Count("SELECT count(*) FROM audit_log WHERE account_id = @a AND event = 3", ("a", account.AccountId)));
    }

    [Fact]
    public async Task Wrong_password_and_unknown_email_fail_identically()
    {
        var account = await RegisterAsync("real@example.com");
        var device = NewDevice();
        var wrong = await Assert.ThrowsAsync<RpcException>(() => Client.LoginAsync(LoginRequest(account, device, authKey: new byte[32]), cancellationToken: Ct).ResponseAsync);
        var unknown = await Assert.ThrowsAsync<RpcException>(() => Client.LoginAsync(LoginRequest(account, device, email: "nobody@example.com"), cancellationToken: Ct).ResponseAsync);
        Assert.Equal(StatusCode.Unauthenticated, wrong.StatusCode);
        Assert.Equal((wrong.StatusCode, wrong.Status.Detail), (unknown.StatusCode, unknown.Status.Detail));
        Assert.Equal(0L, await Count("SELECT count(*) FROM devices"));
        Assert.Equal(0L, await Count("SELECT count(*) FROM sessions"));
    }

    [Fact]
    public async Task PreLogin_does_not_reveal_whether_an_account_exists()
    {
        var account = await RegisterAsync("exists@example.com");
        async Task<KdfParameters> Pre(string e) => (await Client.PreLoginAsync(new PreLoginRequest { Email = e }, cancellationToken: Ct)).Kdf;

        var real = await Pre("exists@example.com");
        var fake1 = await Pre("ghost@example.com");
        var fake2 = await Pre("  GHOST@example.com");
        var other = await Pre("phantom@example.com");

        Assert.Equal(account.Keys.Material.KdfSalt, real.Salt.ToByteArray());
        Assert.Equal(fake1, fake2); // stable for an address, however it's written
        Assert.NotEqual(fake1.Salt, other.Salt);
        Assert.Equal(16, fake1.Salt.Length);
        Assert.Equal((1u, (uint)Argon2idParameters.Default.MemoryKiB, (uint)Argon2idParameters.Default.Iterations), (fake1.Algorithm, fake1.MemoryKib, fake1.Iterations));

        // Stable across restarts and instances too: the salt key is a stored server secret.
        await using var second = Factory();
        using var channel = Channel(second);
        Assert.Equal(fake1, (await new AccountService.AccountServiceClient(channel).PreLoginAsync(new PreLoginRequest { Email = "ghost@example.com" }, cancellationToken: Ct)).Kdf);
    }

    public static TheoryData<string> BadDeviceProofs() => ["unsigned", "other-key", "other-email", "clock-behind", "clock-ahead", "no-name", "platform", "short-key", "empty-id"];

    [Theory]
    [MemberData(nameof(BadDeviceProofs))]
    public async Task A_device_must_prove_it_holds_its_key(string bad)
    {
        var account = await RegisterAsync("prover@example.com");
        var device = NewDevice();
        var request = bad switch
        {
            "clock-behind" => LoginRequest(account, device, proofTime: Now - 600),
            "clock-ahead" => LoginRequest(account, device, proofTime: Now + 600),
            _ => LoginRequest(account, device),
        };
        var d = request.Device;
        switch (bad)
        {
            case "unsigned": d.ProofSignature = ByteString.CopyFrom(new byte[64]); break;
            case "other-key": d.Ed25519Public = ByteString.CopyFrom(NewDevice().Keys.Signing.PublicKey); break;
            case "other-email": d.ProofSignature = ByteString.CopyFrom(DeviceProof.SignLogin(device.Keys.Signing, "someone@example.com", device.Id, d.X25519Public.Span, d.ProofUnixSeconds)); break;
            case "no-name": d.EncName = ByteString.Empty; break;
            case "platform": d.Platform = DevicePlatform.Unspecified; break;
            case "short-key": d.X25519Public = ByteString.CopyFrom(new byte[31]); break;
            case "empty-id": d.DeviceId = ByteString.CopyFrom(new byte[16]); break;
        }

        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Client.LoginAsync(request, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(0L, await Count("SELECT count(*) FROM sessions"));
    }

    [Fact]
    public async Task A_device_signing_in_again_is_reused_and_its_id_cannot_be_hijacked()
    {
        var alice = await RegisterAsync("alice@example.com");
        var bob = await RegisterAsync("bob@example.com");
        var device = NewDevice();
        Assert.True((await LoginAsync(alice, device)).NewDevice);
        Assert.False((await LoginAsync(alice, device)).NewDevice);
        Assert.Equal(1L, await Count("SELECT count(*) FROM audit_log WHERE event = 4"));

        // Bob can't claim Alice's device ID, with his own keys or by copying her public keys (he can't sign for them).
        Assert.Equal(StatusCode.AlreadyExists, await Status(() => LoginAsync(bob, new TestDevice(device.Id, NewDevice().Keys))));
        var impostor = new TestDevice(device.Id, NewDevice().Keys);
        Assert.Equal(StatusCode.AlreadyExists, await Status(() => LoginAsync(alice, impostor))); // same account, different keys

        await Exec("UPDATE devices SET revoked_at = now() WHERE id = @d", ("d", device.Id));
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => LoginAsync(alice, device)));
        Assert.True((await LoginAsync(alice, NewDevice())).NewDevice); // a fresh install is fine
    }

    [Fact]
    public async Task Suspension_blocks_sign_in_and_ends_existing_sessions_at_once()
    {
        var account = await RegisterAsync("suspend@example.com");
        var device = NewDevice();
        var session = (await LoginAsync(account, device)).Session;
        await Exec("UPDATE accounts SET suspended_at = now() WHERE id = @a", ("a", account.AccountId));

        Assert.Equal(StatusCode.PermissionDenied, await Status(() => LoginAsync(account, device)));
        Assert.Equal(StatusCode.Unauthenticated, await WhoAmIStatus(session.AccessToken));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => RefreshAsync(session.RefreshToken, device)));
    }

    // ---- Refresh ----

    [Fact]
    public async Task Refresh_rotates_and_a_replayed_token_revokes_the_whole_session()
    {
        var account = await RegisterAsync("rotate@example.com");
        var device = NewDevice();
        var first = (await LoginAsync(account, device)).Session;
        _time.Advance(TimeSpan.FromMinutes(10));
        var second = await RefreshAsync(first.RefreshToken, device);
        Assert.NotEqual(first.RefreshToken, second.RefreshToken);
        Assert.NotEqual(first.AccessToken, second.AccessToken);
        Assert.Equal(account.AccountId, new Guid((await WhoAmI(second.AccessToken)).AccountId.ToByteArray(), true));
        var third = await RefreshAsync(second.RefreshToken, device);

        // Replaying the first token (well after the grace window) means someone else has it: everything in the
        // session stops working, including the newest tokens and the access token.
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => RefreshAsync(first.RefreshToken, device)));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => RefreshAsync(third.RefreshToken, device)));
        Assert.Equal(StatusCode.Unauthenticated, await WhoAmIStatus(third.AccessToken));
        Assert.Equal(1L, await Count("SELECT count(*) FROM audit_log WHERE event = 5"));
        Assert.Equal(0L, await Count("SELECT count(*) FROM sessions WHERE revoked_at IS NULL"));
    }

    [Fact]
    public async Task A_retry_after_a_lost_response_is_allowed_once_within_the_grace_window()
    {
        var account = await RegisterAsync("retry@example.com");
        var device = NewDevice();
        var first = (await LoginAsync(account, device)).Session;
        var lost = await RefreshAsync(first.RefreshToken, device); // the app never received this
        _time.Advance(TimeSpan.FromSeconds(10));
        var retried = await RefreshAsync(first.RefreshToken, device);

        Assert.Equal(StatusCode.Unauthenticated, await Status(() => RefreshAsync(lost.RefreshToken, device))); // superseded
        var next = await RefreshAsync(retried.RefreshToken, device);
        Assert.NotNull(await WhoAmI(next.AccessToken));
        Assert.Equal(0L, await Count("SELECT count(*) FROM audit_log WHERE event = 5"));
    }

    [Fact]
    public async Task The_grace_window_does_not_cover_a_token_whose_successor_was_used()
    {
        var account = await RegisterAsync("grace@example.com");
        var device = NewDevice();
        var first = (await LoginAsync(account, device)).Session;
        var second = await RefreshAsync(first.RefreshToken, device);
        _ = await RefreshAsync(second.RefreshToken, device); // the successor was used, so a replay of `first` is not a retry
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => RefreshAsync(first.RefreshToken, device)));
        Assert.Equal(1L, await Count("SELECT count(*) FROM audit_log WHERE event = 5"));
    }

    [Fact]
    public async Task A_stolen_refresh_token_is_useless_without_the_device_key_and_cannot_sign_the_user_out()
    {
        var account = await RegisterAsync("stolen@example.com");
        var device = NewDevice();
        var attacker = NewDevice();
        var session = (await LoginAsync(account, device)).Session;

        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Client.RefreshAsync(RefreshRequest(session.RefreshToken, device, signer: attacker.Keys.Signing), cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => RefreshAsync(session.RefreshToken, attacker))); // claiming its own device
        var unsigned = RefreshRequest(session.RefreshToken, device);
        unsigned.ProofSignature = ByteString.Empty;
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Client.RefreshAsync(unsigned, cancellationToken: Ct).ResponseAsync));

        // None of that tripped reuse detection: the real device carries on.
        Assert.NotNull(await RefreshAsync(session.RefreshToken, device));
        Assert.Equal(0L, await Count("SELECT count(*) FROM audit_log WHERE event = 5"));
    }

    [Fact]
    public async Task Sessions_expire_when_idle_and_proofs_expire_quickly()
    {
        var account = await RegisterAsync("idle@example.com");
        var device = NewDevice();
        var session = (await LoginAsync(account, device)).Session;

        var stale = RefreshRequest(session.RefreshToken, device, proofTime: Now - 600); // a captured proof, replayed later
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Client.RefreshAsync(stale, cancellationToken: Ct).ResponseAsync));

        _time.Advance(TimeSpan.FromDays(31));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => RefreshAsync(session.RefreshToken, device)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("dsx_rt_")]
    [InlineData("dsx_rt_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("not-a-token")]
    public async Task Unknown_refresh_tokens_are_refused(string token)
    {
        var device = NewDevice();
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => RefreshAsync(token, device)));
    }

    // ---- Sign-out and access tokens ----

    [Fact]
    public async Task Logout_ends_only_this_devices_session_immediately()
    {
        var account = await RegisterAsync("logout@example.com");
        var laptop = NewDevice();
        var desktop = NewDevice();
        var a = (await LoginAsync(account, laptop)).Session;
        var b = (await LoginAsync(account, desktop)).Session;

        await Client.LogoutAsync(new LogoutRequest(), new Metadata { { "authorization", "Bearer " + a.AccessToken } }, cancellationToken: Ct);
        Assert.Equal(StatusCode.Unauthenticated, await WhoAmIStatus(a.AccessToken)); // not 15 minutes later: now
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => RefreshAsync(a.RefreshToken, laptop)));
        Assert.NotNull(await WhoAmI(b.AccessToken));
        Assert.NotNull(await RefreshAsync(b.RefreshToken, desktop));
        Assert.Equal(1L, await Count("SELECT count(*) FROM audit_log WHERE event = 6"));
    }

    [Fact]
    public async Task Protected_calls_need_a_valid_current_access_token()
    {
        var account = await RegisterAsync("tokens@example.com");
        var session = (await LoginAsync(account, NewDevice())).Session;
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Client.GetAccountAsync(new GetAccountRequest(), cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Client.GetAccountAsync(new GetAccountRequest(), new Metadata { { "authorization", "Basic " + session.AccessToken } }, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.Unauthenticated, await WhoAmIStatus(session.RefreshToken));

        _time.Advance(TimeSpan.FromMinutes(16));
        Assert.Equal(StatusCode.Unauthenticated, await WhoAmIStatus(session.AccessToken));
    }

    public static TheoryData<string> ForgedTokens() =>
        ["alg-none", "alg-hs256", "extra-header", "other-key-same-kid", "unknown-kid", "payload-edited", "audience", "issuer", "from-the-future", "too-long-lived", "bad-uuid", "truncated", "padding"];

    [Theory]
    [MemberData(nameof(ForgedTokens))]
    public async Task Forged_or_altered_access_tokens_are_refused(string forgery)
    {
        var account = await RegisterAsync("forge@example.com");
        var session = (await LoginAsync(account, NewDevice())).Session;
        var parts = session.AccessToken.Split('.');
        var header = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(Decode(parts[0]))!;
        var claims = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(Decode(parts[1]))!;
        using var forger = Ed25519KeyPair.Generate();
        var now = Now;

        string Sign(object h, object c, Ed25519KeyPair key)
        {
            var input = Base64Url.Encode(JsonSerializer.SerializeToUtf8Bytes(h)) + "." + Base64Url.Encode(JsonSerializer.SerializeToUtf8Bytes(c));
            return input + "." + Base64Url.Encode(key.Sign(Encoding.ASCII.GetBytes(input)));
        }

        Dictionary<string, object> C(string key, object value)
        {
            var d = claims.ToDictionary(kv => kv.Key, kv => (object)kv.Value);
            d[key] = value;
            return d;
        }

        var token = forgery switch
        {
            "alg-none" => Base64Url.Encode(Encoding.UTF8.GetBytes("""{"alg":"none","typ":"at+jwt","kid":"x"}""")) + "." + parts[1] + ".",
            "alg-hs256" => Sign(new { alg = "HS256", typ = "at+jwt", kid = header["kid"].GetString() }, claims, forger),
            "extra-header" => Sign(new { alg = "EdDSA", typ = "at+jwt", kid = header["kid"].GetString(), jku = "https://evil.example" }, claims, forger),
            "other-key-same-kid" => Sign(header, claims, forger),
            "unknown-kid" => Sign(new { alg = "EdDSA", typ = "at+jwt", kid = "0000000000000000" }, claims, forger),
            "payload-edited" => parts[0] + "." + Base64Url.Encode(JsonSerializer.SerializeToUtf8Bytes(C("sub", Guid.NewGuid().ToString("D")))) + "." + parts[2],
            "audience" => Sign(header, C("aud", "someone-else"), forger),
            "issuer" => Sign(header, C("iss", "evil"), forger),
            "from-the-future" => Sign(header, C("iat", now + 3600), forger),
            "too-long-lived" => Sign(header, C("exp", now + 86400), forger),
            "bad-uuid" => Sign(header, C("did", "not-a-uuid"), forger),
            "truncated" => session.AccessToken[..^5],
            "padding" => session.AccessToken + "=",
            _ => throw new ArgumentOutOfRangeException(nameof(forgery)),
        };
        Assert.Equal(StatusCode.Unauthenticated, await WhoAmIStatus(token));
        Assert.Null(await _factory.Services.GetRequiredService<AccessTokens>().ValidateAsync(token, Ct));
        Assert.NotNull(await WhoAmI(session.AccessToken)); // the genuine token still works
    }

    [Fact]
    public async Task Tokens_signed_with_a_genuine_key_are_also_refused_when_the_claims_are_wrong()
    {
        // The same checks as above, but signed with the real key, so only the claim checks stand in the way.
        var tokens = _factory.Services.GetRequiredService<AccessTokens>();
        var keys = _factory.Services.GetRequiredService<TokenSigningKeys>();
        var account = await RegisterAsync("claims@example.com");
        var session = (await LoginAsync(account, NewDevice())).Session;
        var parts = session.AccessToken.Split('.');
        var claims = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(Decode(parts[1]))!;
        var (kid, key) = await keys.ActiveAsync(Ct);

        string Signed(string name, object value)
        {
            var c = claims.ToDictionary(kv => kv.Key, kv => (object)kv.Value);
            c[name] = value;
            var input = parts[0] + "." + Base64Url.Encode(JsonSerializer.SerializeToUtf8Bytes(c));
            return input + "." + Base64Url.Encode(key.Sign(Encoding.ASCII.GetBytes(input)));
        }

        Assert.NotNull(await tokens.ValidateAsync(Signed("jti", "anything"), Ct)); // sanity: re-signing works
        foreach (var bad in new[] { Signed("aud", "x"), Signed("iss", "x"), Signed("exp", Now - 60), Signed("iat", Now + 3600), Signed("exp", Now + 86400), Signed("sub", "x") })
        {
            Assert.Null(await tokens.ValidateAsync(bad, Ct));
        }

        // Header checks, likewise signed with the real key: only the exact header shape is accepted.
        string WithHeader(string json)
        {
            var input = Base64Url.Encode(Encoding.UTF8.GetBytes(json)) + "." + parts[1];
            return input + "." + Base64Url.Encode(key.Sign(Encoding.ASCII.GetBytes(input)));
        }

        Assert.NotNull(await tokens.ValidateAsync(WithHeader($$"""{"alg":"EdDSA","typ":"at+jwt","kid":"{{kid}}"}"""), Ct)); // sanity
        foreach (var header in new[]
        {
            $$"""{"alg":"HS256","typ":"at+jwt","kid":"{{kid}}"}""",
            $$"""{"alg":"none","typ":"at+jwt","kid":"{{kid}}"}""",
            $$"""{"alg":"EdDSA","typ":"JWT","kid":"{{kid}}"}""",
            $$"""{"alg":"EdDSA","typ":"at+jwt","kid":"{{kid}}","crit":["x"]}""",
            $$"""{"alg":"EdDSA","typ":"at+jwt"}""",
            $$"""["EdDSA","at+jwt","{{kid}}"]""",
        })
        {
            Assert.Null(await tokens.ValidateAsync(WithHeader(header), Ct));
        }

        Assert.Contains(kid, Encoding.UTF8.GetString(Decode(parts[0])), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rotating_the_signing_key_keeps_tokens_valid_on_every_instance()
    {
        var account = await RegisterAsync("rotation@example.com");
        var device = NewDevice();
        _time.Advance(TimeSpan.FromMinutes(2)); // the install's first key is now well established
        var before = (await LoginAsync(account, device)).Session;
        string Kid(string token) => Encoding.UTF8.GetString(Decode(token.Split('.')[0]));

        // A second instance loads the key list now; then the first instance publishes a new key.
        await using var other = Factory();
        using var otherChannel = Channel(other);
        var otherClient = new AccountService.AccountServiceClient(otherChannel);
        Task<GetAccountResponse> OtherWhoAmI(string t) => otherClient.GetAccountAsync(new GetAccountRequest(), new Metadata { { "authorization", "Bearer " + t } }, cancellationToken: Ct).ResponseAsync;
        Assert.NotNull(await OtherWhoAmI(before.AccessToken));
        var newKid = await _factory.Services.GetRequiredService<TokenSigningKeys>().RotateAsync(Ct);

        // Published, not yet signing: tokens issued straight away still use the old key.
        var soon = await RefreshAsync(before.RefreshToken, device);
        Assert.DoesNotContain(newKid, Kid(soon.AccessToken), StringComparison.Ordinal);

        // After the activation delay the new key signs, and the other instance (which has reloaded) accepts it.
        _time.Advance(TokenSigningKeys.ActivationDelay + TimeSpan.FromSeconds(1));
        var after = await RefreshAsync(soon.RefreshToken, device);
        Assert.Contains(newKid, Kid(after.AccessToken), StringComparison.Ordinal);
        Assert.NotNull(await OtherWhoAmI(after.AccessToken));
        Assert.NotNull(await WhoAmI(soon.AccessToken)); // tokens from the old key still verify
        Assert.Equal(2L, await Count("SELECT count(*) FROM server_secrets WHERE purpose LIKE 'token-signing-key:%'"));
    }

    [Fact]
    public async Task Concurrent_first_starts_agree_on_keys()
    {
        // Several instances starting at once on a fresh database: whatever keys they create, each accepts the others' tokens.
        var factories = Enumerable.Range(0, 4).Select(_ => Factory()).ToList();
        try
        {
            var keys = factories.Select(f => f.Services.GetRequiredService<TokenSigningKeys>()).ToList();
            await Task.WhenAll(keys.Select(k => k.ActiveAsync(Ct)));
            var account = await RegisterAsync("race@example.com");
            var device = NewDevice();
            var session = (await LoginAsync(account, device)).Session;
            var tokens = await Task.WhenAll(factories.Select(f => f.Services.GetRequiredService<AccessTokens>().IssueAsync(account.AccountId, device.Id, Guid.NewGuid(), Ct)));
            foreach (var f in factories)
            {
                foreach (var (t, _) in tokens)
                {
                    Assert.NotNull(await f.Services.GetRequiredService<AccessTokens>().ValidateAsync(t, Ct));
                }
            }

            Assert.NotNull(session);
            Assert.Equal(1L, await Count("SELECT count(*) FROM server_secrets WHERE purpose LIKE 'token-signing-key:%'"));
        }
        finally
        {
            foreach (var f in factories)
            {
                await f.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task Nothing_secret_or_identifying_reaches_the_logs()
    {
        var account = await RegisterAsync("quiet@example.com");
        var device = NewDevice();
        var login = await LoginAsync(account, device);
        var refreshed = await RefreshAsync(login.Session.RefreshToken, device);
        _ = await WhoAmI(refreshed.AccessToken);
        _ = await Status(() => WhoAmI(login.Session.RefreshToken)); // a failed authentication is logged too
        _ = await Status(() => Client.LoginAsync(LoginRequest(account, device, authKey: new byte[32]), cancellationToken: Ct).ResponseAsync);

        var records = _factory.Services.GetFakeLogCollector().GetSnapshot();
        Assert.Contains(records, r => r.Category == "Microsoft.AspNetCore.Hosting.Diagnostics");
        Assert.Contains(records, r => r.Category != null && r.Category.Contains(nameof(AccessTokenAuthenticationHandler), StringComparison.Ordinal)); // auth failures were logged
        var auth = account.Keys.PasswordKeys.AuthKey.Span.ToArray();
        LogLeakDetector.AssertNoLeaks(records,
        [
            login.Session.AccessToken, login.Session.RefreshToken, refreshed.AccessToken, refreshed.RefreshToken,
            login.Session.AccessToken.Split('.')[2], login.Session.RefreshToken[SignIn.RefreshTokenPrefix.Length..],
            "quiet@example.com", Convert.ToBase64String(auth), Convert.ToHexString(auth), Convert.ToHexStringLower(auth),
        ]);
    }

    private static byte[] Decode(string part) => Base64Url.TryDecode(part, out var b) ? b : throw new FormatException();
}

/// <summary>
/// Test-only: sets the connection's remote address from an <c>x-test-client-ip</c> header, standing in for the network
/// (TestServer has no real connections). Runs before the app's own middleware, so forwarded-header handling sees it.
/// </summary>
internal sealed class TestClientAddress : Microsoft.AspNetCore.Hosting.IStartupFilter
{
    public Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> Configure(Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> next) => app =>
    {
        app.Use(inner => async context =>
        {
            if (System.Net.IPAddress.TryParse(context.Request.Headers["x-test-client-ip"], out var ip))
            {
                context.Connection.RemoteIpAddress = ip;
            }

            await inner(context).ConfigureAwait(false);
        });
        next(app);
    };
}
