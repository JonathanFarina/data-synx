using Azure;
using Azure.Core;
using Azure.Identity;
using Azure.Security.KeyVault.Keys;
using Azure.Security.KeyVault.Keys.Cryptography;
using DataSynx.Core.Crypto;
using DataSynx.Secrets;

namespace DataSynx.Secrets.Adapters.Azure;

/// <summary>Settings for <see cref="AzureKeyVaultKeyProvider"/>.</summary>
public sealed class AzureKeyVaultKeyProviderOptions
{
    /// <summary>
    /// The key, e.g. <c>https://my-vault.vault.azure.net/keys/datasynx</c> (Key Vault or Managed HSM). Without a version,
    /// the current one is used and found again at each start; with one, that version.
    /// </summary>
    public required Uri KeyId { get; init; }

    /// <summary>A user-assigned managed identity's client ID; otherwise the usual credential sources are tried.</summary>
    public string? ManagedIdentityClientId { get; init; }
}

/// <summary>
/// Master keys in Azure Key Vault or Managed HSM (F-2.10). The key is an RSA key (2048 bits or more) that never
/// leaves the vault: data keys are wrapped with <c>RSA-OAEP-256</c> and unwrapped by the vault. Key Vault's wrap has no
/// associated data, so the purpose is bound by wrapping the data key together with a hash of it; the vault's unwrap
/// gives both back and a mismatch is refused. Envelopes record the key version that wrapped them; after the key is
/// rotated in the vault, older versions keep unwrapping and the re-wrap step moves secrets onto the new one, so the old
/// version can be disabled. Credentials: managed identity, workload identity or the environment
/// (<see cref="DefaultAzureCredential"/>). The identity needs get, wrap key and unwrap key on the key (the
/// "Key Vault Crypto Service Encryption User" role).
/// </summary>
public sealed class AzureKeyVaultKeyProvider : IServerKeyProvider, IDisposable
{
    private readonly Uri _vault;
    private readonly string _keyName;
    private readonly string? _pinnedVersion;
    private readonly TokenCredential _credential;
    private readonly CryptographyClientOptions _cryptoOptions;
    private readonly KeyClient _keys;
    private readonly KeyProviderSupport.Once _init;
    private readonly Dictionary<string, CryptographyClient> _clients = new(StringComparer.Ordinal);
    private string? _active;

    /// <summary>Connects with <see cref="DefaultAzureCredential"/>.</summary>
    public AzureKeyVaultKeyProvider(AzureKeyVaultKeyProviderOptions options)
        : this(options?.KeyId ?? throw new ArgumentNullException(nameof(options)), new DefaultAzureCredential(new DefaultAzureCredentialOptions { ManagedIdentityClientId = options.ManagedIdentityClientId }), null, null)
    {
    }

    /// <summary>Uses <paramref name="credential"/> and client options (tests use an emulator's).</summary>
    public AzureKeyVaultKeyProvider(Uri keyId, TokenCredential credential, KeyClientOptions? keyOptions, CryptographyClientOptions? cryptoOptions)
    {
        ArgumentNullException.ThrowIfNull(keyId);
        ArgumentNullException.ThrowIfNull(credential);
        var parts = keyId.AbsolutePath.Trim('/').Split('/');
        if (keyId.Scheme != "https" || parts.Length is < 2 or > 3 || parts[0] != "keys" || parts[1].Length == 0)
        {
            throw new ArgumentException("The Azure key must be a URL such as https://my-vault.vault.azure.net/keys/datasynx.");
        }

        _vault = new Uri(keyId.GetLeftPart(UriPartial.Authority));
        _keyName = parts[1];
        _pinnedVersion = parts.Length == 3 ? parts[2] : null;
        _credential = credential;
        _cryptoOptions = cryptoOptions ?? new CryptographyClientOptions();
        _keys = new KeyClient(_vault, credential, keyOptions ?? new KeyClientOptions());
        _init = new KeyProviderSupport.Once(ResolveAsync);
    }

    /// <inheritdoc />
    public string Name => "azure-key-vault";

    /// <inheritdoc />
    public string ActiveKeyId => _active ?? throw KeyProviderSupport.NotInitialised("Azure Key Vault");

    /// <inheritdoc />
    public ValueTask InitializeAsync(CancellationToken cancellationToken) => _init.RunAsync(cancellationToken);

    /// <summary>Any version of the configured key.</summary>
    public bool Owns(string keyId) => keyId is not null && keyId.StartsWith(KeyPrefix, StringComparison.Ordinal) && keyId.Length > KeyPrefix.Length && keyId.IndexOf('/', KeyPrefix.Length) < 0;

    private string KeyPrefix => $"{_vault.ToString().TrimEnd('/')}/keys/{_keyName}/";

    /// <inheritdoc />
    public async ValueTask<WrappedDataKey> WrapAsync(SecretBytes dataKey, string context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dataKey);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (dataKey.Length != KeyProviderSupport.DataKeyBytes)
        {
            throw new ArgumentException("Data keys are 32 bytes.", nameof(dataKey));
        }

        var bound = Bind(dataKey.Span, context);
        try
        {
            WrapResult result;
            try
            {
                result = await Client(_active!).WrapKeyAsync(KeyWrapAlgorithm.RsaOaep256, bound, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is RequestFailedException or AuthenticationFailedException or CredentialUnavailableException)
            {
                throw Refused(e, "wrap", _active!);
            }

            if (result.KeyId != _active)
            {
                throw new ServerSecretException($"Azure Key Vault wrapped with '{result.KeyId}', not '{_active}'.");
            }

            return new WrappedDataKey(_active!, result.EncryptedKey);
        }
        finally
        {
            Array.Clear(bound);
        }
    }

    /// <inheritdoc />
    public async ValueTask<SecretBytes> UnwrapAsync(WrappedDataKey wrapped, string context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(wrapped);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (!Owns(wrapped.KeyId))
        {
            throw new ServerSecretException($"Data key was wrapped by Azure key '{wrapped.KeyId}', but '{KeyPrefix.TrimEnd('/')}' is configured.");
        }

        UnwrapResult result;
        try
        {
            result = await Client(wrapped.KeyId).UnwrapKeyAsync(KeyWrapAlgorithm.RsaOaep256, wrapped.Ciphertext, cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailedException e) when (e.Status == 400)
        {
            throw new ServerSecretException("Data key failed authentication (wrong purpose, or tampered).", e);
        }
        catch (Exception e) when (e is RequestFailedException or AuthenticationFailedException or CredentialUnavailableException)
        {
            throw Refused(e, "unwrap", wrapped.KeyId);
        }

        var bound = result.Key;
        try
        {
            var expected = Bind(bound.AsSpan(0, Math.Min(bound.Length, KeyProviderSupport.DataKeyBytes)), context);
            try
            {
                if (bound.Length != expected.Length || !ConstantTime.Equals(bound, expected))
                {
                    throw new ServerSecretException("Data key failed authentication (wrong purpose, or tampered).");
                }
            }
            finally
            {
                Array.Clear(expected);
            }

            return SecretBytes.CopyOf(bound.AsSpan(0, KeyProviderSupport.DataKeyBytes));
        }
        finally
        {
            Array.Clear(bound);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _init.Dispose();

    /// <inheritdoc />
    public override string ToString() => $"AzureKeyVaultKeyProvider(key={_active ?? KeyPrefix.TrimEnd('/')})";

    // The data key, then SHA-256 of the purpose under its label (64 bytes; RSA-OAEP-256 with a 2048-bit key takes up to 190).
    private static byte[] Bind(ReadOnlySpan<byte> dataKey, string context) => [.. dataKey, .. Sha256.Hash(KeyProviderSupport.Aad(context)).AsSpan()];

    private CryptographyClient Client(string versionedKeyId)
    {
        lock (_clients)
        {
            if (!_clients.TryGetValue(versionedKeyId, out var client))
            {
                client = new CryptographyClient(new Uri(versionedKeyId), _credential, _cryptoOptions);
                _clients[versionedKeyId] = client;
            }

            return client;
        }
    }

    private async Task ResolveAsync(CancellationToken ct)
    {
        var key = await Call(() => _keys.GetKeyAsync(_keyName, _pinnedVersion, ct), "read").ConfigureAwait(false);
        if (key.KeyType != KeyType.Rsa && key.KeyType != KeyType.RsaHsm)
        {
            throw new ServerSecretException($"Azure key '{key.Id}' must be an RSA key (it's {key.KeyType}).");
        }

        if (key.Properties.Enabled is false || !key.KeyOperations.Contains(KeyOperation.WrapKey) || !key.KeyOperations.Contains(KeyOperation.UnwrapKey))
        {
            throw new ServerSecretException($"Azure key '{key.Id}' must be enabled and allow wrapKey and unwrapKey.");
        }

        _active = key.Id.ToString();
        if (!Owns(_active))
        {
            throw new ServerSecretException($"Azure Key Vault answered with key '{_active}', not a version of '{KeyPrefix.TrimEnd('/')}'.");
        }
    }

    private async Task<T> Call<T>(Func<Task<Response<T>>> call, string operation)
    {
        try
        {
            return (await call().ConfigureAwait(false)).Value;
        }
        catch (Exception e) when (e is RequestFailedException or AuthenticationFailedException or CredentialUnavailableException)
        {
            throw Refused(e, operation, _active ?? KeyPrefix.TrimEnd('/'));
        }
    }

    private static ServerSecretException Refused(Exception e, string operation, string key) => e switch
    {
        RequestFailedException r => new ServerSecretException($"Azure Key Vault refused to {operation} with key '{key}' (HTTP {r.Status}{(r.ErrorCode is { } code ? ", " + code : string.Empty)}).", e),
        _ => new ServerSecretException($"Can't sign in to Azure Key Vault for key '{key}' ({e.GetType().Name}).", e),
    };
}
