using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DataSynx.Data.Usage;

/// <summary>Usage-metering schedule (<c>Usage</c>).</summary>
public sealed class UsageSnapshotOptions
{
    /// <summary>How often to check for finished days (runs are idempotent, so frequent is fine).</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>After downtime, how many missed days to fill in (older gaps stay empty: values can't be back-dated).</summary>
    public int MaxCatchUpDays { get; set; } = 7;
}

/// <summary>
/// Runs in the Workers host: reconciles the live usage counters once a day, snapshots each finished UTC day (filling in up to <see cref="UsageSnapshotOptions.MaxCatchUpDays"/>
/// missed days after downtime) and purges rows past retention. Safe on several instances at once.
/// </summary>
public sealed class UsageSnapshotService(UsageMeter meter, UsageSnapshotOptions options, TimeProvider time, ILogger<UsageSnapshotService> logger) : BackgroundService
{
    /// <summary>One pass: snapshot any finished days not yet done, then purge. Returns the days snapshotted.</summary>
    public async Task<IReadOnlyList<DateOnly>> RunOnceAsync(CancellationToken cancellationToken)
    {
        var yesterday = meter.Today.AddDays(-1);
        var last = await meter.LastSnapshotDayAsync(cancellationToken).ConfigureAwait(false);
        var earliest = yesterday.AddDays(1 - Math.Max(1, options.MaxCatchUpDays));
        // A first run starts at yesterday: filling earlier days would record today's values as theirs.
        var start = last is not { } l ? yesterday : (l.AddDays(1) > earliest ? l.AddDays(1) : earliest);
        if (start > yesterday)
        {
            start = yesterday; // re-run yesterday: idempotent, and picks up accounts a concurrent run might have missed
        }

        // Once a day, before the first snapshot of a new day: correct any drift in the live counters (F-4.8).
        if (last is null || last < yesterday)
        {
            var (_, corrected) = await meter.ReconcileAsync(cancellationToken).ConfigureAwait(false);
            if (corrected > 0)
            {
                Log.UsageReconciled(logger, corrected);
            }
        }

        var done = new List<DateOnly>();
        for (var day = start; day <= yesterday; day = day.AddDays(1))
        {
            var n = await meter.SnapshotAsync(day, cancellationToken).ConfigureAwait(false);
            if (n > 0)
            {
                Log.UsageSnapshot(logger, day, n);
                done.Add(day);
            }
        }

        var purged = await meter.PurgeAsync(cancellationToken).ConfigureAwait(false);
        if (purged > 0)
        {
            Log.UsagePurged(logger, purged);
        }

        return done;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Log.UsageRunFailed(logger, e);
            }

            await Task.Delay(options.Interval, time, stoppingToken).ConfigureAwait(false);
        }
    }
}
