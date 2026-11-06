using Azure.Storage.Blobs;
using DataSynx.Storage.Conformance;

namespace DataSynx.Storage.Azure.Tests;

/// <summary>
/// A real Azure Blob endpoint from the environment (Azurite in CI; real Azure nightly):
/// DSX_TEST_AZURE_URL, DSX_TEST_AZURE_ACCOUNT, DSX_TEST_AZURE_KEY, DSX_TEST_AZURE_CONTAINER (created if missing).
/// Without them the tests skip, unless DSX_REQUIRE_AZURE=1 (set in CI), which makes that a failure.
/// </summary>
internal sealed class AzureStoreUnderTest : IStoreUnderTest
{
    private readonly AzureBlobStore _store;

    private AzureStoreUnderTest(AzureBlobStore store, Uri url)
    {
        _store = store;
        Http = new HttpClient(new SocketsHttpHandler { UseProxy = !url.IsLoopback });
    }

    public IBlobStore Store => _store;

    public string Prefix { get; } = $"conformance/{Guid.NewGuid():N}/";

    public HttpClient Http { get; }

    public TimeProvider Time => TimeProvider.System;

    public int ListPageSize => 100;

    public TimeSpan ShortTicketTtl => TimeSpan.FromSeconds(2);

    public static AzureBlobStoreOptions? OptionsFromEnvironment()
    {
        var url = Environment.GetEnvironmentVariable("DSX_TEST_AZURE_URL");
        if (string.IsNullOrEmpty(url))
        {
            if (Environment.GetEnvironmentVariable("DSX_REQUIRE_AZURE") == "1")
            {
                throw new InvalidOperationException("DSX_REQUIRE_AZURE=1 but no Azure test endpoint is configured (DSX_TEST_AZURE_*).");
            }

            return null;
        }

        return new AzureBlobStoreOptions
        {
            Id = "azure-conformance",
            ServiceUrl = new Uri(url),
            AccountName = Environment.GetEnvironmentVariable("DSX_TEST_AZURE_ACCOUNT") ?? string.Empty,
            AccountKey = Environment.GetEnvironmentVariable("DSX_TEST_AZURE_KEY") ?? string.Empty,
            Container = Environment.GetEnvironmentVariable("DSX_TEST_AZURE_CONTAINER") ?? "datasynx-test",
            ListPageSize = 100,

            // Small blocks so the server-side write path stages many blocks even for the multi-MiB checks.
            BlockBytes = 1024 * 1024,
        };
    }

    public static async Task<IStoreUnderTest> CreateAsync()
    {
        var options = OptionsFromEnvironment();
        if (options is null)
        {
            Assert.Skip("No Azure test endpoint configured (set DSX_TEST_AZURE_* or run in CI).");
        }

        var service = new BlobServiceClient(options.ServiceUrl, new global::Azure.Storage.StorageSharedKeyCredential(options.AccountName, options.AccountKey));
        await service.GetBlobContainerClient(options.Container).CreateIfNotExistsAsync();
        return new AzureStoreUnderTest(new AzureBlobStore(options), options.ServiceUrl!);
    }

    public async Task WaitUntilAsync(DateTimeOffset instant, CancellationToken cancellationToken)
    {
        var wait = instant - DateTimeOffset.UtcNow;
        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, cancellationToken);
        }
    }

    public async ValueTask DisposeAsync()
    {
        var keys = new List<BlobKey>();
        await foreach (var b in _store.ListAsync(Prefix, CancellationToken.None))
        {
            keys.Add(b.Key);
        }

        await Parallel.ForEachAsync(keys, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (k, ct) => await _store.DeleteAsync(k, ct));
        Http.Dispose();
    }
}
