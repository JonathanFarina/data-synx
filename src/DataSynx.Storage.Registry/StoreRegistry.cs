using System.Text.Json.Nodes;
using DataSynx.Secrets;
using DataSynx.Storage.FileSystem;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace DataSynx.Storage.Registry;

/// <summary>A store can't be used right now (unknown, failed to load, or disabled for writing).</summary>
public sealed class StoreUnavailableException(string message) : Exception(message);

/// <summary>
/// The live stores this process uses, built from the <c>stores</c> table (F-2.7, D-46). Every API and worker
/// instance keeps one: it reloads when the table changes (PostgreSQL <c>NOTIFY</c>, via
/// <see cref="StoreRegistryListener"/>) and at least every minute, rebuilding only stores whose version changed, so a
/// change takes effect everywhere without a restart. A replaced store instance is disposed a few minutes later, after
/// calls in flight have finished. Disabled stores still serve reads (existing data stays readable); they're never
/// chosen for new writes.
/// </summary>
public sealed partial class StoreRegistry(NpgsqlDataSource db, ServerSecretProtector protector, TimeProvider time, ILogger<StoreRegistry> logger) : IFileSystemStoreSource, IDisposable
{
    private static readonly TimeSpan DisposeDelay = TimeSpan.FromMinutes(3);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<(DateTimeOffset At, IDisposable Store)> _retired = [];
    private volatile Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private volatile bool _loaded;

    /// <summary>Builds store instances (tests wrap it to observe instance lifetimes).</summary>
    internal Func<StoreSpec, TimeProvider, IBlobStore> Factory { get; init; } = StoreFactory.Build;

    private sealed record Entry(int Version, StoreProvider Provider, bool Disabled, IBlobStore? Store, string? Error);

    /// <summary>The store with this ID, for reading or (if enabled) writing.</summary>
    /// <exception cref="StoreUnavailableException">Unknown, or its definition couldn't be loaded.</exception>
    public async Task<IBlobStore> GetAsync(string storeId, CancellationToken cancellationToken)
    {
        await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        return _entries.TryGetValue(storeId, out var e)
            ? e.Store ?? throw new StoreUnavailableException($"Store '{storeId}' couldn't be loaded: {e.Error}")
            : throw new StoreUnavailableException($"No store '{storeId}'.");
    }

    /// <summary>
    /// The store new data for <paramref name="accountId"/> is written to: the account's profile, else its tier's, else
    /// the default profile.
    /// </summary>
    /// <exception cref="StoreUnavailableException">No profile applies, or its store is disabled or unavailable.</exception>
    public async Task<IBlobStore> ResolveWriteStoreAsync(Guid accountId, CancellationToken cancellationToken)
    {
        var (profile, storeId, _) = await ResolveProfileAsync(db, accountId, cancellationToken).ConfigureAwait(false)
            ?? throw new StoreUnavailableException("No storage profile applies to this account and there's no default profile.");
        await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        if (_entries.TryGetValue(storeId, out var e) && e.Disabled)
        {
            throw new StoreUnavailableException($"Profile '{profile}' writes to store '{storeId}', which is disabled.");
        }

        return await GetAsync(storeId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Which profile applies to an account and why (<c>account</c>, <c>tier</c> or <c>default</c>), or null if none.</summary>
    public static async Task<(string ProfileId, string StoreId, string Source)?> ResolveProfileAsync(NpgsqlDataSource db, Guid accountId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        await using var cmd = db.CreateCommand("""
            SELECT p.id, p.write_store_id, CASE WHEN a.storage_profile_id IS NOT NULL THEN 'account' WHEN t.storage_profile_id IS NOT NULL THEN 'tier' ELSE 'default' END
            FROM accounts a JOIN tiers t ON t.id = a.tier_id
            JOIN storage_profiles p ON p.id = coalesce(a.storage_profile_id, t.storage_profile_id, (SELECT d.id FROM storage_profiles d WHERE d.is_default))
            WHERE a.id = @a
            """);
        cmd.Parameters.AddWithValue("a", accountId);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await r.ReadAsync(cancellationToken).ConfigureAwait(false) ? (r.GetString(0), r.GetString(1), r.GetString(2)) : null;
    }

    /// <inheritdoc />
    public FileSystemBlobStore? Find(string id) =>
        _entries.TryGetValue(id, out var e) && e.Provider == StoreProvider.FileSystem ? e.Store as FileSystemBlobStore : null;

    /// <summary>Loads the registry if it hasn't been loaded yet.</summary>
    public async Task EnsureLoadedAsync(CancellationToken cancellationToken)
    {
        if (!_loaded)
        {
            await ReloadAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Re-reads the table and rebuilds stores whose version changed. Safe to call any time, from anywhere.</summary>
    public async Task ReloadAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var rows = new List<(string Id, StoreProvider Provider, string Settings, byte[]? Credentials, int Version, bool Disabled)>();
            await using (var cmd = db.CreateCommand("SELECT id, provider, settings::text, credentials_enc, version, disabled_at IS NOT NULL FROM stores"))
            await using (var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    rows.Add((r.GetString(0), (StoreProvider)r.GetInt16(1), r.GetString(2), r.IsDBNull(3) ? null : (byte[])r[3], r.GetInt32(4), r.GetBoolean(5)));
                }
            }

            var current = _entries;
            var next = new Dictionary<string, Entry>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                // Unchanged and loaded: keep the instance. A store that failed to load is retried on every reload.
                if (current.TryGetValue(row.Id, out var existing) && existing.Version == row.Version && existing.Store is not null)
                {
                    next[row.Id] = existing with { Disabled = row.Disabled };
                    continue;
                }

                try
                {
                    var spec = await SpecAsync(protector, row.Id, row.Provider, row.Settings, row.Credentials, cancellationToken).ConfigureAwait(false);
                    next[row.Id] = new Entry(row.Version, row.Provider, row.Disabled, Factory(spec, time), null);
                    LogStoreLoaded(logger, row.Id, row.Version);
                }
                catch (Exception e) when (IsLoadFailure(e))
                {
                    var reason = LoadFailureMessage(e);
                    next[row.Id] = new Entry(row.Version, row.Provider, row.Disabled, null, reason);
                    LogStoreLoadFailed(logger, row.Id, row.Version, reason);
                }
            }

            foreach (var (id, old) in current)
            {
                if (old.Store is IDisposable d && (!next.TryGetValue(id, out var replacement) || !ReferenceEquals(replacement.Store, old.Store)))
                {
                    _retired.Add((time.GetUtcNow() + DisposeDelay, d));
                }
            }

            _entries = next;
            _loaded = true;
            DisposeRetired(force: false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        DisposeRetired(force: true);
        foreach (var e in _entries.Values)
        {
            (e.Store as IDisposable)?.Dispose();
        }

        _gate.Dispose();
    }

    /// <summary>Whether <paramref name="e"/> is one store failing to load (anything but cancellation): one store's failure never stops the others loading.</summary>
    internal static bool IsLoadFailure(Exception e) => e is not (OperationCanceledException or OutOfMemoryException);

    /// <summary>
    /// A safe description of a load failure. Our own messages name fields, never values; library messages that could
    /// quote input (crypto, JSON) are replaced, and anything unexpected is reported by type only.
    /// </summary>
    internal static string LoadFailureMessage(Exception e) => e switch
    {
        StoreConfigurationException => e.Message,
        ServerSecretException or System.Security.Cryptography.CryptographicException => "its credentials can't be decrypted with the master keyring",
        System.Text.Json.JsonException => "its stored definition isn't valid JSON",
        IOException or UnauthorizedAccessException => "the store couldn't be opened: " + e.Message,
        _ => "the store couldn't be created (" + e.GetType().Name + ")",
    };

    /// <summary>Reassembles a store's definition from its stored row, opening the credentials envelope.</summary>
    internal static async Task<StoreSpec> SpecAsync(ServerSecretProtector protector, string id, StoreProvider provider, string settingsJson, byte[]? credentials, CancellationToken ct)
    {
        var settings = JsonNode.Parse(settingsJson) as JsonObject ?? throw new StoreConfigurationException("Stored settings aren't a JSON object.");
        JsonObject? creds = null;
        if (credentials is not null)
        {
            using var opened = await protector.UnprotectAsync(SecretPurposes.StoreCredentials(id), credentials, ct).ConfigureAwait(false);
            creds = JsonNode.Parse(opened.Span) as JsonObject ?? throw new StoreConfigurationException("Stored credentials aren't a JSON object.");
        }

        return new StoreSpec(id, provider, settings, creds);
    }

    private void DisposeRetired(bool force)
    {
        var now = time.GetUtcNow();
        for (var i = _retired.Count - 1; i >= 0; i--)
        {
            if (force || _retired[i].At <= now)
            {
                _retired[i].Store.Dispose();
                _retired.RemoveAt(i);
            }
        }
    }

    [LoggerMessage(EventId = 5001, Level = LogLevel.Information, Message = "Store {StoreId} loaded (version {Version}).")]
    private static partial void LogStoreLoaded(ILogger logger, string storeId, int version);

    [LoggerMessage(EventId = 5002, Level = LogLevel.Error, Message = "Store {StoreId} (version {Version}) couldn't be loaded: {Reason}")]
    private static partial void LogStoreLoadFailed(ILogger logger, string storeId, int version, string reason);
}

/// <summary>
/// Keeps a <see cref="StoreRegistry"/> current: listens for <c>dsx_storage_changed</c> notifications and reloads on
/// each, and also reloads every <see cref="Interval"/> in case a notification was missed (e.g. while reconnecting).
/// </summary>
public sealed partial class StoreRegistryListener(StoreRegistry registry, NpgsqlDataSource db, ILogger<StoreRegistryListener> logger) : BackgroundService
{
    /// <summary>The PostgreSQL channel (see migration 0010).</summary>
    public const string Channel = "dsx_storage_changed";

    /// <summary>Longest time between reloads, notifications or not.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

    private readonly TaskCompletionSource _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once the listener is subscribed and has loaded the registry (for tests).</summary>
    internal Task Listening => _listening.Task;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Listen first, then load: a change made in between is then both loaded and notified, never missed.
                await using var connection = await db.OpenConnectionAsync(stoppingToken).ConfigureAwait(false);
                await using (var listen = new NpgsqlCommand("LISTEN " + Channel, connection))
                {
                    await listen.ExecuteNonQueryAsync(stoppingToken).ConfigureAwait(false);
                }

                await registry.ReloadAsync(stoppingToken).ConfigureAwait(false);
                _listening.TrySetResult();

                while (!stoppingToken.IsCancellationRequested)
                {
                    _ = await connection.WaitAsync(Interval, stoppingToken).ConfigureAwait(false); // true: notified; false: interval
                    await registry.ReloadAsync(stoppingToken).ConfigureAwait(false); // on a notification, or the interval
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                LogListenerFailed(logger, e);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(false);
            }
        }
    }

    [LoggerMessage(EventId = 5003, Level = LogLevel.Warning, Message = "Store registry listener lost its connection; reconnecting.")]
    private static partial void LogListenerFailed(ILogger logger, Exception exception);
}
