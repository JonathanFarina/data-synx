using DataSynx.Core.Crypto;
using DataSynx.Storage.Conformance;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DataSynx.Storage.FileSystem.Tests;

/// <summary>A clock the tests move by hand.</summary>
internal sealed class ManualTime : TimeProvider
{
    private DateTimeOffset _now = DateTimeOffset.UtcNow;

    public override DateTimeOffset GetUtcNow() => _now;

    public void MoveTo(DateTimeOffset instant)
    {
        if (instant > _now)
        {
            _now = instant;
        }
    }
}

/// <summary>A real HTTP host serving file-system stores through the production endpoint.</summary>
internal sealed class FileSystemHost : IStoreUnderTest
{
    private readonly WebApplication _app;
    private readonly string _root;

    private FileSystemHost(WebApplication app, string root, FileSystemBlobStore store, ManualTime time, IReadOnlyList<FileSystemBlobStore> all)
    {
        _app = app;
        _root = root;
        FsStore = store;
        ManualClock = time;
        AllStores = all;
    }

    public FileSystemBlobStore FsStore { get; }

    public IReadOnlyList<FileSystemBlobStore> AllStores { get; }

    public ManualTime ManualClock { get; }

    public IBlobStore Store => FsStore;

    public string Prefix => "conformance/";

    public HttpClient Http { get; } = new(new SocketsHttpHandler { UseProxy = false });

    public TimeProvider Time => ManualClock;

    public int ListPageSize => 50;

    public TimeSpan ShortTicketTtl => TimeSpan.FromSeconds(2);

    public string RootDirectory => _root;

    public static string NewKey() => Convert.ToBase64String(SecureRandom.GetBytes(32));

    /// <summary>Starts a host with stores "fs-a" (the one under test) and "fs-b" (a second store with its own key).</summary>
    public static async Task<FileSystemHost> StartAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "dsx-fs-" + Guid.NewGuid().ToString("N"));
        var time = new ManualTime();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 30 * 1024 * 1024);
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<TimeProvider>(time);
        var baseUrl = new UriHolder();
        builder.Services.AddSingleton(sp => new FileSystemBlobStore(Options("fs-a", Path.Combine(root, "a"), baseUrl.Value!), time));
        builder.Services.AddSingleton(sp => new FileSystemBlobStore(Options("fs-b", Path.Combine(root, "b"), baseUrl.Value!), time));
        builder.Services.AddSingleton<FileSystemStoreCatalog>();
        builder.Services.AddSingleton<IFileSystemStoreSource>(sp => sp.GetRequiredService<FileSystemStoreCatalog>());
        var app = builder.Build();
        app.MapFileSystemBlobEndpoints();

        // Kestrel picks the port at start; stores are created lazily on first resolve, after that.
        await app.StartAsync();
        baseUrl.Value = new Uri(app.Urls.Single());
        var all = app.Services.GetServices<FileSystemBlobStore>().ToList();
        return new FileSystemHost(app, root, all.Single(s => s.Id.Value == "fs-a"), time, all);
    }

    public static FileSystemStoreOptions Options(string id, string root, Uri baseUrl) => new()
    {
        Id = id,
        Root = root,
        PublicBaseUrl = baseUrl,
        SigningKey = NewKey(),
        MaxTicketTtl = TimeSpan.FromHours(12),
        MaxObjectBytes = 1L << 31,
    };

    public Task WaitUntilAsync(DateTimeOffset instant, CancellationToken cancellationToken)
    {
        ManualClock.MoveTo(instant);
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort on Windows if a handle lingers.
        }
    }

    private sealed class UriHolder
    {
        public Uri? Value { get; set; }
    }
}
