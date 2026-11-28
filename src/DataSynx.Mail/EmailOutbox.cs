using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace DataSynx.Mail;

/// <summary>Kinds of email (stored as numbers; never change a value).</summary>
public enum EmailKind : short
{
    /// <summary>Confirm your address.</summary>
    VerifyEmail = 1,

    /// <summary>Someone tried to register with an address that already has an account.</summary>
    AlreadyRegistered = 2,

    /// <summary>The password was changed.</summary>
    PasswordChanged = 3,

    /// <summary>A one-time code to finish recovery without the second factor.</summary>
    RecoveryCode = 4,

    /// <summary>The account was recovered with the recovery key.</summary>
    AccountRecovered = 5,

    /// <summary>Someone shared something with an address that has no account yet (F-6.2).</summary>
    ShareInvite = 6,

    /// <summary>Someone shared something with an account (F-6.2).</summary>
    ShareReceived = 7,

    /// <summary>The recovery key was replaced.</summary>
    RecoveryKeyReplaced = 8,

    /// <summary>The account asked to be deleted (F-3.9).</summary>
    AccountDeletionRequested = 9,

    /// <summary>Someone who shared with this address is deleting their account.</summary>
    SharedWithYouGoing = 10,

    /// <summary>The account is deleted tomorrow.</summary>
    AccountDeletionReminder = 11,

    /// <summary>The account has been deleted.</summary>
    AccountDeleted = 12,

    /// <summary>The account was kept after all.</summary>
    AccountKept = 13,

    /// <summary>Someone who shared with this address kept their account.</summary>
    SharedWithYouStaying = 14,
}

/// <summary>Queues email in the caller's transaction, so it is sent if and only if the change that caused it commits.</summary>
public static class EmailOutbox
{
    /// <summary>Queues <paramref name="message"/> inside <paramref name="transaction"/>.</summary>
    public static async Task EnqueueAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EmailKind kind, EmailMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO email_outbox (kind, to_address, subject, text_body, html_body) VALUES (@k, @t, @s, @tb, @hb)", connection, transaction);
        cmd.Parameters.AddWithValue("k", (short)kind);
        cmd.Parameters.AddWithValue("t", message.To);
        cmd.Parameters.AddWithValue("s", message.Subject);
        cmd.Parameters.AddWithValue("tb", message.TextBody);
        cmd.Parameters.AddWithValue("hb", (object?)message.HtmlBody ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Dispatcher settings (<c>Email:Dispatch</c>).</summary>
public sealed class EmailDispatchOptions
{
    /// <summary>How often to look for due email.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Emails claimed per round.</summary>
    public int BatchSize { get; set; } = 20;

    /// <summary>Attempts before an email is marked failed.</summary>
    public int MaxAttempts { get; set; } = 8;

    /// <summary>First retry delay; doubles each attempt (capped at 1 hour).</summary>
    public TimeSpan InitialRetryDelay { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Sends queued email. Safe to run on many instances: each round claims due rows with <c>FOR UPDATE SKIP LOCKED</c>
/// in its own transaction. Temporary failures back off exponentially; permanent ones (or too many attempts) mark the
/// row failed. Sent rows have their bodies wiped, because they can carry one-time links.
/// </summary>
public sealed partial class EmailDispatcher(NpgsqlDataSource dataSource, IEmailSender sender, EmailDispatchOptions options, TimeProvider time, ILogger<EmailDispatcher> logger) : BackgroundService
{
    /// <summary>Sends everything currently due. Returns how many were sent.</summary>
    public async Task<int> DispatchDueAsync(CancellationToken cancellationToken)
    {
        var sent = 0;
        while (true)
        {
            var round = await DispatchBatchAsync(cancellationToken).ConfigureAwait(false);
            sent += round.Sent;
            if (round.Claimed < options.BatchSize)
            {
                return sent;
            }
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await DispatchDueAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is NpgsqlException or TimeoutException)
            {
                LogDatabaseUnavailable(logger, e.GetType().Name);
            }

            await Task.Delay(options.PollInterval, time, stoppingToken).ConfigureAwait(false);
        }
    }

    private async Task<(int Claimed, int Sent)> DispatchBatchAsync(CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        var due = new List<(long Id, string To, string Subject, string Text, string? Html, int Attempts)>();
        await using (var claim = new NpgsqlCommand("""
            SELECT id, to_address, subject, text_body, html_body, attempts FROM email_outbox
            WHERE sent_at IS NULL AND failed_at IS NULL AND next_attempt_at <= @now
            ORDER BY next_attempt_at, id
            LIMIT @n
            FOR UPDATE SKIP LOCKED
            """, connection, tx))
        {
            claim.Parameters.AddWithValue("now", time.GetUtcNow());
            claim.Parameters.AddWithValue("n", options.BatchSize);
            await using var reader = await claim.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                due.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetInt32(5)));
            }
        }

        var sent = 0;
        foreach (var e in due)
        {
            try
            {
                await sender.SendAsync(new EmailMessage(e.To, e.Subject, e.Text, e.Html), ct).ConfigureAwait(false);
                await Execute(connection, tx, "UPDATE email_outbox SET sent_at = @now, attempts = attempts + 1, text_body = NULL, html_body = NULL, last_error = NULL WHERE id = @id", ct, ("now", time.GetUtcNow()), ("id", e.Id)).ConfigureAwait(false);
                sent++;
            }
            catch (EmailSendException ex)
            {
                var attempts = e.Attempts + 1;
                if (ex.Permanent || attempts >= options.MaxAttempts)
                {
                    await Execute(connection, tx, "UPDATE email_outbox SET failed_at = @now, attempts = @a, last_error = @err, text_body = NULL, html_body = NULL WHERE id = @id", ct, ("now", time.GetUtcNow()), ("a", attempts), ("err", ex.Message), ("id", e.Id)).ConfigureAwait(false);
                    LogEmailFailed(logger, e.Id, attempts, ex.Message);
                }
                else
                {
                    var delay = TimeSpan.FromTicks(Math.Min(TimeSpan.FromHours(1).Ticks, options.InitialRetryDelay.Ticks << Math.Min(attempts - 1, 20)));
                    await Execute(connection, tx, "UPDATE email_outbox SET attempts = @a, next_attempt_at = @next, last_error = @err WHERE id = @id", ct, ("a", attempts), ("next", time.GetUtcNow() + delay), ("err", ex.Message), ("id", e.Id)).ConfigureAwait(false);
                    LogEmailRetry(logger, e.Id, attempts, delay);
                }
            }
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return (due.Count, sent);
    }

    private static async Task Execute(NpgsqlConnection c, NpgsqlTransaction tx, string sql, CancellationToken ct, params (string Name, object Value)[] p)
    {
        await using var cmd = new NpgsqlCommand(sql, c, tx);
        foreach (var (n, v) in p)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    [LoggerMessage(EventId = 4001, Level = LogLevel.Warning, Message = "Email {Id} not sent (attempt {Attempts}); retrying in {Delay}.")]
    private static partial void LogEmailRetry(ILogger logger, long id, int attempts, TimeSpan delay);

    [LoggerMessage(EventId = 4002, Level = LogLevel.Error, Message = "Email {Id} failed permanently after {Attempts} attempts: {Reason}")]
    private static partial void LogEmailFailed(ILogger logger, long id, int attempts, string reason);

    [LoggerMessage(EventId = 4003, Level = LogLevel.Warning, Message = "Email dispatcher couldn't reach the database ({Error}); will retry.")]
    private static partial void LogDatabaseUnavailable(ILogger logger, string error);
}
