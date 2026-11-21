using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Storage.Blobs;
using DataSynx.Storage.Conformance;
using DataSynx.Testing;
using Google.Cloud.Storage.V1;

namespace DataSynx.Storage.Registry.Tests;

/// <summary>
/// A store exactly as production gets one (F-2.7): defined through <see cref="StoreAdministration"/> (validated, probed,
/// credentials encrypted), assigned through the default storage profile, loaded by the registry from the database, and
/// resolved as a real account's write store. The full conformance suite then runs against that instance.
/// </summary>
internal sealed class RegistryStoreUnderTest : IStoreUnderTest
{
    private readonly RegistryHarness _harness;

    private RegistryStoreUnderTest(RegistryHarness harness, IBlobStore store, int pageSize, bool local, IReadOnlyDictionary<string, string>? gaps)
    {
        _harness = harness;
        Store = store;
        ListPageSize = pageSize;
        Http = new HttpClient(new SocketsHttpHandler { UseProxy = !local });
        EmulatorGaps = gaps ?? new Dictionary<string, string>();
    }

    public IBlobStore Store { get; }

    public string Prefix { get; } = $"conformance/{Guid.NewGuid():N}/";

    public HttpClient Http { get; }

    public TimeProvider Time => TimeProvider.System;

    public int ListPageSize { get; }

    public TimeSpan ShortTicketTtl => TimeSpan.FromSeconds(2);

    public IReadOnlyDictionary<string, string> EmulatorGaps { get; }

    /// <param name="define">Builds the definition (after the file-system host has started, if asked for).</param>
    /// <param name="pageSize">The page size the definition configures.</param>
    /// <param name="local">Whether the endpoint is on this machine (no proxy).</param>
    /// <param name="fileSystemHost">Start the HTTP host that serves file-system stores from the registry.</param>
    /// <param name="gaps">Declared emulator gaps (as in the provider's own conformance class).</param>
    /// <param name="saved">Checks on the saved definition.</param>
    public static async Task<IStoreUnderTest> CreateAsync(Func<RegistryHarness, StoreSpec> define, int pageSize, bool local, bool fileSystemHost = false, IReadOnlyDictionary<string, string>? gaps = null, Action<StoreRecord>? saved = null)
    {
        var h = await RegistryHarness.CreateAsync();
        try
        {
            if (fileSystemHost)
            {
                await h.StartFileSystemHostAsync();
            }

            var spec = define(h);
            await h.AddAsync(spec);
            saved?.Invoke(Assert.Single(await h.Admin.ListAsync(RegistryHarness.Ct)));
            await h.Admin.UpsertProfileAsync("main", "Main", spec.Id, isDefault: true, RegistryHarness.Ct);
            var account = await TestAccounts.InsertAsync(h.Db.DataSource);
            var resolved = await StoreRegistry.ResolveProfileAsync(h.Db.DataSource, account, RegistryHarness.Ct);
            Assert.Equal(("main", spec.Id, "default"), resolved);
            var store = await h.Registry.ResolveWriteStoreAsync(account, RegistryHarness.Ct);
            Assert.Equal(spec.Id, store.Id.Value);
            return new RegistryStoreUnderTest(h, store, pageSize, local, gaps);
        }
        catch
        {
            await h.DisposeAsync();
            throw;
        }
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
        await foreach (var b in Store.ListAsync(Prefix, CancellationToken.None))
        {
            keys.Add(b.Key);
        }

        await Parallel.ForEachAsync(keys, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (k, ct) => await Store.DeleteAsync(k, ct));
        Http.Dispose();
        await _harness.DisposeAsync();
    }

    internal static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;

    internal static void SkipUnlessConfigured(string? marker, string requireVariable, string what)
    {
        if (marker is null)
        {
            if (Env(requireVariable) == "1")
            {
                throw new InvalidOperationException($"{requireVariable}=1 but no {what} test endpoint is configured.");
            }

            Assert.Skip($"No {what} test endpoint configured (run in CI, or set the provider's DSX_TEST_* variables).");
        }
    }
}

/// <summary>The local file system, served over real HTTP by the production endpoint, with the registry as its source.</summary>
public sealed class FileSystemRegistryConformanceTests : BlobStoreConformanceTests
{
    protected override Task<IStoreUnderTest> CreateStoreAsync() =>
        RegistryStoreUnderTest.CreateAsync(h => h.FileSystemSpec("fs-reg"), pageSize: 50, local: true, fileSystemHost: true);
}

/// <summary>S3 (SeaweedFS in CI) through the registry; same DSX_TEST_S3_* variables as the provider's own suite.</summary>
public sealed class S3RegistryConformanceTests : BlobStoreConformanceTests
{
    protected override Task<IStoreUnderTest> CreateStoreAsync()
    {
        var bucket = RegistryStoreUnderTest.Env("DSX_TEST_S3_BUCKET");
        RegistryStoreUnderTest.SkipUnlessConfigured(bucket, "DSX_REQUIRE_S3", "S3");
        var endpoint = RegistryStoreUnderTest.Env("DSX_TEST_S3_ENDPOINT");
        var settings = new JsonObject { ["bucket"] = bucket, ["region"] = RegistryStoreUnderTest.Env("DSX_TEST_S3_REGION") ?? "us-east-1", ["list_page_size"] = 100 };
        if (endpoint is not null)
        {
            // No use_sha256_checksum: the registry discovers whether this S3-compatible store supports it.
            settings["service_url"] = endpoint;
        }

        JsonObject? credentials = RegistryStoreUnderTest.Env("DSX_TEST_S3_ACCESS_KEY") is { } ak
            ? new JsonObject { ["access_key_id"] = ak, ["secret_access_key"] = RegistryStoreUnderTest.Env("DSX_TEST_S3_SECRET_KEY") }
            : null;
        var local = endpoint is not null && new Uri(endpoint) is { } u && (u.IsLoopback || u.Host == "localhost");
        return RegistryStoreUnderTest.CreateAsync(
            _ => new StoreSpec("s3-reg", StoreProvider.S3, settings, credentials),
            100,
            local,
            saved: record =>
            {
                // An S3-compatible store gets its checksum support discovered and recorded; credentials stay out of the settings.
                Assert.Equal(endpoint is not null, record.Settings["use_sha256_checksum"] is not null);
                Assert.Equal(credentials is null ? [] : ["access_key_id", "secret_access_key"], record.CredentialKeys);
                Assert.DoesNotContain("secret", record.Settings.ToJsonString(), StringComparison.Ordinal);
            });
    }
}

/// <summary>Azure Blob (Azurite in CI) through the registry; same DSX_TEST_AZURE_* variables as the provider's own suite.</summary>
public sealed class AzureRegistryConformanceTests : BlobStoreConformanceTests
{
    protected override async Task<IStoreUnderTest> CreateStoreAsync()
    {
        var url = RegistryStoreUnderTest.Env("DSX_TEST_AZURE_URL");
        RegistryStoreUnderTest.SkipUnlessConfigured(url, "DSX_REQUIRE_AZURE", "Azure");
        var account = RegistryStoreUnderTest.Env("DSX_TEST_AZURE_ACCOUNT") ?? string.Empty;
        var key = RegistryStoreUnderTest.Env("DSX_TEST_AZURE_KEY") ?? string.Empty;
        var container = RegistryStoreUnderTest.Env("DSX_TEST_AZURE_CONTAINER") ?? "datasynx-test";
        var service = new BlobServiceClient(new Uri(url!), new global::Azure.Storage.StorageSharedKeyCredential(account, key));
        await service.GetBlobContainerClient(container).CreateIfNotExistsAsync(cancellationToken: RegistryHarness.Ct);
        var settings = new JsonObject { ["service_url"] = url, ["account_name"] = account, ["container"] = container, ["list_page_size"] = 100, ["block_bytes"] = 1024 * 1024 };
        return await RegistryStoreUnderTest.CreateAsync(
            _ => new StoreSpec("azure-reg", StoreProvider.AzureBlob, settings, new JsonObject { ["account_key"] = key }), 100, new Uri(url!).IsLoopback);
    }
}

/// <summary>GCS (fake-gcs-server in CI) through the registry; same DSX_TEST_GCS_* variables and gaps as the provider's own suite.</summary>
public sealed class GcsRegistryConformanceTests : BlobStoreConformanceTests
{
    protected override async Task<IStoreUnderTest> CreateStoreAsync()
    {
        var bucket = RegistryStoreUnderTest.Env("DSX_TEST_GCS_BUCKET");
        RegistryStoreUnderTest.SkipUnlessConfigured(bucket, "DSX_REQUIRE_GCS", "GCS");
        var endpoint = RegistryStoreUnderTest.Env("DSX_TEST_GCS_ENDPOINT") is { } e ? new Uri(e) : null;
        var json = RegistryStoreUnderTest.Env("DSX_TEST_GCS_SA_JSON");
        var settings = new JsonObject { ["bucket"] = bucket, ["list_page_size"] = 100 };
        Dictionary<string, string>? gaps = null;
        if (endpoint is not null)
        {
            json ??= ThrowawayServiceAccount();
            var admin = new StorageClientBuilder { BaseUri = endpoint.GetLeftPart(UriPartial.Authority) + "/storage/v1/", UnauthenticatedAccess = true }.Build();
            try
            {
                await admin.CreateBucketAsync("datasynx-test", bucket, cancellationToken: RegistryHarness.Ct);
            }
            catch (Google.GoogleApiException ex) when (ex.HttpStatusCode == System.Net.HttpStatusCode.Conflict)
            {
                // Already there.
            }

            settings["endpoint"] = endpoint.ToString();
            settings["unauthenticated_server_access"] = true;
            gaps = new Dictionary<string, string>
            {
                [nameof(BlobStoreChecks.TicketsExpire)] = "fake-gcs-server ignores V4 signatures and their expiry",
                [nameof(BlobStoreChecks.UploadTicketRejectsCorruptedBody)] = "fake-gcs-server's signed-URL upload ignores Content-MD5",
            };
        }
        else if (json is null)
        {
            throw new InvalidOperationException("Real GCS runs need DSX_TEST_GCS_SA_JSON.");
        }

        return await RegistryStoreUnderTest.CreateAsync(
            _ => new StoreSpec("gcs-reg", StoreProvider.Gcs, settings, new JsonObject { ["service_account_json"] = json }), 100, endpoint is not null, gaps: gaps);
    }

    /// <summary>A fresh RSA service-account key (the emulator doesn't check signatures; nothing is in the repo).</summary>
    private static string ThrowawayServiceAccount()
    {
        using var rsa = RSA.Create(2048);
        return JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["type"] = "service_account",
            ["project_id"] = "datasynx-test",
            ["private_key_id"] = Guid.NewGuid().ToString("N"),
            ["private_key"] = rsa.ExportPkcs8PrivateKeyPem(),
            ["client_email"] = "datasynx-test@datasynx-test.iam.gserviceaccount.com",
            ["client_id"] = "1",
            ["token_uri"] = "https://oauth2.googleapis.com/token",
        });
    }
}
