using System.Text.Json.Nodes;
using DataSynx.Core.Crypto;
using DataSynx.Data;
using DataSynx.Secrets;
using DataSynx.Storage.FileSystem;
using DataSynx.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;

namespace DataSynx.Storage.Registry.Tests;

/// <summary>
/// A migrated database, a master keyring, and a registry with its administration — the production pieces, wired by
/// hand. Optionally a real HTTP host that serves file-system stores with the registry as their source.
/// </summary>
internal sealed class RegistryHarness : IAsyncDisposable
{
    private readonly List<IDisposable> _registries = [];
    private readonly List<string> _directories = [];
    private WebApplication? _app;

    private RegistryHarness(PostgresTestDatabase db, LocalKeyringProvider keys, TimeProvider time)
    {
        Db = db;
        Keys = keys;
        Time = time;
        Protector = new ServerSecretProtector(keys);
        Registry = NewRegistry();
        Admin = new StoreAdministration(db.DataSource, Protector, Registry, time);
    }

    public PostgresTestDatabase Db { get; }

    public LocalKeyringProvider Keys { get; }

    public TimeProvider Time { get; }

    public ServerSecretProtector Protector { get; }

    public StoreRegistry Registry { get; }

    public StoreAdministration Admin { get; }

    public FakeLogCollector Logs { get; } = new();

    /// <summary>Base URL of the file-system host (after <see cref="StartFileSystemHostAsync"/>).</summary>
    public Uri? HostUrl { get; private set; }

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<RegistryHarness> CreateAsync(TimeProvider? time = null)
    {
        var db = await PostgresTestDatabase.CreateAsync();
        await new MigrationRunner(db.DataSource, NullLogger<MigrationRunner>.Instance).MigrateAsync(Ct);
        return new RegistryHarness(db, LocalKeyringProvider.FromJson(LocalKeyringProvider.NewKeyringJson("k1")), time ?? TimeProvider.System);
    }

    /// <summary>Another registry on the same database, as a second API or worker instance would have.</summary>
    public StoreRegistry NewRegistry(Func<RegistryHarness, StoreRegistry>? create = null)
    {
        var r = create?.Invoke(this) ?? new StoreRegistry(Db.DataSource, Protector, Time, new FakeLogger<StoreRegistry>(Logs));
        _registries.Add(r);
        return r;
    }

    /// <summary>Starts a real HTTP host serving file-system stores found through <see cref="Registry"/>.</summary>
    public async Task<Uri> StartFileSystemHostAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 30 * 1024 * 1024);
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(Time);
        builder.Services.AddSingleton<IFileSystemStoreSource>(Registry);
        _app = builder.Build();
        _app.MapFileSystemBlobEndpoints();
        await _app.StartAsync(Ct);
        HostUrl = new Uri(_app.Urls.Single());
        return HostUrl;
    }

    public string NewDirectory()
    {
        var d = Path.Combine(Path.GetTempPath(), "dsx-reg-" + Guid.NewGuid().ToString("N"));
        _directories.Add(d);
        return d;
    }

    public static string NewSigningKey() => Convert.ToBase64String(SecureRandom.GetBytes(32));

    /// <summary>A valid file-system store definition (root in a fresh directory, served by the host if started).</summary>
    public StoreSpec FileSystemSpec(string id, string? signingKey = null, string? root = null) => new(
        id,
        StoreProvider.FileSystem,
        new JsonObject { ["root"] = root ?? NewDirectory(), ["public_base_url"] = (HostUrl ?? new Uri("http://127.0.0.1:9/")).ToString() },
        new JsonObject { ["signing_key"] = signingKey ?? NewSigningKey() });

    /// <summary>Adds a store, asserting that its probe passed and it was saved.</summary>
    public async Task AddAsync(StoreSpec spec)
    {
        var (probe, saved) = await Admin.AddAsync(spec, "Store " + spec.Id, null, Ct);
        Assert.True(saved, probe.FirstError);
    }

    public async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
    {
        await using var cmd = Db.DataSource.CreateCommand(sql);
        foreach (var (n, v) in parameters)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        return (T)(await cmd.ExecuteScalarAsync(Ct))!;
    }

    public async Task ExecAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var cmd = Db.DataSource.CreateCommand(sql);
        foreach (var (n, v) in parameters)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        await cmd.ExecuteNonQueryAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync(CancellationToken.None);
            await _app.DisposeAsync();
        }

        foreach (var r in _registries)
        {
            r.Dispose();
        }

        Keys.Dispose();
        await Db.DisposeAsync();
        foreach (var d in _directories)
        {
            try
            {
                Directory.Delete(d, recursive: true);
            }
            catch (IOException)
            {
                // Best effort.
            }
            catch (UnauthorizedAccessException)
            {
                // Best effort.
            }
        }
    }
}
