using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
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
using MimeKit;
using Npgsql;

namespace DataSynx.Api.Tests;

/// <summary>Registration and email verification end to end: real client keys, real gRPC, real SMTP, real PostgreSQL.</summary>
public sealed class RegistrationTests : IAsyncLifetime
{
    private readonly SmtpSink _smtp = new();
    private readonly ManualTime _time = new();
    private PostgresTestDatabase _db = null!;
    private WebApplicationFactory<Program> _factory = null!;
    private GrpcChannel _channel = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private AccountService.AccountServiceClient Client => new(_channel);

    public async ValueTask InitializeAsync()
    {
        _db = await PostgresTestDatabase.CreateAsync();
        _factory = Factory(open: true);
        _channel = GrpcChannel.ForAddress(_factory.Server.BaseAddress, new GrpcChannelOptions { HttpHandler = _factory.Server.CreateHandler() });
    }

    public async ValueTask DisposeAsync()
    {
        _channel.Dispose();
        await _factory.DisposeAsync();
        await _db.DisposeAsync();
        await _smtp.DisposeAsync();
    }

    private WebApplicationFactory<Program> Factory(bool open) => new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
    {
        ApiTestHost.Configure(web, _db, _smtp.Port);
        web.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Registration:Open"] = open ? "true" : "false",
            ["Web:Origins:0"] = "https://web.example.com",
            ["Email:DispatchInProcess"] = "true",
            ["Email:Dispatch:PollInterval"] = "00:00:00.100",
            ["Logging:LogLevel:Default"] = "Trace",
            ["Logging:LogLevel:Microsoft.AspNetCore"] = "Trace",
        }));
        web.ConfigureTestServices(s => s.AddSingleton<TimeProvider>(_time));
        web.ConfigureLogging(l =>
        {
            l.SetMinimumLevel(LogLevel.Trace);
            l.AddFilter(_ => true);
            l.AddFakeLogging();
        });
    });

    /// <summary>What a real client does: create keys locally, then send only the material the server may hold.</summary>
    internal static (RegisterRequest Request, NewAccount Account) NewRegistration(string email, Action<RegisterRequest>? tamper = null)
    {
        var accountId = Guid.CreateVersion7();
        var account = AccountKeys.Create(accountId, "correct horse battery staple", Argon2idParameters.Minimum);
        var m = account.Material;
        var normalized = EmailAddresses.Normalize(email)!;
        var request = new RegisterRequest
        {
            AccountId = Id(accountId),
            Email = email,
            Kdf = new KdfParameters { Algorithm = 1, MemoryKib = (uint)m.KdfMemoryKiB, Iterations = (uint)m.KdfIterations, Salt = ByteString.CopyFrom(m.KdfSalt) },
            AuthKey = ByteString.CopyFrom(account.PasswordKeys.AuthKey.Span),
            WrappedAmkPassword = ByteString.CopyFrom(m.WrappedAmkByPassword),
            WrappedAmkRecovery = ByteString.CopyFrom(m.WrappedAmkByRecovery),
            IdentityX25519Public = ByteString.CopyFrom(m.IdentityAgreementPublicKey),
            IdentityEd25519Public = ByteString.CopyFrom(m.IdentitySigningPublicKey),
            WrappedIdentityX25519 = ByteString.CopyFrom(m.WrappedIdentityAgreementKey),
            WrappedIdentityEd25519 = ByteString.CopyFrom(m.WrappedIdentitySigningKey),
            RootFolderId = Id(m.RootFolderId),
            RootFolderGeneration = m.RootFolderGeneration,
            WrappedRootFolderKey = ByteString.CopyFrom(m.WrappedRootFolderKey),
            RegistrationSignature = ByteString.CopyFrom(RegistrationProof.Sign(account.Keys.IdentitySigning, accountId, normalized, m.IdentityAgreementPublicKey, m.RootFolderId)),
        };
        tamper?.Invoke(request);
        return (request, account);
    }

    private static ByteString Id(Guid g)
    {
        var b = new byte[16];
        Assert.True(g.TryWriteBytes(b, bigEndian: true, out _));
        return ByteString.CopyFrom(b);
    }

    internal static string Token(string raw)
    {
        var message = MimeMessage.Load(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(raw)));
        var m = Regex.Match(message.TextBody ?? string.Empty, @"https://datasynx\.test/verify-email#([A-Za-z0-9_-]{43})");
        Assert.True(m.Success, "verification link not found");
        return m.Groups[1].Value;
    }

    private async Task<T?> Scalar<T>(string sql, params (string, object)[] p)
    {
        await using var cmd = _db.DataSource.CreateCommand(sql);
        foreach (var (k, v) in p)
        {
            cmd.Parameters.AddWithValue(k, v);
        }

        var r = await cmd.ExecuteScalarAsync(Ct);
        return r is DBNull or null ? default : (T)r;
    }

    private async Task<HttpResponseMessage> PostToken(string token)
    {
        using var http = _factory.CreateClient();
        return await http.PostAsJsonAsync("/api/verify-email", new { token }, Ct);
    }

    // ---- Happy path ----

    [Fact]
    public async Task Register_verify_and_unlock_uploads_end_to_end()
    {
        var (request, account) = NewRegistration("  Jon.Farina@Example.COM ");
        using var _ = account.Keys;
        await Client.RegisterAsync(request, cancellationToken: Ct);
        var accountId = new Guid(request.AccountId.ToByteArray(), bigEndian: true);

        // Stored: normalised email, the peppered verifier (not the AuthKey), wrapped keys exactly as sent, public keys.
        Assert.Equal("jon.farina@example.com", await Scalar<string>("SELECT email_normalized FROM accounts WHERE id = @a", ("a", accountId)));
        var verifier = (await Scalar<byte[]>("SELECT auth_verifier FROM accounts WHERE id = @a", ("a", accountId)))!;
        Assert.Equal(await _factory.Services.GetRequiredService<AuthPepper>().VerifierAsync(request.AuthKey.ToByteArray(), Ct), verifier);
        Assert.NotEqual(request.AuthKey.ToByteArray(), verifier);
        Assert.Equal(request.WrappedAmkPassword.ToByteArray(), await Scalar<byte[]>("SELECT wrapped_amk_password FROM accounts WHERE id = @a", ("a", accountId)));
        Assert.Equal(request.IdentityEd25519Public.ToByteArray(), await Scalar<byte[]>("SELECT ed25519_pub FROM identity_key_history WHERE account_id = @a", ("a", accountId)));
        Assert.Null(await Scalar<DateTime?>("SELECT email_verified_at FROM accounts WHERE id = @a", ("a", accountId)));
        var registration = _factory.Services.GetRequiredService<Registration>();
        Assert.False(await registration.MayUploadAsync(accountId, Ct)); // uploads stay blocked until verified

        // The email arrives over SMTP; the link carries the token in its fragment.
        var mail = Assert.Single(await _smtp.WaitForAsync(1));
        Assert.Equal(["jon.farina@example.com"], mail.Recipients);
        var token = Token(mail.Raw);

        // The link's page is on the web host (F-7.5), which posts the token here cross-origin: its origin may, others can't.
        using (var page = await _factory.CreateClient().GetAsync(new Uri("/verify-email", UriKind.Relative), Ct))
        {
            Assert.Equal(HttpStatusCode.NotFound, page.StatusCode);
        }

        foreach (var (origin, allowed) in new[] { ("https://web.example.com", true), ("https://evil.example.net", false) })
        {
            using var preflight = new HttpRequestMessage(HttpMethod.Options, new Uri("/api/verify-email", UriKind.Relative));
            preflight.Headers.Add("Origin", origin);
            preflight.Headers.Add("Access-Control-Request-Method", "POST");
            preflight.Headers.Add("Access-Control-Request-Headers", "content-type");
            using var answer = await _factory.CreateClient().SendAsync(preflight, Ct);
            Assert.Equal(allowed, answer.Headers.TryGetValues("Access-Control-Allow-Origin", out var granted) && granted.Single() == origin);
        }

        using (var ok = await PostToken(token))
        {
            Assert.Equal(HttpStatusCode.NoContent, ok.StatusCode);
        }

        Assert.NotNull(await Scalar<DateTime?>("SELECT email_verified_at FROM accounts WHERE id = @a", ("a", accountId)));
        Assert.True(await registration.MayUploadAsync(accountId, Ct));

        // Single use; and the sent email's body (which held the link) is wiped from the outbox.
        using (var again = await PostToken(token))
        {
            Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
        }

        Assert.Equal(0L, await Scalar<long>("SELECT count(*) FROM email_outbox WHERE text_body IS NOT NULL OR html_body IS NOT NULL"));
        Assert.Equal(2L, await Scalar<long>("SELECT count(*) FROM audit_log WHERE account_id = @a", ("a", accountId)));
    }

    [Fact]
    public async Task Nothing_secret_or_identifying_reaches_the_logs()
    {
        var (request, account) = NewRegistration("leak-check@example.com");
        using var _ = account.Keys;
        await Client.RegisterAsync(request, cancellationToken: Ct);
        var token = Token((await _smtp.WaitForAsync(1))[0].Raw);
        using (await PostToken(token))
        {
        }

        var records = _factory.Services.GetFakeLogCollector().GetSnapshot();
        Assert.Contains(records, r => r.Category == "Microsoft.AspNetCore.Hosting.Diagnostics"); // request logging was on
        var auth = request.AuthKey.ToByteArray();
        LogLeakDetector.AssertNoLeaks(records, [token, "leak-check@example.com", Convert.ToBase64String(auth), Convert.ToHexString(auth), Convert.ToHexStringLower(auth)]);
    }

    // ---- No enumeration ----

    [Fact]
    public async Task Registering_a_taken_address_looks_the_same_and_notifies_the_owner()
    {
        var (first, a1) = NewRegistration("owner@example.com");
        var (second, a2) = NewRegistration("OWNER@example.com");
        using var k1 = a1.Keys;
        using var k2 = a2.Keys;
        await Client.RegisterAsync(first, cancellationToken: Ct);
        await Client.RegisterAsync(second, cancellationToken: Ct); // same response: no error

        Assert.Equal(1L, await Scalar<long>("SELECT count(*) FROM accounts"));
        var mails = await _smtp.WaitForAsync(2);
        Assert.All(mails, m => Assert.Equal(["owner@example.com"], m.Recipients));
        Assert.Single(mails, m => m.Raw.Contains("already has one", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Concurrent_registrations_create_one_pepper_and_one_account_per_address()
    {
        var regs = Enumerable.Range(0, 6).Select(i => NewRegistration(i < 3 ? "race@example.com" : $"user{i}@example.com")).ToList();
        try
        {
            await Task.WhenAll(regs.Select(r => Client.RegisterAsync(r.Request, cancellationToken: Ct).ResponseAsync));
            Assert.Equal(1L, await Scalar<long>("SELECT count(*) FROM server_secrets"));
            Assert.Equal(4L, await Scalar<long>("SELECT count(*) FROM accounts"));
        }
        finally
        {
            foreach (var r in regs)
            {
                r.Account.Keys.Dispose();
            }
        }
    }

    // ---- Refusals ----

    public static TheoryData<string> Tampering() =>
    [
        "signature-for-another-email", "signature-from-another-key", "kdf-below-floor", "kdf-algorithm", "short-auth-key", "short-salt",
        "short-public-key", "empty-account-id", "same-ids", "bad-email", "tiny-wrapped-key", "huge-wrapped-key", "generation-too-big", "no-kdf",
    ];

    [Theory]
    [MemberData(nameof(Tampering))]
    public async Task Malformed_or_unproven_registrations_are_refused(string tamper)
    {
        var (request, account) = NewRegistration("tamper@example.com", r =>
        {
            switch (tamper)
            {
                case "signature-for-another-email": r.Email = "someone-else@example.com"; break;
                case "signature-from-another-key":
                    using (var other = Ed25519KeyPair.Generate())
                    {
                        r.RegistrationSignature = ByteString.CopyFrom(other.Sign([1, 2, 3]));
                    }

                    break;
                case "kdf-below-floor": r.Kdf!.MemoryKib = 32 * 1024; break;
                case "kdf-algorithm": r.Kdf!.Algorithm = 2; break;
                case "short-auth-key": r.AuthKey = ByteString.CopyFrom(new byte[31]); break;
                case "short-salt": r.Kdf!.Salt = ByteString.CopyFrom(new byte[8]); break;
                case "short-public-key": r.IdentityX25519Public = ByteString.CopyFrom(new byte[31]); break;
                case "empty-account-id": r.AccountId = ByteString.CopyFrom(new byte[16]); break;
                case "same-ids": r.RootFolderId = r.AccountId; break;
                case "bad-email": r.Email = "not-an-email"; break;
                case "tiny-wrapped-key": r.WrappedAmkPassword = ByteString.CopyFrom(new byte[8]); break;
                case "huge-wrapped-key": r.WrappedRootFolderKey = ByteString.CopyFrom(new byte[513]); break;
                case "generation-too-big": r.RootFolderGeneration = 256; break;
                case "no-kdf": r.Kdf = null; break;
            }
        });
        using var _ = account.Keys;
        var e = await Assert.ThrowsAsync<RpcException>(() => Client.RegisterAsync(request, cancellationToken: Ct).ResponseAsync);
        Assert.Equal(StatusCode.InvalidArgument, e.StatusCode);
        Assert.Equal(0L, await Scalar<long>("SELECT count(*) FROM accounts"));
    }

    [Fact]
    public async Task Closed_sign_up_is_refused()
    {
        await using var closed = Factory(open: false);
        using var channel = GrpcChannel.ForAddress(closed.Server.BaseAddress, new GrpcChannelOptions { HttpHandler = closed.Server.CreateHandler() });
        var (request, account) = NewRegistration("closed@example.com");
        using var _ = account.Keys;
        var e = await Assert.ThrowsAsync<RpcException>(() => new AccountService.AccountServiceClient(channel).RegisterAsync(request, cancellationToken: Ct).ResponseAsync);
        Assert.Equal(StatusCode.PermissionDenied, e.StatusCode);
    }

    [Fact]
    public async Task A_reused_client_id_is_refused_without_revealing_anything_else()
    {
        var (first, a1) = NewRegistration("first@example.com");
        var (second, a2) = NewRegistration("second@example.com");
        using var k1 = a1.Keys;
        using var k2 = a2.Keys;
        await Client.RegisterAsync(first, cancellationToken: Ct);
        second.AccountId = first.AccountId; // signature now covers the wrong ID too, so re-sign as the second client would
        second.RegistrationSignature = ByteString.CopyFrom(RegistrationProof.Sign(a2.Keys.IdentitySigning, new Guid(first.AccountId.ToByteArray(), true), "second@example.com", second.IdentityX25519Public.ToByteArray(), new Guid(second.RootFolderId.ToByteArray(), true)));
        var e = await Assert.ThrowsAsync<RpcException>(() => Client.RegisterAsync(second, cancellationToken: Ct).ResponseAsync);
        Assert.Equal(StatusCode.AlreadyExists, e.StatusCode);
    }

    // ---- Tokens ----

    [Fact]
    public async Task Links_expire()
    {
        var (request, account) = NewRegistration("expiry@example.com");
        using var _ = account.Keys;
        await Client.RegisterAsync(request, cancellationToken: Ct);
        var token = Token((await _smtp.WaitForAsync(1))[0].Raw);
        _time.Advance(TimeSpan.FromHours(49));
        using var r = await PostToken(token);
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB")] // non-canonical base64url
    public async Task Unknown_or_malformed_tokens_are_refused_the_same_way(string token)
    {
        var e = await Assert.ThrowsAsync<RpcException>(() => Client.VerifyEmailAsync(new VerifyEmailRequest { Token = token }, cancellationToken: Ct).ResponseAsync);
        Assert.Equal(StatusCode.InvalidArgument, e.StatusCode);
        using var r = await PostToken(token);
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact]
    public async Task Resend_is_throttled_and_silent_for_unknown_or_verified_addresses()
    {
        var (request, account) = NewRegistration("resend@example.com");
        using var _ = account.Keys;
        await Client.RegisterAsync(request, cancellationToken: Ct);
        await _smtp.WaitForAsync(1);

        await Client.ResendVerificationAsync(new ResendVerificationRequest { Email = "resend@example.com" }, cancellationToken: Ct); // too soon: throttled
        await Client.ResendVerificationAsync(new ResendVerificationRequest { Email = "nobody@example.com" }, cancellationToken: Ct); // unknown: silent
        await Task.Delay(500, Ct);
        Assert.Single(_smtp.Messages);

        _time.Advance(TimeSpan.FromMinutes(2));
        await Client.ResendVerificationAsync(new ResendVerificationRequest { Email = "RESEND@example.com" }, cancellationToken: Ct);
        var token = Token((await _smtp.WaitForAsync(2))[1].Raw);
        using (await PostToken(token))
        {
        }

        _time.Advance(TimeSpan.FromMinutes(2));
        await Client.ResendVerificationAsync(new ResendVerificationRequest { Email = "resend@example.com" }, cancellationToken: Ct); // verified: silent
        await Task.Delay(500, Ct);
        Assert.Equal(2, _smtp.Messages.Count);
    }
}
