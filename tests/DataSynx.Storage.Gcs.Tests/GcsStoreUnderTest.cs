using System.Security.Cryptography;
using System.Text.Json;
using DataSynx.Storage.Conformance;
using Google.Cloud.Storage.V1;

namespace DataSynx.Storage.Gcs.Tests;

/// <summary>
/// A GCS endpoint from the environment:
/// <list type="bullet">
/// <item>Emulator (fake-gcs-server in CI): DSX_TEST_GCS_ENDPOINT, DSX_TEST_GCS_BUCKET (created if missing). A
/// throwaway RSA key is generated per run to sign tickets (the emulator doesn't check signatures).</item>
/// <item>Real GCS (nightly): DSX_TEST_GCS_BUCKET and DSX_TEST_GCS_SA_JSON, with no endpoint and no gaps.</item>
/// </list>
/// Without them the tests skip, unless DSX_REQUIRE_GCS=1 (set in CI), which makes that a failure.
/// </summary>
internal sealed class GcsStoreUnderTest : IStoreUnderTest
{
    private readonly GcsBlobStore _store;

    private GcsStoreUnderTest(GcsBlobStore store, bool emulator)
    {
        _store = store;
        Http = new HttpClient(new SocketsHttpHandler { UseProxy = !emulator });
        EmulatorGaps = emulator
            ? new Dictionary<string, string>
            {
                [nameof(BlobStoreChecks.TicketsExpire)] = "fake-gcs-server ignores V4 signatures and their expiry",
                [nameof(BlobStoreChecks.UploadTicketRejectsCorruptedBody)] = "fake-gcs-server's signed-URL upload ignores Content-MD5",
            }
            : new Dictionary<string, string>();
    }

    public IBlobStore Store => _store;

    public string Prefix { get; } = $"conformance/{Guid.NewGuid():N}/";

    public HttpClient Http { get; }

    public TimeProvider Time => TimeProvider.System;

    public int ListPageSize => 100;

    public TimeSpan ShortTicketTtl => TimeSpan.FromSeconds(2);

    public IReadOnlyDictionary<string, string> EmulatorGaps { get; }

    /// <summary>A throwaway service-account key (fresh RSA key; nothing in the repo).</summary>
    public static (string Json, RSA Key) NewServiceAccount()
    {
        var rsa = RSA.Create(2048);
        var json = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["type"] = "service_account",
            ["project_id"] = "datasynx-test",
            ["private_key_id"] = Guid.NewGuid().ToString("N"),
            ["private_key"] = rsa.ExportPkcs8PrivateKeyPem(),
            ["client_email"] = "datasynx-test@datasynx-test.iam.gserviceaccount.com",
            ["client_id"] = "1",
            ["token_uri"] = "https://oauth2.googleapis.com/token",
        });
        return (json, rsa);
    }

    public static async Task<IStoreUnderTest> CreateAsync()
    {
        var bucket = Environment.GetEnvironmentVariable("DSX_TEST_GCS_BUCKET");
        if (string.IsNullOrEmpty(bucket))
        {
            if (Environment.GetEnvironmentVariable("DSX_REQUIRE_GCS") == "1")
            {
                throw new InvalidOperationException("DSX_REQUIRE_GCS=1 but no GCS test endpoint is configured (DSX_TEST_GCS_*).");
            }

            Assert.Skip("No GCS test endpoint configured (set DSX_TEST_GCS_* or run in CI).");
        }

        var endpoint = Environment.GetEnvironmentVariable("DSX_TEST_GCS_ENDPOINT") is { Length: > 0 } e ? new Uri(e) : null;
        var json = Environment.GetEnvironmentVariable("DSX_TEST_GCS_SA_JSON");
        if (endpoint is not null)
        {
            json ??= NewServiceAccount().Json;
            var admin = new StorageClientBuilder { BaseUri = endpoint.GetLeftPart(UriPartial.Authority) + "/storage/v1/", UnauthenticatedAccess = true }.Build();
            try
            {
                await admin.CreateBucketAsync("datasynx-test", bucket);
            }
            catch (Google.GoogleApiException ex) when (ex.HttpStatusCode == System.Net.HttpStatusCode.Conflict)
            {
                // Already there.
            }
        }
        else if (string.IsNullOrEmpty(json))
        {
            throw new InvalidOperationException("Real GCS runs need DSX_TEST_GCS_SA_JSON.");
        }

        var store = new GcsBlobStore(new GcsBlobStoreOptions
        {
            Id = "gcs-conformance",
            Bucket = bucket,
            ServiceAccountJson = json,
            Endpoint = endpoint,
            UnauthenticatedServerAccess = endpoint is not null,
            ListPageSize = 100,
        });
        return new GcsStoreUnderTest(store, endpoint is not null);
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
        _store.Dispose();
    }
}
