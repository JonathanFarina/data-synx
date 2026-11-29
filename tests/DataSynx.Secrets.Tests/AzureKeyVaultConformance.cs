using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Identity;
using Azure.Security.KeyVault.Keys;
using Azure.Security.KeyVault.Keys.Cryptography;
using DataSynx.Core.Crypto;
using DataSynx.Secrets.Adapters.Azure;

namespace DataSynx.Secrets.Tests;

/// <summary>
/// Azure Key Vault: an emulator (Lowkey Vault in CI) at DSX_TEST_AZURE_KV_URL, where the tests make their own keys
/// over its self-signed TLS with a dummy token; or the real service nightly, with DSX_TEST_AZURE_KV_KEY and
/// DSX_TEST_AZURE_KV_OTHER_KEY (key URLs) and the job's own credentials (OIDC, through DefaultAzureCredential).
/// </summary>
internal sealed class AzureKvUnderTest : IProviderUnderTest
{
    private readonly List<IDisposable> _made = [];

    private AzureKvUnderTest(Uri vault, TokenCredential credential, KeyClientOptions keyOptions, CryptographyClientOptions cryptoOptions, Uri key, Uri? other, bool emulated)
    {
        Vault = vault;
        Credential = credential;
        KeyOptions = keyOptions;
        CryptoOptions = cryptoOptions;
        Key = key;
        OtherKey = other;
        Emulated = emulated;
        Keys = new KeyClient(vault, credential, keyOptions);
        Provider = Track(For(key));
    }

    public Uri Vault { get; }

    public TokenCredential Credential { get; }

    public KeyClientOptions KeyOptions { get; }

    public CryptographyClientOptions CryptoOptions { get; }

    public Uri Key { get; }

    public bool Emulated { get; }

    public KeyClient Keys { get; }

    public IServerKeyProvider Provider { get; }

    private Uri? OtherKey { get; }

    public static async Task<AzureKvUnderTest?> CreateAsync(CancellationToken ct)
    {
        if (Environment.GetEnvironmentVariable("DSX_TEST_AZURE_KV_URL") is { Length: > 0 } url)
        {
            var vault = new Uri(url);

            // The emulator's own self-signed certificate (only that one), and its auth challenge names a resource the SDK
            // would otherwise refuse.
#pragma warning disable CA2000 // owned by the transport for the life of the test process
            var transport = new HttpClientTransport(new HttpClient(new SocketsHttpHandler
            {
                SslOptions = { RemoteCertificateValidationCallback = (_, cert, _, errors) => errors == System.Net.Security.SslPolicyErrors.None || (cert?.Subject == "CN=lowkey-vault.local" && cert.Issuer == cert.Subject) },
            }));
#pragma warning restore CA2000
            var keyOptions = new KeyClientOptions { Transport = transport, DisableChallengeResourceVerification = true, Retry = { MaxRetries = 0 } };
            var cryptoOptions = new CryptographyClientOptions { Transport = transport, DisableChallengeResourceVerification = true, Retry = { MaxRetries = 0 } };
            var credential = new DummyCredential();
            var keys = new KeyClient(vault, credential, keyOptions);

            // Lowkey Vault checks the encrypt and decrypt operations for wrap and unwrap (real Key Vault checks wrapKey
            // and unwrapKey), so emulator keys get all four.
            var made = (await keys.CreateRsaKeyAsync(new CreateRsaKeyOptions("dsx-" + Guid.NewGuid().ToString("N")[..12]) { KeySize = 2048, KeyOperations = { KeyOperation.WrapKey, KeyOperation.UnwrapKey, KeyOperation.Encrypt, KeyOperation.Decrypt } }, ct)).Value;
            return new AzureKvUnderTest(vault, credential, keyOptions, cryptoOptions, new Uri($"{url.TrimEnd('/')}/keys/{made.Name}"), null, emulated: true);
        }

        if (Environment.GetEnvironmentVariable("DSX_TEST_AZURE_KV_KEY") is { Length: > 0 } real)
        {
            var other = Environment.GetEnvironmentVariable("DSX_TEST_AZURE_KV_OTHER_KEY") ?? throw new InvalidOperationException("DSX_TEST_AZURE_KV_OTHER_KEY is needed with DSX_TEST_AZURE_KV_KEY.");
            var key = new Uri(real);
            return new AzureKvUnderTest(new Uri(key.GetLeftPart(UriPartial.Authority)), new DefaultAzureCredential(), new KeyClientOptions(), new CryptographyClientOptions(), key, new Uri(other), emulated: false);
        }

        return null;
    }

    public AzureKeyVaultKeyProvider For(Uri key) => new(key, Credential, KeyOptions, CryptoOptions);

    public async Task<IServerKeyProvider> OtherKeyAsync()
    {
        if (OtherKey is { } other)
        {
            return For(other);
        }

        var made = (await Keys.CreateRsaKeyAsync(new CreateRsaKeyOptions("dsx-" + Guid.NewGuid().ToString("N")[..12]) { KeySize = 2048, KeyOperations = { KeyOperation.WrapKey, KeyOperation.UnwrapKey, KeyOperation.Encrypt, KeyOperation.Decrypt } }, TestContext.Current.CancellationToken)).Value;
        return For(new Uri($"{Vault.ToString().TrimEnd('/')}/keys/{made.Name}"));
    }

    public T Track<T>(T disposable) where T : IDisposable
    {
        _made.Add(disposable);
        return disposable;
    }

    public ValueTask DisposeAsync()
    {
        foreach (var d in _made)
        {
            d.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    private sealed class DummyCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => new("emulator", DateTimeOffset.UtcNow.AddHours(1));

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) => ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }
}

public sealed class AzureKeyVaultConformance : KeyProviderConformance
{
    protected override string Configuration => "DSX_TEST_AZURE_KV_URL, or DSX_TEST_AZURE_KV_KEY and DSX_TEST_AZURE_KV_OTHER_KEY";

    protected override async Task<IProviderUnderTest?> CreateAsync() => await AzureKvUnderTest.CreateAsync(Ct);
}

/// <summary>What only Azure Key Vault does.</summary>
public sealed class AzureKeyVaultTests : IAsyncLifetime
{
    private AzureKvUnderTest? _a;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private AzureKvUnderTest A
    {
        get
        {
            Assert.SkipWhen(_a is null, "Not configured: DSX_TEST_AZURE_KV_URL, or DSX_TEST_AZURE_KV_KEY.");
            return _a!;
        }
    }

    public async ValueTask InitializeAsync() => _a = await AzureKvUnderTest.CreateAsync(Ct);

    public async ValueTask DisposeAsync()
    {
        if (_a is not null)
        {
            await _a.DisposeAsync();
        }
    }

    [Fact]
    public async Task Envelopes_record_the_key_version_and_after_rotation_old_ones_open_and_rewrap_onto_the_new_version()
    {
        Assert.SkipUnless(A.Emulated, "Rotates keys: emulator only.");
        var p = A.Provider;
        await p.InitializeAsync(Ct);
        var v1 = p.ActiveKeyId;
        Assert.StartsWith(A.Key.ToString().TrimEnd('/') + "/", v1, StringComparison.Ordinal);
        var env = await new ServerSecretProtector(p).ProtectAsync("auth-pepper", "pepper", Ct);
        Assert.Equal(v1, ServerSecretProtector.KeyIdOf(env));

        // A new version in the vault; a provider started afterwards wraps with it and still opens the old envelope.
        var name = A.Key.AbsolutePath.Trim('/').Split('/')[1];
        await A.Keys.CreateRsaKeyAsync(new CreateRsaKeyOptions(name) { KeySize = 2048, KeyOperations = { KeyOperation.WrapKey, KeyOperation.UnwrapKey, KeyOperation.Encrypt, KeyOperation.Decrypt } }, Ct);
        using var after = A.For(A.Key);
        await after.InitializeAsync(Ct);
        Assert.NotEqual(v1, after.ActiveKeyId);
        Assert.True(after.Owns(v1));
        var protector = new ServerSecretProtector(after);
        Assert.Equal("pepper", await protector.UnprotectStringAsync("auth-pepper", env, Ct));
        Assert.False(protector.IsCurrent(env));
        var moved = await protector.RewrapAsync("auth-pepper", env, Ct);
        Assert.Equal(after.ActiveKeyId, ServerSecretProtector.KeyIdOf(moved));
        Assert.True(protector.IsCurrent(moved));
    }

    [Fact]
    public async Task A_pinned_version_is_used_even_when_a_newer_one_exists()
    {
        Assert.SkipUnless(A.Emulated, "Rotates keys: emulator only.");
        await A.Provider.InitializeAsync(Ct);
        var v1 = A.Provider.ActiveKeyId;
        var name = A.Key.AbsolutePath.Trim('/').Split('/')[1];
        await A.Keys.CreateRsaKeyAsync(new CreateRsaKeyOptions(name) { KeySize = 2048, KeyOperations = { KeyOperation.WrapKey, KeyOperation.UnwrapKey, KeyOperation.Encrypt, KeyOperation.Decrypt } }, Ct);
        using var pinned = A.For(new Uri(v1));
        await pinned.InitializeAsync(Ct);
        Assert.Equal(v1, pinned.ActiveKeyId);
    }

    [Fact]
    public async Task A_key_that_isnt_RSA_or_cant_wrap_stops_the_start_up_check()
    {
        Assert.SkipUnless(A.Emulated, "Makes keys: emulator only.");
        var ec = (await A.Keys.CreateEcKeyAsync(new CreateEcKeyOptions("dsx-ec-" + Guid.NewGuid().ToString("N")[..8]), Ct)).Value;
        using var p = A.For(new Uri($"{A.Vault.ToString().TrimEnd('/')}/keys/{ec.Name}"));
        var e = await Assert.ThrowsAsync<ServerSecretException>(() => ServerSecretsServiceCollectionExtensions.CheckAsync(new ServerSecretProtector(p), Ct));
        Assert.Contains("must be an RSA key", e.Message, StringComparison.Ordinal);

        var signOnly = (await A.Keys.CreateRsaKeyAsync(new CreateRsaKeyOptions("dsx-sign-" + Guid.NewGuid().ToString("N")[..8]) { KeySize = 2048, KeyOperations = { KeyOperation.Sign, KeyOperation.Verify } }, Ct)).Value;
        using var s = A.For(new Uri($"{A.Vault.ToString().TrimEnd('/')}/keys/{signOnly.Name}"));
        var f = await Assert.ThrowsAsync<ServerSecretException>(() => ServerSecretsServiceCollectionExtensions.CheckAsync(new ServerSecretProtector(s), Ct));
        Assert.Contains("allow wrapKey and unwrapKey", f.Message, StringComparison.Ordinal);

        using var missing = A.For(new Uri($"{A.Vault.ToString().TrimEnd('/')}/keys/dsx-missing-{Guid.NewGuid().ToString("N")[..8]}"));
        var m = await Assert.ThrowsAsync<ServerSecretException>(() => ServerSecretsServiceCollectionExtensions.CheckAsync(new ServerSecretProtector(missing), Ct));
        Assert.Contains("HTTP 404", m.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Key_urls_are_checked()
    {
        var credential = new AzureCliCredential();
        Assert.Throws<ArgumentException>(() => new AzureKeyVaultKeyProvider(new Uri("http://v.vault.azure.net/keys/k"), credential, null, null));
        Assert.Throws<ArgumentException>(() => new AzureKeyVaultKeyProvider(new Uri("https://v.vault.azure.net/secrets/k"), credential, null, null));
        Assert.Throws<ArgumentException>(() => new AzureKeyVaultKeyProvider(new Uri("https://v.vault.azure.net/keys"), credential, null, null));
        using var ok = new AzureKeyVaultKeyProvider(new Uri("https://v.vault.azure.net/keys/k"), credential, null, null);
        Assert.True(ok.Owns("https://v.vault.azure.net/keys/k/0123456789abcdef"));
        Assert.False(ok.Owns("https://v.vault.azure.net/keys/k2/0123456789abcdef"));
        Assert.False(ok.Owns("https://other.vault.azure.net/keys/k/0123456789abcdef"));
        Assert.False(ok.Owns("https://v.vault.azure.net/keys/k/"));
    }
}
