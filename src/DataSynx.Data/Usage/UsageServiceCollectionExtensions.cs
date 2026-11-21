using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DataSynx.Data.Usage;

/// <summary>Registers usage metering.</summary>
public static class UsageServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="UsageMeter"/> (needs <c>AddDataSynxDatabase</c>) and, with <paramref name="runSnapshots"/>,
    /// the daily snapshot service (the Workers host). <paramref name="section"/> is normally <c>Usage</c>.
    /// </summary>
    public static IServiceCollection AddDataSynxUsageMetering(this IServiceCollection services, IConfiguration section, bool runSnapshots)
    {
        ArgumentNullException.ThrowIfNull(section);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<UsageMeter>();
        if (runSnapshots)
        {
            services.AddSingleton(_ =>
            {
                var o = new UsageSnapshotOptions();
                section.Bind(o); // read when first needed: hosts may add configuration after registration
                return o;
            });
            services.AddSingleton<UsageSnapshotService>();
            services.AddHostedService(sp => sp.GetRequiredService<UsageSnapshotService>());
        }

        return services;
    }
}
