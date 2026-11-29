using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DataSynx.Core.Crypto;
using DataSynx.Secrets;
using Google.Apis.Auth.OAuth2;

namespace DataSynx.Secrets.Adapters.Gcp;

/// <summary>Settings for <see cref="GcpKmsKeyProvider"/>.</summary>
public sealed class GcpKmsKeyProviderOptions
{
    /// <summary>The key: <c>projects/&lt;p&gt;/locations/&lt;l&gt;/keyRings/&lt;r&gt;/cryptoKeys/&lt;k&gt;</c>, a symmetric encrypt/decrypt key.</summary>
    public required string KeyName { get; init; }

    /// <summary>A different endpoint (a private one, or a fake in tests).</summary>
    public Uri Endpoint { get; init; } = new("https://cloudkms.googleapis.com/");
}

/// <summary>
/// Master keys in Google Cloud KMS (F-2.10). The key never leaves Cloud KMS: data keys are sent to <c>encrypt</c> and
/// <c>decrypt</c> with the secret's purpose as additional authenticated data, and every request and reply carries a
/// CRC32C that both sides check. Credentials are Application Default Credentials (an attached service account, GKE
/// Workload Identity, or <c>GOOGLE_APPLICATION_CREDENTIALS</c>); they need
/// <c>roles/cloudkms.cryptoKeyEncrypterDecrypter</c> on the key. Rotating the key in Cloud KMS needs nothing here.
/// </summary>
public sealed partial class GcpKmsKeyProvider : IServerKeyProvider, IDisposable
{
    private const string Scope = "https://www.googleapis.com/auth/cloudkms";
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly HttpClient _http;
    private readonly Func<CancellationToken, Task<string>> _token;

    /// <summary>Connects with Application Default Credentials.</summary>
    public GcpKmsKeyProvider(GcpKmsKeyProviderOptions options)
        : this(options, new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }), DefaultToken())
    {
    }

    /// <summary>Uses <paramref name="http"/> and <paramref name="token"/> (tests).</summary>
    public GcpKmsKeyProvider(GcpKmsKeyProviderOptions options, HttpClient http, Func<CancellationToken, Task<string>> token)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!KeyPattern().IsMatch(options.KeyName ?? string.Empty))
        {
            throw new ArgumentException("The Cloud KMS key must be projects/<project>/locations/<location>/keyRings/<ring>/cryptoKeys/<key>.");
        }

        _http = http ?? throw new ArgumentNullException(nameof(http));
        _http.BaseAddress = new Uri(options.Endpoint.ToString().TrimEnd('/') + "/v1/");
        _http.Timeout = TimeSpan.FromSeconds(30);
        _token = token ?? throw new ArgumentNullException(nameof(token));
        ActiveKeyId = options.KeyName!;
    }

    /// <inheritdoc />
    public string Name => "gcp-kms";

    /// <inheritdoc />
    public string ActiveKeyId { get; }

    /// <inheritdoc />
    public bool Owns(string keyId) => keyId == ActiveKeyId;

    /// <inheritdoc />
    public async ValueTask<WrappedDataKey> WrapAsync(SecretBytes dataKey, string context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dataKey);
        var aad = KeyProviderSupport.Aad(context);
        var request = new KmsRequest
        {
            Plaintext = Convert.ToBase64String(dataKey.Span),
            PlaintextCrc32C = Crc32C.Of(dataKey.Span).ToString(System.Globalization.CultureInfo.InvariantCulture),
            AdditionalAuthenticatedData = Convert.ToBase64String(aad),
            AdditionalAuthenticatedDataCrc32C = Crc32C.Of(aad).ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        var reply = await SendAsync("encrypt", request, cancellationToken).ConfigureAwait(false);
        byte[] ciphertext;
        try
        {
            ciphertext = Convert.FromBase64String(reply.Ciphertext ?? string.Empty);
        }
        catch (FormatException e)
        {
            throw new ServerSecretException("Cloud KMS's encrypt reply had no ciphertext.", e);
        }

        if (reply.VerifiedPlaintextCrc32C != true || reply.VerifiedAdditionalAuthenticatedDataCrc32C != true
            || ciphertext.Length == 0 || !Matches(reply.CiphertextCrc32C, ciphertext)
            || reply.Name is not { } version || !version.StartsWith(ActiveKeyId + "/cryptoKeyVersions/", StringComparison.Ordinal))
        {
            throw new ServerSecretException("Cloud KMS's encrypt reply failed its integrity checks; nothing was stored.");
        }

        return new WrappedDataKey(ActiveKeyId, ciphertext);
    }

    /// <inheritdoc />
    public async ValueTask<SecretBytes> UnwrapAsync(WrappedDataKey wrapped, string context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(wrapped);
        if (!Owns(wrapped.KeyId))
        {
            throw new ServerSecretException($"Data key was wrapped by Cloud KMS key '{wrapped.KeyId}', but '{ActiveKeyId}' is configured.");
        }

        var aad = KeyProviderSupport.Aad(context);
        var request = new KmsRequest
        {
            Ciphertext = Convert.ToBase64String(wrapped.Ciphertext),
            CiphertextCrc32C = Crc32C.Of(wrapped.Ciphertext).ToString(System.Globalization.CultureInfo.InvariantCulture),
            AdditionalAuthenticatedData = Convert.ToBase64String(aad),
            AdditionalAuthenticatedDataCrc32C = Crc32C.Of(aad).ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        var reply = await SendAsync("decrypt", request, cancellationToken).ConfigureAwait(false);
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(reply.Plaintext ?? string.Empty);
        }
        catch (FormatException e)
        {
            throw new ServerSecretException("Cloud KMS's decrypt reply wasn't a data key.", e);
        }

        try
        {
            if (bytes.Length != KeyProviderSupport.DataKeyBytes || !Matches(reply.PlaintextCrc32C, bytes))
            {
                throw new ServerSecretException("Cloud KMS's decrypt reply wasn't a data key, or arrived damaged.");
            }

            return SecretBytes.CopyOf(bytes);
        }
        finally
        {
            Array.Clear(bytes);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _http.Dispose();

    /// <inheritdoc />
    public override string ToString() => $"GcpKmsKeyProvider(key={ActiveKeyId})";

    private static bool Matches(string? crc, ReadOnlySpan<byte> data) =>
        long.TryParse(crc, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value) && value == Crc32C.Of(data);

    private async Task<KmsReply> SendAsync(string operation, KmsRequest body, CancellationToken ct)
    {
        string token;
        try
        {
            token = await _token(ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or HttpRequestException or Google.Apis.Auth.OAuth2.Responses.TokenResponseException)
        {
            throw new ServerSecretException($"Can't get Google credentials for Cloud KMS key '{ActiveKeyId}' ({e.GetType().Name}).", e);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{ActiveKeyId}:{operation}") { Content = JsonContent.Create(body, options: Json) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        HttpResponseMessage reply;
        try
        {
            reply = await _http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw new ServerSecretException($"Can't reach Cloud KMS ({e.HttpRequestError}).", e);
        }

        using (reply)
        {
            if (reply.StatusCode == HttpStatusCode.BadRequest && operation == "decrypt")
            {
                // Cloud KMS answers a wrong AAD or a damaged ciphertext alike: "Decryption failed".
                throw new ServerSecretException("Data key failed authentication (wrong purpose, or tampered).");
            }

            if (!reply.IsSuccessStatusCode)
            {
                string? status = null;
                try
                {
                    status = (await reply.Content.ReadFromJsonAsync<KmsError>(ct).ConfigureAwait(false))?.Error?.Status;
                }
                catch (JsonException)
                {
                }

                throw new ServerSecretException($"Cloud KMS refused to {operation} with key '{ActiveKeyId}' (HTTP {(int)reply.StatusCode}{(status is null ? string.Empty : ", " + status)}).");
            }

            return await reply.Content.ReadFromJsonAsync<KmsReply>(ct).ConfigureAwait(false) ?? throw new ServerSecretException($"Cloud KMS's {operation} reply was empty.");
        }
    }

    private static Func<CancellationToken, Task<string>> DefaultToken()
    {
        var credential = new Lazy<Task<ITokenAccess>>(async () => (await GoogleCredential.GetApplicationDefaultAsync().ConfigureAwait(false)).CreateScoped(Scope));
        return async ct => await (await credential.Value.ConfigureAwait(false)).GetAccessTokenForRequestAsync(cancellationToken: ct).ConfigureAwait(false);
    }

    [GeneratedRegex("^projects/[a-z][a-z0-9-]{4,62}/locations/[a-z0-9-]{1,63}/keyRings/[A-Za-z0-9_-]{1,63}/cryptoKeys/[A-Za-z0-9_-]{1,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();

    // Cloud KMS's JSON encodes int64 CRCs as strings.
    private sealed class KmsRequest
    {
        [JsonPropertyName("plaintext")]
        public string? Plaintext { get; init; }

        [JsonPropertyName("plaintextCrc32c")]
        public string? PlaintextCrc32C { get; init; }

        [JsonPropertyName("ciphertext")]
        public string? Ciphertext { get; init; }

        [JsonPropertyName("ciphertextCrc32c")]
        public string? CiphertextCrc32C { get; init; }

        [JsonPropertyName("additionalAuthenticatedData")]
        public string? AdditionalAuthenticatedData { get; init; }

        [JsonPropertyName("additionalAuthenticatedDataCrc32c")]
        public string? AdditionalAuthenticatedDataCrc32C { get; init; }
    }

    private sealed class KmsReply
    {
        [JsonPropertyName("name")]
        public string? Name { get; init; }

        [JsonPropertyName("ciphertext")]
        public string? Ciphertext { get; init; }

        [JsonPropertyName("ciphertextCrc32c")]
        public string? CiphertextCrc32C { get; init; }

        [JsonPropertyName("plaintext")]
        public string? Plaintext { get; init; }

        [JsonPropertyName("plaintextCrc32c")]
        public string? PlaintextCrc32C { get; init; }

        [JsonPropertyName("verifiedPlaintextCrc32c")]
        public bool? VerifiedPlaintextCrc32C { get; init; }

        [JsonPropertyName("verifiedAdditionalAuthenticatedDataCrc32c")]
        public bool? VerifiedAdditionalAuthenticatedDataCrc32C { get; init; }
    }

    private sealed class KmsError
    {
        [JsonPropertyName("error")]
        public KmsErrorBody? Error { get; init; }
    }

    private sealed class KmsErrorBody
    {
        [JsonPropertyName("status")]
        public string? Status { get; init; }
    }
}
