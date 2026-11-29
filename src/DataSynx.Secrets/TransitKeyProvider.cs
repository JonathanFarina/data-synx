using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DataSynx.Core.Crypto;

namespace DataSynx.Secrets;

/// <summary>Settings for <see cref="TransitKeyProvider"/>.</summary>
public sealed class TransitKeyProviderOptions
{
    /// <summary>The server, e.g. <c>https://vault.internal:8200</c>.</summary>
    public required Uri Address { get; init; }

    /// <summary>Where the Transit engine is mounted.</summary>
    public string Mount { get; init; } = "transit";

    /// <summary>The Transit key's name. It must be an AEAD key (<c>aes256-gcm96</c>, the default type), not derived.</summary>
    public required string Key { get; init; }

    /// <summary>A token, inline. Prefer <see cref="TokenFile"/>.</summary>
    public string? Token { get; init; }

    /// <summary>
    /// A file holding the token, re-read whenever the server refuses it: what a Vault or OpenBao Agent sidecar keeps
    /// fresh (Kubernetes, AppRole or cloud auth), so this host never holds a long-lived token.
    /// </summary>
    public string? TokenFile { get; init; }

    /// <summary>A namespace (Vault Enterprise, OpenBao namespaces).</summary>
    public string? Namespace { get; init; }

    /// <summary>A PEM file of the CA that signed the server's certificate, when it isn't publicly trusted.</summary>
    public string? CaFile { get; init; }
}

/// <summary>
/// Master keys in HashiCorp Vault or OpenBao, through the Transit secrets engine (F-2.10). The key never leaves the
/// server: data keys are sent to <c>encrypt</c> and <c>decrypt</c>, bound to the secret's purpose as associated data.
/// Rotating the Transit key needs nothing here (old versions keep decrypting); moving to another key or mount is a
/// provider move (<see cref="ServerSecretProtector.Previous"/>). The token needs only <c>update</c> on
/// <c>&lt;mount&gt;/encrypt/&lt;key&gt;</c> and <c>&lt;mount&gt;/decrypt/&lt;key&gt;</c>.
/// </summary>
public sealed partial class TransitKeyProvider : IServerKeyProvider, IDisposable
{
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly HttpClient _http;
    private readonly TransitKeyProviderOptions _options;
    private readonly string _mount;
    private readonly string _key;
    private string? _token;

    /// <summary>Connects with <paramref name="options"/>.</summary>
    /// <exception cref="ArgumentException">Invalid settings.</exception>
    public TransitKeyProvider(TransitKeyProviderOptions options)
        : this(options, null)
    {
    }

    internal TransitKeyProvider(TransitKeyProviderOptions options, HttpMessageHandler? handler)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.Address.IsAbsoluteUri || options.Address.Scheme is not ("https" or "http"))
        {
            throw new ArgumentException("The Vault address must be an http(s) URL.");
        }

        if (!PathSegment().IsMatch(options.Mount.Trim('/')) || options.Mount.Trim('/').Length == 0)
        {
            throw new ArgumentException("The Transit mount must be a path such as 'transit'.");
        }

        if (!NamePattern().IsMatch(options.Key ?? string.Empty))
        {
            throw new ArgumentException("The Transit key name must be 1–128 characters of letters, digits, '.', '_' and '-'.");
        }

        if (string.IsNullOrWhiteSpace(options.Token) == string.IsNullOrWhiteSpace(options.TokenFile))
        {
            throw new ArgumentException("Set exactly one of Token and TokenFile.");
        }

        _options = options;
        _mount = options.Mount.Trim('/');
        _key = options.Key!;
        _token = options.Token;
        ActiveKeyId = $"{_mount}/{_key}";
        _http = new HttpClient(handler ?? Handler(options.CaFile), disposeHandler: true)
        {
            BaseAddress = new Uri(options.Address.ToString().TrimEnd('/') + "/v1/"),
            Timeout = TimeSpan.FromSeconds(30),
        };
        if (!string.IsNullOrWhiteSpace(options.Namespace))
        {
            _http.DefaultRequestHeaders.Add("X-Vault-Namespace", options.Namespace);
        }
    }

    /// <inheritdoc />
    public string Name => "vault";

    /// <inheritdoc />
    public string ActiveKeyId { get; }

    /// <inheritdoc />
    public bool Owns(string keyId) => keyId == ActiveKeyId;

    /// <inheritdoc />
    public async ValueTask<WrappedDataKey> WrapAsync(SecretBytes dataKey, string context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dataKey);
        var body = new TransitRequest { Plaintext = Convert.ToBase64String(dataKey.Span), AssociatedData = Convert.ToBase64String(KeyProviderSupport.Aad(context)) };
        using var reply = await SendAsync("encrypt", body, cancellationToken).ConfigureAwait(false);
        if (!reply.IsSuccessStatusCode)
        {
            throw await RefusedAsync(reply, "encrypt", cancellationToken).ConfigureAwait(false);
        }

        var data = (await reply.Content.ReadFromJsonAsync<TransitReply>(cancellationToken).ConfigureAwait(false))?.Data;
        if (data?.Ciphertext is not { } ciphertext || !ciphertext.StartsWith("vault:v", StringComparison.Ordinal))
        {
            throw new ServerSecretException("Vault's encrypt reply had no ciphertext.");
        }

        return new WrappedDataKey(ActiveKeyId, Encoding.ASCII.GetBytes(ciphertext));
    }

    /// <inheritdoc />
    public async ValueTask<SecretBytes> UnwrapAsync(WrappedDataKey wrapped, string context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(wrapped);
        if (!Owns(wrapped.KeyId))
        {
            throw new ServerSecretException($"Data key was wrapped by Transit key '{wrapped.KeyId}', but '{ActiveKeyId}' is configured.");
        }

        var ciphertext = Encoding.ASCII.GetString(wrapped.Ciphertext);
        if (!ciphertext.StartsWith("vault:v", StringComparison.Ordinal))
        {
            throw new ServerSecretException("Data key failed authentication (wrong purpose, or tampered).");
        }

        var body = new TransitRequest { Ciphertext = ciphertext, AssociatedData = Convert.ToBase64String(KeyProviderSupport.Aad(context)) };
        using var reply = await SendAsync("decrypt", body, cancellationToken).ConfigureAwait(false);
        if (reply.StatusCode == HttpStatusCode.BadRequest)
        {
            // A wrong purpose, a tampered or truncated ciphertext, or a version below the key's minimum: all look alike.
            throw new ServerSecretException("Data key failed authentication (wrong purpose, or tampered).");
        }

        if (!reply.IsSuccessStatusCode)
        {
            throw await RefusedAsync(reply, "decrypt", cancellationToken).ConfigureAwait(false);
        }

        var plaintext = (await reply.Content.ReadFromJsonAsync<TransitReply>(cancellationToken).ConfigureAwait(false))?.Data?.Plaintext;
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(plaintext ?? string.Empty);
        }
        catch (FormatException)
        {
            throw new ServerSecretException("Vault's decrypt reply wasn't a data key.");
        }

        try
        {
            return bytes.Length == KeyProviderSupport.DataKeyBytes ? SecretBytes.CopyOf(bytes) : throw new ServerSecretException("Vault's decrypt reply wasn't a data key.");
        }
        finally
        {
            Array.Clear(bytes);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _http.Dispose();

    /// <summary>Never reveals the token.</summary>
    public override string ToString() => $"TransitKeyProvider({_options.Address}, key={ActiveKeyId})";

    private async Task<HttpResponseMessage> SendAsync(string operation, TransitRequest body, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{_mount}/{operation}/{_key}") { Content = JsonContent.Create(body, options: Json) };
            request.Headers.Add("X-Vault-Token", await TokenAsync(reload: attempt > 0, ct).ConfigureAwait(false));
            HttpResponseMessage reply;
            try
            {
                reply = await _http.SendAsync(request, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException e)
            {
                throw new ServerSecretException($"Can't reach Vault at {_options.Address} ({e.HttpRequestError}).", e);
            }

            // The agent that keeps the token file fresh may have just renewed it.
            if (reply.StatusCode == HttpStatusCode.Forbidden && attempt == 0 && _options.TokenFile is not null)
            {
                reply.Dispose();
                continue;
            }

            return reply;
        }
    }

    private async ValueTask<string> TokenAsync(bool reload, CancellationToken ct)
    {
        if (_options.TokenFile is not { } file)
        {
            return _token!;
        }

        if (reload || _token is null)
        {
            try
            {
                _token = (await File.ReadAllTextAsync(file, ct).ConfigureAwait(false)).Trim();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new ServerSecretException($"Can't read the Vault token file '{file}' ({e.GetType().Name}).", e);
            }
        }

        return _token;
    }

    private async Task<ServerSecretException> RefusedAsync(HttpResponseMessage reply, string operation, CancellationToken ct)
    {
        // Vault's error list names the problem (permission denied, no such key) and never echoes the request.
        string detail;
        try
        {
            detail = string.Join("; ", (await reply.Content.ReadFromJsonAsync<TransitReply>(ct).ConfigureAwait(false))?.Errors ?? []);
        }
        catch (JsonException)
        {
            detail = string.Empty;
        }

        detail = detail.Length > 200 ? detail[..200] : detail;
        return new ServerSecretException($"Vault refused to {operation} with Transit key '{ActiveKeyId}' (HTTP {(int)reply.StatusCode}{(detail.Length > 0 ? ": " + detail : string.Empty)}).");
    }

    private static SocketsHttpHandler Handler(string? caFile)
    {
        var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
        if (caFile is null)
        {
            return handler;
        }

        X509Certificate2Collection roots = [];
        try
        {
            roots.ImportFromPemFile(caFile);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            throw new ArgumentException($"Can't read the Vault CA file '{caFile}' ({e.GetType().Name}).", e);
        }

        if (roots.Count == 0)
        {
            throw new ArgumentException($"The Vault CA file '{caFile}' holds no certificates.");
        }

        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
        {
            if (certificate is null || (errors & ~System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors) != 0)
            {
                return false; // a name mismatch, or no certificate, is never excused
            }

            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.AddRange(roots);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            return chain.Build(new X509Certificate2(certificate));
        };
        return handler;
    }

    [GeneratedRegex("^[A-Za-z0-9._-]{1,128}$", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    [GeneratedRegex("^[A-Za-z0-9._/-]{0,256}$", RegexOptions.CultureInvariant)]
    private static partial Regex PathSegment();

    private sealed class TransitRequest
    {
        [JsonPropertyName("plaintext")]
        public string? Plaintext { get; init; }

        [JsonPropertyName("ciphertext")]
        public string? Ciphertext { get; init; }

        [JsonPropertyName("associated_data")]
        public string? AssociatedData { get; init; }
    }

    private sealed class TransitReply
    {
        [JsonPropertyName("data")]
        public TransitData? Data { get; init; }

        [JsonPropertyName("errors")]
        public string[]? Errors { get; init; }
    }

    private sealed class TransitData
    {
        [JsonPropertyName("ciphertext")]
        public string? Ciphertext { get; init; }

        [JsonPropertyName("plaintext")]
        public string? Plaintext { get; init; }
    }
}
