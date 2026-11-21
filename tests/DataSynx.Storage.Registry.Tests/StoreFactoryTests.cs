using System.Text.Json.Nodes;
using DataSynx.Storage.Azure;
using DataSynx.Storage.FileSystem;
using DataSynx.Storage.Gcs;
using DataSynx.Storage.S3;

namespace DataSynx.Storage.Registry.Tests;

/// <summary>Definitions are strict and their errors never echo a value (no database needed).</summary>
public sealed class StoreFactoryTests
{
    private const string Canary = "dsx-canary-secret-value-1234567890";

    private static StoreSpec Fs(JsonObject? settings = null, JsonObject? creds = null, string id = "fs-1") => new(
        id,
        StoreProvider.FileSystem,
        settings ?? new JsonObject { ["root"] = "/tmp/x", ["public_base_url"] = "http://127.0.0.1:1/" },
        creds ?? new JsonObject { ["signing_key"] = RegistryHarness.NewSigningKey() });

    private static StoreConfigurationException Refused(StoreSpec spec)
    {
        var e = Assert.Throws<StoreConfigurationException>(() => StoreFactory.Validate(spec));
        Assert.DoesNotContain(Canary, e.Message, StringComparison.Ordinal);
        return e;
    }

    [Fact]
    public void Builds_each_provider_from_its_snake_case_definition()
    {
        var time = TimeProvider.System;
        using (var s3 = (S3BlobStore)StoreFactory.Build(new StoreSpec("s3-1", StoreProvider.S3, new JsonObject { ["bucket"] = "b", ["service_url"] = "http://127.0.0.1:1", ["force_path_style"] = true, ["use_sha256_checksum"] = false, ["max_ticket_ttl_seconds"] = 600, ["list_page_size"] = 10, ["key_prefix"] = "p/" }, new JsonObject { ["access_key_id"] = "a", ["secret_access_key"] = "b" }), time))
        {
            Assert.Equal("s3-1", s3.Id.Value);
        }

        Assert.IsType<AzureBlobStore>(StoreFactory.Build(new StoreSpec("az-1", StoreProvider.AzureBlob, new JsonObject { ["service_url"] = "http://127.0.0.1:1/devstoreaccount1", ["account_name"] = "devstoreaccount1", ["container"] = "c", ["block_bytes"] = 1048576 }, new JsonObject { ["account_key"] = Convert.ToBase64String(new byte[64]) }), time));
        using (var gcs = (GcsBlobStore)StoreFactory.Build(new StoreSpec("gcs-1", StoreProvider.Gcs, new JsonObject { ["bucket"] = "b", ["endpoint"] = "http://127.0.0.1:1", ["unauthenticated_server_access"] = true }, new JsonObject { ["service_account_json"] = ServiceAccountJson() }), time))
        {
            Assert.Equal("gcs-1", gcs.Id.Value);
        }

        Assert.IsType<FileSystemBlobStore>(StoreFactory.Build(Fs(), time));

        // S3 without credentials uses the host's credential chain (keyless AWS, F-2.9).
        using var keyless = (S3BlobStore)StoreFactory.Build(new StoreSpec("s3-2", StoreProvider.S3, new JsonObject { ["bucket"] = "b", ["region"] = "eu-north-1" }, null), time);
        Assert.Equal("s3-2", keyless.Id.Value);
    }

    [Fact]
    public void Unknown_settings_and_credentials_are_refused()
    {
        Assert.Contains("'bukket'", Refused(Fs(new JsonObject { ["root"] = "/tmp/x", ["public_base_url"] = "http://127.0.0.1:1/", ["bukket"] = Canary })).Message, StringComparison.Ordinal);
        Assert.Contains("'token'", Refused(Fs(creds: new JsonObject { ["signing_key"] = RegistryHarness.NewSigningKey(), ["token"] = Canary })).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_secret_in_the_plain_settings_is_refused_without_echoing_it()
    {
        var e = Refused(new StoreSpec("s3-1", StoreProvider.S3, new JsonObject { ["bucket"] = "b", ["secret_access_key"] = Canary }, null));
        Assert.Contains("put it in the credentials, not the settings", e.Message, StringComparison.Ordinal);
        Refused(Fs(new JsonObject { ["root"] = "/tmp/x", ["public_base_url"] = "http://127.0.0.1:1/", ["signing_key"] = Canary }));
    }

    [Fact]
    public void Missing_required_fields_are_named()
    {
        Assert.Contains("'root'", Refused(Fs(new JsonObject { ["public_base_url"] = "http://127.0.0.1:1/" })).Message, StringComparison.Ordinal);
        Assert.Contains("'public_base_url'", Refused(Fs(new JsonObject { ["root"] = "/tmp/x" })).Message, StringComparison.Ordinal);
        Assert.Contains("'signing_key'", Refused(Fs(creds: [])).Message, StringComparison.Ordinal);
        Assert.Contains("'bucket'", Refused(new StoreSpec("s3-1", StoreProvider.S3, [], null)).Message, StringComparison.Ordinal);
        Assert.Contains("'account_key'", Refused(new StoreSpec("az-1", StoreProvider.AzureBlob, new JsonObject { ["service_url"] = "http://127.0.0.1:1/a", ["account_name"] = "a", ["container"] = "c" }, null)).Message, StringComparison.Ordinal);
        Assert.Contains("'service_account_json'", Refused(new StoreSpec("gcs-1", StoreProvider.Gcs, new JsonObject { ["bucket"] = "b" }, null)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Wrong_types_are_refused_without_echoing_the_value()
    {
        Assert.Contains("true or false", Refused(new StoreSpec("s3-1", StoreProvider.S3, new JsonObject { ["bucket"] = "b", ["force_path_style"] = Canary }, null)).Message, StringComparison.Ordinal);
        Assert.Contains("positive whole number", Refused(new StoreSpec("s3-1", StoreProvider.S3, new JsonObject { ["bucket"] = "b", ["list_page_size"] = -5 }, null)).Message, StringComparison.Ordinal);
        Assert.Contains("a string", Refused(new StoreSpec("s3-1", StoreProvider.S3, new JsonObject { ["bucket"] = 7 }, null)).Message, StringComparison.Ordinal);
        Assert.Contains("http(s) URL", Refused(Fs(new JsonObject { ["root"] = "/tmp/x", ["public_base_url"] = "ftp://" + Canary })).Message, StringComparison.Ordinal);
        Assert.Contains("a smaller number", Refused(new StoreSpec("s3-1", StoreProvider.S3, new JsonObject { ["bucket"] = "b", ["list_page_size"] = 1L << 40 }, null)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void One_is_the_smallest_number_accepted()
    {
        StoreFactory.Validate(new StoreSpec("s3-1", StoreProvider.S3, new JsonObject { ["bucket"] = "b", ["list_page_size"] = 1 }, null));
        Refused(new StoreSpec("s3-1", StoreProvider.S3, new JsonObject { ["bucket"] = "b", ["list_page_size"] = 0 }, null));
        Refused(new StoreSpec("s3-1", StoreProvider.S3, new JsonObject { ["bucket"] = "b", ["list_page_size"] = 1.5 }, null));
    }

    [Fact]
    public void Half_a_pair_of_S3_keys_is_refused()
    {
        Assert.Contains("both", Refused(new StoreSpec("s3-1", StoreProvider.S3, new JsonObject { ["bucket"] = "b" }, new JsonObject { ["access_key_id"] = Canary })).Message, StringComparison.Ordinal);
        Refused(new StoreSpec("s3-1", StoreProvider.S3, new JsonObject { ["bucket"] = "b" }, new JsonObject { ["secret_access_key"] = Canary }));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Upper")]
    [InlineData("1starts-with-digit")]
    [InlineData("has_underscore")]
    public void Bad_store_ids_are_refused(string id) => Refused(Fs(id: id));

    [Fact]
    public void Provider_validation_errors_become_configuration_errors_without_the_value()
    {
        // Validation is about shape; the provider checks the rest when the store is built (before any probe), and the
        // factory reports that as a configuration error too.
        var shortKey = Fs(creds: new JsonObject { ["signing_key"] = Convert.ToBase64String("short"u8.ToArray()) });
        StoreFactory.Validate(shortKey);
        var e = Assert.Throws<StoreConfigurationException>(() => StoreFactory.Build(shortKey, TimeProvider.System));
        Assert.Contains("at least 32 bytes", e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("(Parameter", e.Message, StringComparison.Ordinal);
        Assert.Throws<StoreConfigurationException>(() => StoreFactory.Validate(new StoreSpec("x-1", (StoreProvider)99, [], null)));
    }

    internal static string ServiceAccountJson()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        return new JsonObject
        {
            ["type"] = "service_account",
            ["project_id"] = "p",
            ["private_key_id"] = "k",
            ["private_key"] = rsa.ExportPkcs8PrivateKeyPem(),
            ["client_email"] = "x@p.iam.gserviceaccount.com",
            ["client_id"] = "1",
            ["token_uri"] = "https://oauth2.googleapis.com/token",
        }.ToJsonString();
    }
}
