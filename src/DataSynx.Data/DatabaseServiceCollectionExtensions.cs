using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace DataSynx.Data;

/// <summary>Registers PostgreSQL and the migration runner.</summary>
public static class DatabaseServiceCollectionExtensions
{
    /// <summary>
    /// Registers an <see cref="NpgsqlDataSource"/> from <paramref name="section"/> (normally <c>Database</c>):
    /// <c>ConnectionString</c> (required; its password is a secret, so supply it through user secrets, environment or
    /// a mounted secret) and <c>MigrateOnStartup</c> (default false). At host start the schema is migrated if
    /// enabled; otherwise start-up fails while migrations are pending, so code never runs against an older schema.
    /// </summary>
    public static IServiceCollection AddDataSynxDatabase(this IServiceCollection services, IConfiguration section)
    {
        ArgumentNullException.ThrowIfNull(section);
        services.AddSingleton(_ =>
        {
            var cs = section["ConnectionString"];
            if (string.IsNullOrWhiteSpace(cs))
            {
                throw new InvalidOperationException($"{(section as IConfigurationSection)?.Path ?? "Database"}:ConnectionString is required.");
            }

            return new NpgsqlDataSourceBuilder(WithGssDefault(cs)).Build();
        });
        services.AddSingleton<MigrationRunner>();
        services.AddSingleton(_ => new DatabaseStartupOptions(section.GetValue<bool>("MigrateOnStartup"))); // read lazily: hosts may add configuration after registration
        services.AddHostedService<DatabaseStartupCheck>();
        return services;
    }

    /// <summary>
    /// <paramref name="connectionString"/> with GSS encryption off unless it says otherwise. Npgsql otherwise tries
    /// Kerberos on every new connection, which needs libgssapi (absent from the server images, F-9.1) and only prints
    /// errors when it's missing. Password and TLS (<c>SSL Mode</c>) are unaffected; a Kerberos setup sets the key itself.
    /// </summary>
    public static string WithGssDefault(string connectionString)
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        var given = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = connectionString };
        foreach (string key in given.Keys)
        {
            if (key.Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant() is "GSSENCRYPTIONMODE" or "GSSENCMODE")
            {
                return connectionString;
            }
        }

        return new NpgsqlConnectionStringBuilder(connectionString) { GssEncryptionMode = GssEncryptionMode.Disable }.ConnectionString;
    }
}

/// <summary>Whether the host migrates the schema at start-up.</summary>
/// <param name="MigrateOnStartup">Migrate at start (otherwise refuse to start while migrations are pending).</param>
public sealed record DatabaseStartupOptions(bool MigrateOnStartup);

/// <summary>
/// Runs at host start: migrates the schema if enabled, otherwise refuses to start while migrations are pending, so
/// code never runs against an older schema.
/// </summary>
public sealed class DatabaseStartupCheck(MigrationRunner runner, DatabaseStartupOptions options, ILogger<DatabaseStartupCheck> logger) : IHostedService
{
    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (options.MigrateOnStartup)
        {
            var result = await runner.MigrateAsync(cancellationToken).ConfigureAwait(false);
            Log.SchemaReady(logger, result.DatabaseVersion, result.Applied.Count);
            return;
        }

        var pending = await runner.PendingAsync(cancellationToken).ConfigureAwait(false);
        if (pending.Count > 0)
        {
            throw new MigrationException($"Database schema is behind this build (pending migrations: {string.Join(", ", pending)}). Run migrations first, or set Database:MigrateOnStartup.");
        }
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
