using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace DataSynx.Data.Nodes;

/// <summary>Retention sweep schedule (<c>Retention</c>).</summary>
public sealed class RetentionOptions
{
    /// <summary>How often to sweep.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>Versions or trash items handled per step (a pass keeps stepping until a step finds less).</summary>
    public int BatchSize { get; set; } = 1000;
}

/// <summary>
/// Runs in the Workers host: removes superseded versions past their retention and purges trash older than each
/// account's tier retention (<see cref="NamespaceHistory.SweepAsync"/>). Safe on several instances at once.
/// </summary>
public sealed class RetentionService(NpgsqlDataSource db, RetentionOptions options, TimeProvider time, ILogger<RetentionService> logger) : BackgroundService
{
    /// <summary>One full pass. Returns the versions and trash items removed.</summary>
    public async Task<(int Versions, int Nodes)> RunOnceAsync(CancellationToken cancellationToken)
    {
        var batch = Math.Max(1, options.BatchSize);
        int versions = 0, nodes = 0;
        while (true)
        {
            var (v, n) = await NamespaceHistory.SweepAsync(db, time.GetUtcNow(), batch, cancellationToken).ConfigureAwait(false);
            versions += v;
            nodes += n;
            if (v < batch && n < batch)
            {
                break;
            }
        }

        if (versions + nodes > 0)
        {
            Log.RetentionSwept(logger, versions, nodes);
        }

        return (versions, nodes);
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
                Log.RetentionRunFailed(logger, e);
            }

            await Task.Delay(options.Interval, time, stoppingToken).ConfigureAwait(false);
        }
    }
}

/// <summary>Registers the retention sweep.</summary>
public static class RetentionServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="RetentionService"/> as a hosted service (the Workers host; needs <c>AddDataSynxDatabase</c>).
    /// <paramref name="section"/> is normally <c>Retention</c>.
    /// </summary>
    public static IServiceCollection AddDataSynxRetention(this IServiceCollection services, IConfiguration section)
    {
        ArgumentNullException.ThrowIfNull(section);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(_ =>
        {
            var o = new RetentionOptions();
            section.Bind(o); // read when first needed: hosts may add configuration after registration
            return o;
        });
        services.AddSingleton<RetentionService>();
        services.AddHostedService(sp => sp.GetRequiredService<RetentionService>());
        return services;
    }
}
