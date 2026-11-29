using DataSynx.Mail;
using DataSynx.Secrets;
using DataSynx.Storage.Registry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace DataSynx.Maintenance;

/// <summary>Storage maintenance settings (<c>Maintenance</c>).</summary>
public sealed class MaintenanceOptions
{
    /// <summary>How often a pass runs.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Rows each step handles at a time (a pass repeats a step while it finds a full batch).</summary>
    public int BatchSize { get; set; } = 1000;

    /// <summary>How long a retired pack's objects are kept (download tickets already issued may still read them).</summary>
    public TimeSpan PackGracePeriod { get; set; } = TimeSpan.FromDays(7);

    /// <summary>How long a planned pack may stay unconfirmed while its upload session is still open.</summary>
    public TimeSpan PlannedPackLifetime { get; set; } = TimeSpan.FromHours(24);

    /// <summary>How long committed upload sessions are kept.</summary>
    public TimeSpan CommittedSessionLifetime { get; set; } = TimeSpan.FromDays(7);

    /// <summary>How long commit idempotency keys are kept (F-4.3).</summary>
    public TimeSpan IdempotencyKeyLifetime { get; set; } = TimeSpan.FromDays(7);

    /// <summary>Packs whose live bytes fall below this share of their size are rewritten.</summary>
    public double CompactionThreshold { get; set; } = 0.5;

    /// <summary>At most this many packs are rewritten per pass.</summary>
    public int MaxCompactionsPerPass { get; set; } = 20;

    /// <summary>How long a worker's claim on a pack it's rewriting lasts.</summary>
    public TimeSpan CompactionClaim { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Pack locations the scrub checks per pass (F-4.9).</summary>
    public int ScrubBatchSize { get; set; } = 200;

    /// <summary>How often each pack location's whole content is checksummed by the scrub (other passes check size and index).</summary>
    public TimeSpan ScrubChecksumInterval { get; set; } = TimeSpan.FromDays(30);

    /// <summary>How often a changed account gets a new disaster-recovery export (F-4.10).</summary>
    public TimeSpan ExportInterval { get; set; } = TimeSpan.FromDays(1);

    /// <summary>Accounts exported per pass (0 turns exports off).</summary>
    public int ExportBatchSize { get; set; } = 20;

    /// <summary>Exports kept per account; older ones are deleted.</summary>
    public int ExportsKept { get; set; } = 7;

    /// <summary>The store exports go to; if unset, each account's write store (a separate store is recommended).</summary>
    public string? ExportStoreId { get; set; }
}

/// <summary>What one maintenance pass did.</summary>
public sealed record MaintenancePass(int Chunks, int PacksRetired, int Compactions, int PacksForgotten, int PlannedPacks, int Sessions, int IdempotencyKeys, int ManifestPages, int ObjectsDeleted, int DeleteFailures, int Scrubbed = 0, int ScrubProblems = 0, int Exports = 0,
    int AccountsReminded = 0, int AccountsPurged = 0, int AccountsConfirmedGone = 0, int SecretsRewrapped = 0, long SecretsLeft = 0);

/// <summary>
/// Runs in the Workers host (F-4.7): garbage collection, compaction and the upload janitor, then deletes the objects
/// those steps queued, then scrubs a batch of stored packs (F-4.9), writes due disaster-recovery exports (F-4.10), and
/// moves server secrets onto the active master key (F-2.10). Every step is safe on several workers at once.
/// </summary>
public sealed partial class MaintenanceService(NpgsqlDataSource db, IMaintenanceStores stores, ServerSecretProtector protector, MaintenanceOptions options, AccountDeletionEmails deletionEmails, TimeProvider time, ILogger<MaintenanceService> logger) : BackgroundService
{
    /// <summary>One full pass.</summary>
    public async Task<MaintenancePass> RunOnceAsync(CancellationToken cancellationToken)
    {
        var batch = Math.Max(1, options.BatchSize);
        async Task<int> Repeat(Func<Task<int>> step)
        {
            var total = 0;
            int n;
            do
            {
                n = await step().ConfigureAwait(false);
                total += n;
            }
            while (n >= batch);
            return total;
        }

        // Deleted accounts first (F-3.9): what a purge queues is deleted by this same pass's object step.
        var reminded = await Repeat(() => AccountPurger.RemindAsync(db, deletionEmails, time.GetUtcNow(), batch, cancellationToken)).ConfigureAwait(false);
        var purged = 0;
        while (purged < batch && await AccountPurger.PurgeNextAsync(db, time.GetUtcNow(), cancellationToken).ConfigureAwait(false) is not null)
        {
            purged++;
        }

        await Repeat(() => AccountPurger.TrashEndedMountsAsync(db, time, batch, cancellationToken)).ConfigureAwait(false);

        var chunks = await Repeat(() => StorageCollector.CollectChunksAsync(db, time.GetUtcNow(), batch, cancellationToken)).ConfigureAwait(false);
        var retired = await Repeat(() => StorageCollector.RetireEmptyPacksAsync(db, time.GetUtcNow(), batch, cancellationToken)).ConfigureAwait(false);

        var compactions = 0;
        while (compactions < options.MaxCompactionsPerPass)
        {
            try
            {
                if (await PackCompactor.CompactNextAsync(db, stores, time.GetUtcNow(), options.CompactionThreshold, options.CompactionClaim, cancellationToken).ConfigureAwait(false) is null)
                {
                    break;
                }

                compactions++;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // The claim lapses and the pack is tried again later; the rest of the pass goes on.
                LogCompactionFailed(logger, e.GetType().Name);
                break;
            }
        }

        var forgotten = await Repeat(() => StorageCollector.ForgetRetiredPacksAsync(db, time.GetUtcNow(), options.PackGracePeriod, batch, cancellationToken)).ConfigureAwait(false);
        int planned = 0, sessions = 0, keys = 0;
        while (true)
        {
            var (p, s, k) = await StorageCollector.SweepUploadsAsync(db, time.GetUtcNow(), options.PlannedPackLifetime, options.CommittedSessionLifetime, options.IdempotencyKeyLifetime, batch, cancellationToken).ConfigureAwait(false);
            (planned, sessions, keys) = (planned + p, sessions + s, keys + k);
            if (p < batch && s < batch && k < batch)
            {
                break;
            }
        }

        var pages = await Repeat(() => StorageCollector.CollectManifestPagesAsync(db, time.GetUtcNow(), batch, cancellationToken)).ConfigureAwait(false);
        int deleted = 0, failures = 0;
        while (true)
        {
            var (d, f) = await StorageCollector.DeleteQueuedObjectsAsync(db, stores, batch, logger, cancellationToken).ConfigureAwait(false);
            (deleted, failures) = (deleted + d, failures + f);
            if (d + f < batch || f > 0)
            {
                break; // a failing store waits for the next pass
            }
        }

        var gone = await AccountPurger.VerifyAsync(db, stores, deletionEmails, time.GetUtcNow(), batch, logger, cancellationToken).ConfigureAwait(false);
        var scrub = options.ScrubBatchSize > 0
            ? await PackScrubber.ScrubAsync(db, stores, time.GetUtcNow(), options.ScrubBatchSize, options.ScrubChecksumInterval, logger, cancellationToken).ConfigureAwait(false)
            : new ScrubResult(0, 0, 0, 0);
        var exports = options.ExportBatchSize > 0
            ? await ExportScheduler.ExportDueAsync(db, protector, stores, options, time.GetUtcNow(), logger, cancellationToken).ConfigureAwait(false)
            : 0;
        // After exports, so ones just made are already current. A rotation or provider move finishes over a few passes.
        var rewrap = await SecretRewrapper.RewrapAsync(db, protector, stores, batch, time.GetUtcNow(), logger, cancellationToken).ConfigureAwait(false);
        var pass = new MaintenancePass(chunks, retired, compactions, forgotten, planned, sessions, keys, pages, deleted, failures, scrub.Checked, scrub.Problems, exports, reminded, purged, gone, rewrap.Rewrapped, rewrap.Left);
        if (pass with { Scrubbed = 0, Exports = 0, AccountsReminded = 0, AccountsPurged = 0, AccountsConfirmedGone = 0, SecretsRewrapped = 0, SecretsLeft = 0 } != new MaintenancePass(0, 0, 0, 0, 0, 0, 0, 0, 0, 0))
        {
            LogPass(logger, chunks, compactions, forgotten, planned, pages, deleted, failures);
        }

        return pass;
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
                LogPassFailed(logger, e);
            }

            await Task.Delay(options.Interval, time, stoppingToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(EventId = 4202, Level = LogLevel.Information, Message = "Storage maintenance: {Chunks} chunks collected, {Compactions} packs compacted, {Packs} retired packs forgotten, {Planned} abandoned uploads, {Pages} manifest pages; {Deleted} objects deleted, {Failures} deletes failed.")]
    private static partial void LogPass(ILogger logger, int chunks, int compactions, int packs, int planned, int pages, int deleted, int failures);

    [LoggerMessage(EventId = 4203, Level = LogLevel.Warning, Message = "A pack compaction failed ({Error}); it will be retried.")]
    private static partial void LogCompactionFailed(ILogger logger, string error);

    [LoggerMessage(EventId = 4204, Level = LogLevel.Error, Message = "Storage maintenance pass failed; retrying at the next interval.")]
    private static partial void LogPassFailed(ILogger logger, Exception exception);
}

/// <summary>Registers storage maintenance.</summary>
public static class MaintenanceServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="MaintenanceService"/> as a hosted service, using the store registry (needs
    /// <c>AddDataSynxDatabase</c>, <c>AddServerSecrets</c> and <c>AddStoreRegistry</c>). <paramref name="section"/> is normally <c>Maintenance</c>.
    /// </summary>
    public static IServiceCollection AddDataSynxMaintenance(this IServiceCollection services, IConfiguration section)
    {
        ArgumentNullException.ThrowIfNull(section);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(_ =>
        {
            var o = new MaintenanceOptions();
            section.Bind(o); // read when first needed: hosts may add configuration after registration
            return o;
        });
        services.TryAddSingleton<IMaintenanceStores>(sp => new RegistryMaintenanceStores(sp.GetRequiredService<StoreRegistry>()));
        // The account deletion emails' links and footer name the server (App:PublicBaseUrl, as the API's).
        services.TryAddSingleton(sp => new AccountDeletionEmails(Uri.TryCreate(sp.GetRequiredService<IConfiguration>()["App:PublicBaseUrl"], UriKind.Absolute, out var u) ? u : null));
        services.AddSingleton<MaintenanceService>();
        services.AddHostedService(sp => sp.GetRequiredService<MaintenanceService>());
        return services;
    }
}
