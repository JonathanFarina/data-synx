using DataSynx.Data;
using DataSynx.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace DataSynx.Mail.Tests;

/// <summary>The outbox dispatcher against real PostgreSQL and a real (in-process) SMTP server.</summary>
public sealed class EmailDispatcherTests : IAsyncLifetime
{
    private readonly SmtpSink _smtp = new();
    private readonly ManualTime _time = new();
    private PostgresTestDatabase _db = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _db = await PostgresTestDatabase.CreateAsync();
        await new MigrationRunner(_db.DataSource, NullLogger<MigrationRunner>.Instance).MigrateAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _db.DisposeAsync();
        await _smtp.DisposeAsync();
    }

    private EmailDispatcher Dispatcher(int? port = null, int maxAttempts = 8, int batch = 20, TimeSpan? sendDelay = null) => new(
        _db.DataSource,
        new SlowSender(new SmtpEmailSender(new SmtpOptions { Host = "127.0.0.1", Port = port ?? _smtp.Port, Security = SmtpSecurity.None, From = "DataSynx <no-reply@datasynx.test>", Timeout = TimeSpan.FromSeconds(5) }), sendDelay ?? TimeSpan.Zero),
        new EmailDispatchOptions { MaxAttempts = maxAttempts, BatchSize = batch, InitialRetryDelay = TimeSpan.FromSeconds(30) },
        _time,
        NullLogger<EmailDispatcher>.Instance);

    private async Task Enqueue(params string[] subjects)
    {
        await using var c = await _db.DataSource.OpenConnectionAsync(Ct);
        await using var tx = await c.BeginTransactionAsync(Ct);
        foreach (var s in subjects)
        {
            await EmailOutbox.EnqueueAsync(c, tx, EmailKind.VerifyEmail, new EmailMessage("someone@example.com", s, $"body of {s}", $"<p>body of {s}</p>"), Ct);
        }

        await tx.CommitAsync(Ct);
    }

    private async Task<(int Attempts, bool Sent, bool Failed, bool HasBody, DateTime Next, string? Error)> Row(string subject)
    {
        await using var cmd = _db.DataSource.CreateCommand("SELECT attempts, sent_at IS NOT NULL, failed_at IS NOT NULL, text_body IS NOT NULL OR html_body IS NOT NULL, next_attempt_at, last_error FROM email_outbox WHERE subject = @s");
        cmd.Parameters.AddWithValue("s", subject);
        await using var r = await cmd.ExecuteReaderAsync(Ct);
        Assert.True(await r.ReadAsync(Ct));
        return (r.GetInt32(0), r.GetBoolean(1), r.GetBoolean(2), r.GetBoolean(3), r.GetDateTime(4), r.IsDBNull(5) ? null : r.GetString(5));
    }

    [Fact]
    public async Task Sends_due_email_and_wipes_the_body()
    {
        await Enqueue("hello");
        Assert.Equal(1, await Dispatcher().DispatchDueAsync(Ct));
        var mail = Assert.Single(_smtp.Messages);
        Assert.Equal(["someone@example.com"], mail.Recipients);
        Assert.Contains("Subject: hello", mail.Raw, StringComparison.Ordinal);
        Assert.Contains("body of hello", mail.Raw, StringComparison.Ordinal);
        var row = await Row("hello");
        Assert.True(row.Sent);
        Assert.False(row.HasBody);
        Assert.Equal(0, await Dispatcher().DispatchDueAsync(Ct)); // nothing is sent twice
    }

    [Fact]
    public async Task Temporary_failures_back_off_exponentially_then_succeed()
    {
        await Enqueue("retry");
        var start = _time.GetUtcNow();
        _smtp.FailNext(451, 451);

        Assert.Equal(0, await Dispatcher().DispatchDueAsync(Ct));
        var row = await Row("retry");
        Assert.Equal((1, false, false, true), (row.Attempts, row.Sent, row.Failed, row.HasBody));
        Assert.InRange(row.Next - start.UtcDateTime, TimeSpan.FromSeconds(29), TimeSpan.FromSeconds(31));
        Assert.Equal(0, await Dispatcher().DispatchDueAsync(Ct)); // not due yet

        _time.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(0, await Dispatcher().DispatchDueAsync(Ct));
        row = await Row("retry");
        Assert.Equal(2, row.Attempts);
        Assert.InRange(row.Next - _time.GetUtcNow().UtcDateTime, TimeSpan.FromSeconds(59), TimeSpan.FromSeconds(61)); // doubled

        _time.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(1, await Dispatcher().DispatchDueAsync(Ct));
        row = await Row("retry");
        Assert.Equal((3, true, false), (row.Attempts, row.Sent, row.HasBody));
        Assert.Null(row.Error);
        Assert.Single(_smtp.Messages);
    }

    [Fact]
    public async Task An_unreachable_relay_is_temporary()
    {
        await Enqueue("down");
        Assert.Equal(0, await Dispatcher(port: 1).DispatchDueAsync(Ct));
        var row = await Row("down");
        Assert.Equal((1, false, false, true), (row.Attempts, row.Sent, row.Failed, row.HasBody));
    }

    [Fact]
    public async Task Permanent_failures_stop_and_wipe_the_body()
    {
        await Enqueue("bounce");
        _smtp.FailNext(550);
        Assert.Equal(0, await Dispatcher().DispatchDueAsync(Ct));
        var row = await Row("bounce");
        Assert.Equal((1, false, true, false), (row.Attempts, row.Sent, row.Failed, row.HasBody));
        Assert.NotNull(row.Error);
        Assert.DoesNotContain("body of", row.Error, StringComparison.Ordinal);

        _time.Advance(TimeSpan.FromDays(1));
        Assert.Equal(0, await Dispatcher().DispatchDueAsync(Ct));
        Assert.Empty(_smtp.Messages);
    }

    [Fact]
    public async Task Too_many_temporary_failures_give_up()
    {
        await Enqueue("flaky");
        _smtp.FailNext(451, 451, 451);
        for (var i = 0; i < 3; i++)
        {
            await Dispatcher(maxAttempts: 3).DispatchDueAsync(Ct);
            _time.Advance(TimeSpan.FromHours(2));
        }

        var row = await Row("flaky");
        Assert.Equal((3, false, true, false), (row.Attempts, row.Sent, row.Failed, row.HasBody));
    }

    [Fact]
    public async Task Backoff_is_capped_at_an_hour()
    {
        await Enqueue("capped");
        _smtp.FailNext(Enumerable.Repeat(451, 9).ToArray());
        for (var i = 0; i < 9; i++)
        {
            await Dispatcher(maxAttempts: 20).DispatchDueAsync(Ct);
            if (i < 8)
            {
                _time.Advance(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));
            }
        }

        var row = await Row("capped");
        Assert.Equal(9, row.Attempts);
        Assert.InRange(row.Next - _time.GetUtcNow().UtcDateTime, TimeSpan.FromMinutes(59), TimeSpan.FromMinutes(61));
    }

    [Fact]
    public async Task Concurrent_dispatchers_send_each_email_exactly_once()
    {
        var subjects = Enumerable.Range(0, 60).Select(i => $"bulk-{i:D2}").ToArray();
        await Enqueue(subjects);
        var sent = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() => Dispatcher(batch: 4, sendDelay: TimeSpan.FromMilliseconds(15)).DispatchDueAsync(Ct), Ct)));
        Assert.Equal(60, sent.Sum());
        var got = _smtp.Messages.Select(m => System.Text.RegularExpressions.Regex.Match(m.Raw, @"Subject: (bulk-\d\d)").Groups[1].Value).Order().ToArray();
        Assert.Equal(subjects, got);
    }
}

/// <summary>Holds each send open long enough that concurrent dispatchers are guaranteed to overlap.</summary>
internal sealed class SlowSender(IEmailSender inner, TimeSpan delay) : IEmailSender
{
    public async Task SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        await Task.Delay(delay, cancellationToken);
        await inner.SendAsync(message, cancellationToken);
    }
}

public sealed class SmtpOptionsTests
{
    private static SmtpOptions Resolve(params (string Key, string Value)[] settings)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings.ToDictionary(s => "Email:" + s.Key, s => (string?)s.Value)).Build();
        var services = new ServiceCollection().AddLogging();
        services.AddDataSynxMail(config.GetSection("Email"), runDispatcher: false);
        using var sp = services.BuildServiceProvider();
        return sp.GetRequiredService<IOptions<SmtpOptions>>().Value;
    }

    [Fact]
    public void A_valid_relay_binds() =>
        Assert.Equal("smtp.example.com", Resolve(("Smtp:Host", "smtp.example.com"), ("Smtp:From", "DataSynx <a@example.com>"), ("Smtp:Username", "u"), ("Smtp:Password", "p")).Host);

    [Theory]
    [InlineData("smtp.example.com", "None", "a@example.com", null, null, "local relay")]
    [InlineData("", "StartTls", "a@example.com", null, null, "Host")]
    [InlineData("smtp.example.com", "StartTls", "not an address", null, null, "From")]
    [InlineData("smtp.example.com", "StartTls", "a@example.com", "user", null, "together")]
    public void Unsafe_or_broken_settings_stop_start_up(string host, string security, string from, string? user, string? password, string expected)
    {
        var settings = new List<(string, string)> { ("Smtp:Host", host), ("Smtp:Security", security), ("Smtp:From", from) };
        if (user is not null)
        {
            settings.Add(("Smtp:Username", user));
        }

        if (password is not null)
        {
            settings.Add(("Smtp:Password", password));
        }

        var e = Assert.Throws<OptionsValidationException>(() => Resolve([.. settings]));
        Assert.Contains(expected, e.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("p4ss", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validation_errors_never_echo_the_password()
    {
        var e = Assert.Throws<OptionsValidationException>(() => Resolve(("Smtp:Host", ""), ("Smtp:From", "a@example.com"), ("Smtp:Password", "p4ss-canary")));
        Assert.DoesNotContain("p4ss-canary", e.Message, StringComparison.Ordinal);
    }
}
