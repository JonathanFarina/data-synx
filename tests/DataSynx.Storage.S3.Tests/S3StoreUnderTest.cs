using DataSynx.Storage.Conformance;

namespace DataSynx.Storage.S3.Tests;

/// <summary>
/// A real S3 endpoint from the environment (SeaweedFS in CI, D-33; a real AWS bucket nightly):
/// DSX_TEST_S3_ENDPOINT (omit for AWS), DSX_TEST_S3_BUCKET, DSX_TEST_S3_REGION, DSX_TEST_S3_ACCESS_KEY,
/// DSX_TEST_S3_SECRET_KEY. Without them the tests skip, unless DSX_REQUIRE_S3=1 (set in CI), which makes
/// a missing endpoint a failure so CI can never pass by skipping.
/// </summary>
internal sealed class S3StoreUnderTest : IStoreUnderTest
{
    private readonly S3BlobStore _store;

    private S3StoreUnderTest(S3BlobStore store) => _store = store;

    public IBlobStore Store => _store;

    public string Prefix { get; } = $"conformance/{Guid.NewGuid():N}/";

    public HttpClient Http { get; } = new(new SocketsHttpHandler { UseProxy = !IsLocal(Endpoint) });

    public TimeProvider Time => TimeProvider.System;

    public int ListPageSize => 100;

    public TimeSpan ShortTicketTtl => TimeSpan.FromSeconds(2);

    private static Uri? Endpoint => Environment.GetEnvironmentVariable("DSX_TEST_S3_ENDPOINT") is { Length: > 0 } e ? new Uri(e) : null;

    public static S3StoreOptions? OptionsFromEnvironment()
    {
        var bucket = Environment.GetEnvironmentVariable("DSX_TEST_S3_BUCKET");
        if (string.IsNullOrEmpty(bucket))
        {
            if (Environment.GetEnvironmentVariable("DSX_REQUIRE_S3") == "1")
            {
                throw new InvalidOperationException("DSX_REQUIRE_S3=1 but no S3 test endpoint is configured (DSX_TEST_S3_BUCKET etc.).");
            }

            return null;
        }

        return new S3StoreOptions
        {
            Id = "s3-conformance",
            Bucket = bucket,
            ServiceUrl = Endpoint,
            Region = Environment.GetEnvironmentVariable("DSX_TEST_S3_REGION") ?? "us-east-1",
            AccessKeyId = Environment.GetEnvironmentVariable("DSX_TEST_S3_ACCESS_KEY"),
            SecretAccessKey = Environment.GetEnvironmentVariable("DSX_TEST_S3_SECRET_KEY"),
            UseSha256Checksum = Environment.GetEnvironmentVariable("DSX_TEST_S3_SHA256") switch
            {
                "1" => true,
                "0" => false,
                _ => null,
            },
            ListPageSize = 100,
        };
    }

    public static Task<IStoreUnderTest> CreateAsync()
    {
        var options = OptionsFromEnvironment();
        if (options is null)
        {
            Assert.Skip("No S3 test endpoint configured (set DSX_TEST_S3_* or run in CI).");
        }

        return Task.FromResult<IStoreUnderTest>(new S3StoreUnderTest(new S3BlobStore(options)));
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
        // Leave the shared bucket tidy.
        var keys = new List<BlobKey>();
        await foreach (var b in _store.ListAsync(Prefix, CancellationToken.None))
        {
            keys.Add(b.Key);
        }

        await Parallel.ForEachAsync(keys, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (k, ct) => await _store.DeleteAsync(k, ct));
        Http.Dispose();
        _store.Dispose();
    }

    private static bool IsLocal(Uri? u) => u is not null && (u.IsLoopback || u.Host == "localhost");
}
