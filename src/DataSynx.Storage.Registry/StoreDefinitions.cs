using System.Text.Json.Nodes;
using DataSynx.Storage.Azure;
using DataSynx.Storage.FileSystem;
using DataSynx.Storage.Gcs;
using DataSynx.Storage.S3;

namespace DataSynx.Storage.Registry;

/// <summary>Store providers (stored as numbers; never renumber).</summary>
public enum StoreProvider : short
{
    /// <summary>AWS S3 or an S3-compatible store (SeaweedFS, Ceph RGW, MinIO…).</summary>
    S3 = 1,

    /// <summary>Azure Blob Storage.</summary>
    AzureBlob = 2,

    /// <summary>Google Cloud Storage.</summary>
    Gcs = 3,

    /// <summary>A directory served through the API (development and self-hosting).</summary>
    FileSystem = 4,
}

/// <summary>A store's definition as an admin enters it: plain settings and secret credentials, both JSON objects.</summary>
/// <param name="Id">Store ID.</param>
/// <param name="Provider">Provider.</param>
/// <param name="Settings">Non-secret settings (snake_case keys; see <see cref="StoreFactory"/>).</param>
/// <param name="Credentials">Secret settings, or null for none (S3 with the host's workload identity).</param>
public sealed record StoreSpec(string Id, StoreProvider Provider, JsonObject Settings, JsonObject? Credentials);

/// <summary>A store definition that can't be used. The message names the field, never a secret value.</summary>
public sealed class StoreConfigurationException(string message) : Exception(message);

/// <summary>
/// Builds a live <see cref="IBlobStore"/> from a <see cref="StoreSpec"/>. Settings and credentials are strict: unknown
/// keys are refused (a typo shouldn't silently leave a store misconfigured), and so are secrets put in the plain
/// settings.
/// <list type="table">
/// <item><term>S3</term><description>settings <c>bucket</c>*, <c>region</c>, <c>service_url</c>, <c>force_path_style</c>,
/// <c>key_prefix</c>, <c>use_sha256_checksum</c>, <c>max_ticket_ttl_seconds</c>, <c>list_page_size</c>; credentials
/// <c>access_key_id</c> + <c>secret_access_key</c>, or none to use the host's credential chain.</description></item>
/// <item><term>Azure Blob</term><description>settings <c>service_url</c>*, <c>account_name</c>*, <c>container</c>*,
/// <c>key_prefix</c>, <c>max_ticket_ttl_seconds</c>, <c>list_page_size</c>, <c>block_bytes</c>; credentials
/// <c>account_key</c>*.</description></item>
/// <item><term>GCS</term><description>settings <c>bucket</c>*, <c>endpoint</c>, <c>unauthenticated_server_access</c>
/// (emulators only), <c>key_prefix</c>, <c>max_ticket_ttl_seconds</c>, <c>list_page_size</c>; credentials
/// <c>service_account_json</c>*.</description></item>
/// <item><term>File system</term><description>settings <c>root</c>*, <c>public_base_url</c>*, <c>max_ticket_ttl_seconds</c>,
/// <c>max_object_bytes</c>; credentials <c>signing_key</c>* (base64, ≥ 32 bytes).</description></item>
/// </list>
/// * required.
/// </summary>
public static class StoreFactory
{
    private static readonly Dictionary<StoreProvider, (string[] Settings, string[] Credentials)> Allowed = new()
    {
        [StoreProvider.S3] = (["bucket", "region", "service_url", "force_path_style", "key_prefix", "use_sha256_checksum", "max_ticket_ttl_seconds", "list_page_size"], ["access_key_id", "secret_access_key"]),
        [StoreProvider.AzureBlob] = (["service_url", "account_name", "container", "key_prefix", "max_ticket_ttl_seconds", "list_page_size", "block_bytes"], ["account_key"]),
        [StoreProvider.Gcs] = (["bucket", "endpoint", "unauthenticated_server_access", "key_prefix", "max_ticket_ttl_seconds", "list_page_size"], ["service_account_json"]),
        [StoreProvider.FileSystem] = (["root", "public_base_url", "max_ticket_ttl_seconds", "max_object_bytes"], ["signing_key"]),
    };

    /// <summary>Checks a definition without building anything (keys, required fields, types).</summary>
    public static void Validate(StoreSpec spec) => Build(spec, TimeProvider.System, validateOnly: true)?.DisposeIfNeeded();

    /// <summary>Builds the store.</summary>
    /// <exception cref="StoreConfigurationException">The definition isn't usable.</exception>
    public static IBlobStore Build(StoreSpec spec, TimeProvider time) => Build(spec, time, validateOnly: false)!;

    private static IBlobStore? Build(StoreSpec spec, TimeProvider time, bool validateOnly)
    {
        ArgumentNullException.ThrowIfNull(spec);
        try
        {
            _ = new StoreId(spec.Id);
        }
        catch (ArgumentException e)
        {
            throw new StoreConfigurationException(e.Message.Split(" (Parameter", 2)[0]);
        }

        if (!Allowed.TryGetValue(spec.Provider, out var allowed))
        {
            throw new StoreConfigurationException("Unknown provider.");
        }

        foreach (var key in spec.Settings.Select(p => p.Key))
        {
            if (allowed.Credentials.Contains(key, StringComparer.Ordinal))
            {
                throw new StoreConfigurationException($"'{key}' is secret: put it in the credentials, not the settings.");
            }

            if (!allowed.Settings.Contains(key, StringComparer.Ordinal))
            {
                throw new StoreConfigurationException($"Unknown setting '{key}' for this provider.");
            }
        }

        foreach (var key in spec.Credentials?.Select(p => p.Key) ?? [])
        {
            if (!allowed.Credentials.Contains(key, StringComparer.Ordinal))
            {
                throw new StoreConfigurationException($"Unknown credential '{key}' for this provider.");
            }
        }

        var s = new Reader(spec.Settings, "setting");
        var c = new Reader(spec.Credentials ?? [], "credential");
        try
        {
            IBlobStore? store = spec.Provider switch
            {
                StoreProvider.S3 => BuildS3(spec.Id, s, c, time, validateOnly),
                StoreProvider.AzureBlob => validateOnly ? Check(BuildAzureOptions(spec.Id, s, c)) : new AzureBlobStore(BuildAzureOptions(spec.Id, s, c), time),
                StoreProvider.Gcs => validateOnly ? Check(BuildGcsOptions(spec.Id, s, c)) : new GcsBlobStore(BuildGcsOptions(spec.Id, s, c), time),
                _ => validateOnly ? Check(BuildFsOptions(spec.Id, s, c)) : new FileSystemBlobStore(BuildFsOptions(spec.Id, s, c), time),
            };
            return store;
        }
        catch (StoreConfigurationException)
        {
            throw;
        }
        catch (Exception e) when (e is ArgumentException or FormatException or InvalidOperationException or UriFormatException)
        {
            // Provider constructors validate their options; their messages describe fields, not secret values.
            throw new StoreConfigurationException("The provider rejected these settings: " + e.Message.Split(" (Parameter", 2)[0]);
        }
    }

    private static IBlobStore? Check<T>(T options)
    {
        _ = options;
        return null;
    }

    private static void DisposeIfNeeded(this IBlobStore store) => (store as IDisposable)?.Dispose();

    private static S3BlobStore? BuildS3(string id, Reader s, Reader c, TimeProvider time, bool validateOnly)
    {
        var accessKey = c.String("access_key_id");
        var secretKey = c.String("secret_access_key");
        if ((accessKey is null) != (secretKey is null))
        {
            throw new StoreConfigurationException("Give both access_key_id and secret_access_key, or neither (to use the host's credential chain).");
        }

        var options = new S3StoreOptions
        {
            Id = id,
            Bucket = s.Required("bucket"),
            Region = s.String("region") ?? "us-east-1",
            ServiceUrl = s.Uri("service_url"),
            ForcePathStyle = s.Bool("force_path_style"),
            KeyPrefix = s.String("key_prefix") ?? string.Empty,
            UseSha256Checksum = s.Bool("use_sha256_checksum"),
            MaxTicketTtl = s.Seconds("max_ticket_ttl_seconds") ?? TimeSpan.FromHours(12),
            ListPageSize = s.Int("list_page_size") ?? 1000,
            AccessKeyId = accessKey,
            SecretAccessKey = secretKey,
        };
        return validateOnly ? null : new S3BlobStore(options, time);
    }

    private static AzureBlobStoreOptions BuildAzureOptions(string id, Reader s, Reader c) => new()
    {
        Id = id,
        ServiceUrl = s.Uri("service_url") ?? throw new StoreConfigurationException("The setting 'service_url' is required."),
        AccountName = s.Required("account_name"),
        Container = s.Required("container"),
        KeyPrefix = s.String("key_prefix") ?? string.Empty,
        MaxTicketTtl = s.Seconds("max_ticket_ttl_seconds") ?? TimeSpan.FromHours(12),
        ListPageSize = s.Int("list_page_size") ?? 1000,
        BlockBytes = s.Int("block_bytes") ?? 8 * 1024 * 1024,
        AccountKey = c.Required("account_key"),
    };

    private static GcsBlobStoreOptions BuildGcsOptions(string id, Reader s, Reader c) => new()
    {
        Id = id,
        Bucket = s.Required("bucket"),
        Endpoint = s.Uri("endpoint"),
        UnauthenticatedServerAccess = s.Bool("unauthenticated_server_access") ?? false,
        KeyPrefix = s.String("key_prefix") ?? string.Empty,
        MaxTicketTtl = s.Seconds("max_ticket_ttl_seconds") ?? TimeSpan.FromHours(12),
        ListPageSize = s.Int("list_page_size") ?? 1000,
        ServiceAccountJson = c.Required("service_account_json"),
    };

    private static FileSystemStoreOptions BuildFsOptions(string id, Reader s, Reader c) => new()
    {
        Id = id,
        Root = s.Required("root"),
        PublicBaseUrl = s.Uri("public_base_url") ?? throw new StoreConfigurationException("The setting 'public_base_url' is required."),
        MaxTicketTtl = s.Seconds("max_ticket_ttl_seconds") ?? TimeSpan.FromHours(12),
        MaxObjectBytes = s.Long("max_object_bytes") ?? 5L * 1024 * 1024 * 1024,
        SigningKey = c.Required("signing_key"),
    };

    /// <summary>Typed reads from a JSON object, with errors that name the field and never echo a value.</summary>
    private sealed class Reader(JsonObject o, string kind)
    {
        public string? String(string key) => o[key] switch
        {
            null => null,
            JsonValue v when v.TryGetValue<string>(out var s) => s.Length == 0 ? null : s,
            _ => throw Bad(key, "a string"),
        };

        public string Required(string key) => String(key) ?? throw new StoreConfigurationException($"The {kind} '{key}' is required.");

        public bool? Bool(string key) => o[key] switch
        {
            null => null,
            JsonValue v when v.TryGetValue<bool>(out var b) => b,
            _ => throw Bad(key, "true or false"),
        };

        public long? Long(string key) => o[key] switch
        {
            null => null,
            // Any JSON number (parsed, or built in code from an int/long): a whole number written without a fraction.
            JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.Number
                && long.TryParse(v.ToJsonString(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n > 0 => n,
            _ => throw Bad(key, "a positive whole number"),
        };

        public int? Int(string key) => Long(key) is { } n ? (n <= int.MaxValue ? (int)n : throw Bad(key, "a smaller number")) : null;

        public TimeSpan? Seconds(string key) => Long(key) is { } n ? TimeSpan.FromSeconds(n) : null;

        public Uri? Uri(string key) => String(key) is { } s
            ? (System.Uri.TryCreate(s, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? u : throw Bad(key, "an absolute http(s) URL"))
            : null;

        private StoreConfigurationException Bad(string key, string what) => new($"The {kind} '{key}' must be {what}.");
    }
}
