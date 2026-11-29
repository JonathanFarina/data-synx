using Amazon;
using Amazon.KeyManagementService;
using Amazon.KeyManagementService.Model;
using DataSynx.Core.Crypto;
using DataSynx.Secrets;

namespace DataSynx.Secrets.Adapters.Aws;

/// <summary>Settings for <see cref="AwsKmsKeyProvider"/>.</summary>
public sealed class AwsKmsKeyProviderOptions
{
    /// <summary>The KMS key: its ARN, ID, alias ARN or <c>alias/…</c> name. A symmetric encrypt/decrypt key.</summary>
    public required string KeyId { get; init; }

    /// <summary>The region; if unset, the SDK's usual sources (<c>AWS_REGION</c>, the profile, instance metadata).</summary>
    public string? Region { get; init; }

    /// <summary>A different endpoint (a VPC endpoint, or an emulator in tests).</summary>
    public Uri? ServiceUrl { get; init; }
}

/// <summary>
/// Master keys in AWS KMS (F-2.10). The key never leaves KMS: data keys are sent to <c>Encrypt</c> and
/// <c>Decrypt</c> with the secret's purpose as the encryption context (<c>dsx:purpose</c>), which KMS binds to the
/// ciphertext and records in CloudTrail. Credentials come from the SDK's default chain (an IAM role, IRSA or EKS Pod
/// Identity, the environment), never from DataSynx settings. The role needs <c>kms:Encrypt</c>, <c>kms:Decrypt</c> and
/// <c>kms:DescribeKey</c> on the key. An alias is resolved to its key's ARN at start-up and the ARN is what envelopes
/// record, so pointing the alias at another key later is a provider move, not a silent break. Automatic key rotation
/// needs nothing here.
/// </summary>
public sealed class AwsKmsKeyProvider : IServerKeyProvider, IDisposable
{
    /// <summary>The encryption-context key the purpose is bound under.</summary>
    public const string ContextKey = "dsx:purpose";

    private readonly IAmazonKeyManagementService _kms;
    private readonly bool _ownsClient;
    private readonly string _configuredKey;
    private readonly KeyProviderSupport.Once _init;
    private string? _arn;

    /// <summary>Connects with the SDK's default credentials.</summary>
    public AwsKmsKeyProvider(AwsKmsKeyProviderOptions options)
        : this(Client(options), options.KeyId, ownsClient: true)
    {
    }

    /// <summary>Uses <paramref name="kms"/> (tests, or a host that builds its own client).</summary>
    public AwsKmsKeyProvider(IAmazonKeyManagementService kms, string keyId, bool ownsClient = false)
    {
        _kms = kms ?? throw new ArgumentNullException(nameof(kms));
        if (string.IsNullOrWhiteSpace(keyId) || keyId.Length > 255)
        {
            throw new ArgumentException("Set the AWS KMS KeyId (a key ARN, ID or alias).");
        }

        _configuredKey = keyId;
        _ownsClient = ownsClient;
        _init = new KeyProviderSupport.Once(ResolveAsync);
    }

    /// <inheritdoc />
    public string Name => "aws-kms";

    /// <inheritdoc />
    public string ActiveKeyId => _arn ?? throw KeyProviderSupport.NotInitialised("AWS KMS");

    /// <inheritdoc />
    public ValueTask InitializeAsync(CancellationToken cancellationToken) => _init.RunAsync(cancellationToken);

    /// <inheritdoc />
    public bool Owns(string keyId) => _arn is not null && keyId == _arn;

    /// <inheritdoc />
    public async ValueTask<WrappedDataKey> WrapAsync(SecretBytes dataKey, string context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dataKey);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var plaintext = dataKey.Span.ToArray();
        try
        {
            using var stream = new MemoryStream(plaintext, writable: false);
            var reply = await Call(() => _kms.EncryptAsync(new EncryptRequest
            {
                KeyId = _arn,
                Plaintext = stream,
                EncryptionAlgorithm = EncryptionAlgorithmSpec.SYMMETRIC_DEFAULT,
                EncryptionContext = new Dictionary<string, string>(StringComparer.Ordinal) { [ContextKey] = context },
            }, cancellationToken), "encrypt").ConfigureAwait(false);
            if (reply.KeyId != _arn)
            {
                throw new ServerSecretException($"AWS KMS encrypted with '{reply.KeyId}', not the configured key '{_arn}'.");
            }

            return new WrappedDataKey(_arn!, reply.CiphertextBlob.ToArray());
        }
        finally
        {
            Array.Clear(plaintext);
        }
    }

    /// <inheritdoc />
    public async ValueTask<SecretBytes> UnwrapAsync(WrappedDataKey wrapped, string context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(wrapped);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (!Owns(wrapped.KeyId))
        {
            throw new ServerSecretException($"Data key was wrapped by AWS KMS key '{wrapped.KeyId}', but '{_arn}' is configured.");
        }

        DecryptResponse reply;
        try
        {
            // Naming the key makes KMS refuse a ciphertext made under any other key.
            using var blob = new MemoryStream(wrapped.Ciphertext, writable: false);
            reply = await _kms.DecryptAsync(new DecryptRequest
            {
                KeyId = _arn,
                CiphertextBlob = blob,
                EncryptionAlgorithm = EncryptionAlgorithmSpec.SYMMETRIC_DEFAULT,
                EncryptionContext = new Dictionary<string, string>(StringComparer.Ordinal) { [ContextKey] = context },
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is InvalidCiphertextException or IncorrectKeyException)
        {
            throw new ServerSecretException("Data key failed authentication (wrong purpose, or tampered).", e);
        }
        catch (AmazonKeyManagementServiceException e)
        {
            throw Refused(e, "decrypt");
        }
        catch (Exception e) when (e is Amazon.Runtime.AmazonClientException or HttpRequestException)
        {
            throw new ServerSecretException($"Can't reach AWS KMS to decrypt with key '{_arn}' ({e.GetType().Name}).", e);
        }

        var bytes = reply.Plaintext.ToArray();
        try
        {
            return bytes.Length == KeyProviderSupport.DataKeyBytes ? SecretBytes.CopyOf(bytes) : throw new ServerSecretException("AWS KMS's decrypt reply wasn't a data key.");
        }
        finally
        {
            Array.Clear(bytes);
            reply.Plaintext.SetLength(0);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _init.Dispose();
        if (_ownsClient)
        {
            _kms.Dispose();
        }
    }

    /// <inheritdoc />
    public override string ToString() => $"AwsKmsKeyProvider(key={_arn ?? _configuredKey})";

    private async Task ResolveAsync(CancellationToken ct)
    {
        var key = (await Call(() => _kms.DescribeKeyAsync(new DescribeKeyRequest { KeyId = _configuredKey }, ct), "describe").ConfigureAwait(false)).KeyMetadata;
        if (key.KeyUsage != KeyUsageType.ENCRYPT_DECRYPT || key.KeySpec != KeySpec.SYMMETRIC_DEFAULT)
        {
            throw new ServerSecretException($"AWS KMS key '{key.Arn}' must be a symmetric encrypt/decrypt key (it's {key.KeySpec}, {key.KeyUsage}).");
        }

        if (key.KeyState != KeyState.Enabled)
        {
            throw new ServerSecretException($"AWS KMS key '{key.Arn}' is {key.KeyState}, not Enabled.");
        }

        _arn = key.Arn;
    }

    private async Task<T> Call<T>(Func<Task<T>> call, string operation)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (AmazonKeyManagementServiceException e)
        {
            throw Refused(e, operation);
        }
        catch (Amazon.Runtime.AmazonServiceException e)
        {
            throw new ServerSecretException($"AWS KMS refused to {operation} with key '{_arn ?? _configuredKey}' ({e.ErrorCode ?? e.StatusCode.ToString()}).", e);
        }
        catch (Amazon.Runtime.AmazonClientException e)
        {
            throw new ServerSecretException($"Can't use AWS KMS key '{_arn ?? _configuredKey}': {e.GetType().Name} (are credentials and the region set?).", e);
        }
        catch (HttpRequestException e)
        {
            throw new ServerSecretException($"Can't reach AWS KMS ({e.HttpRequestError}).", e);
        }
    }

    private ServerSecretException Refused(AmazonKeyManagementServiceException e, string operation) =>
        new($"AWS KMS refused to {operation} with key '{_arn ?? _configuredKey}' ({e.ErrorCode ?? e.GetType().Name}).", e);

    private static AmazonKeyManagementServiceClient Client(AwsKmsKeyProviderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var config = new AmazonKeyManagementServiceConfig();
        if (options.ServiceUrl is { } url)
        {
            config.ServiceURL = url.ToString();
            if (options.Region is { } r)
            {
                config.AuthenticationRegion = r;
            }
        }
        else if (options.Region is { } region)
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(region);
        }

        return new AmazonKeyManagementServiceClient(config);
    }
}
