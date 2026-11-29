using Amazon.KeyManagementService;
using Amazon.KeyManagementService.Model;
using Amazon.Runtime;
using DataSynx.Core.Crypto;
using DataSynx.Secrets.Adapters.Aws;

namespace DataSynx.Secrets.Tests;

/// <summary>
/// AWS KMS: an emulator (local-kms in CI) at DSX_TEST_AWS_KMS_URL, where the tests make their own keys; or the real
/// service nightly, with DSX_TEST_AWS_KMS_KEY and DSX_TEST_AWS_KMS_OTHER_KEY and the job's own credentials (OIDC).
/// </summary>
internal sealed class AwsKmsUnderTest : IProviderUnderTest
{
    private readonly List<IDisposable> _made = [];

    private AwsKmsUnderTest(IAmazonKeyManagementService kms, string key, string? other)
    {
        Kms = kms;
        OtherKey = other;
        Provider = Track(new AwsKmsKeyProvider(kms, key));
    }

    public IAmazonKeyManagementService Kms { get; }

    public bool Emulated { get; private init; }

    public IServerKeyProvider Provider { get; }

    public bool UnauthenticatedHeader => Emulated;

    private string? OtherKey { get; }

    public static async Task<AwsKmsUnderTest?> CreateAsync(CancellationToken ct)
    {
        if (Environment.GetEnvironmentVariable("DSX_TEST_AWS_KMS_URL") is { Length: > 0 } url)
        {
            var kms = new AmazonKeyManagementServiceClient(new BasicAWSCredentials("emulator", "emulator"), new AmazonKeyManagementServiceConfig { ServiceURL = url, AuthenticationRegion = "eu-west-2" });
            var key = (await kms.CreateKeyAsync(new CreateKeyRequest { Description = "datasynx conformance" }, ct)).KeyMetadata.KeyId;
            return new AwsKmsUnderTest(kms, key, null) { Emulated = true };
        }

        if (Environment.GetEnvironmentVariable("DSX_TEST_AWS_KMS_KEY") is { Length: > 0 } real)
        {
            var other = Environment.GetEnvironmentVariable("DSX_TEST_AWS_KMS_OTHER_KEY") ?? throw new InvalidOperationException("DSX_TEST_AWS_KMS_OTHER_KEY is needed with DSX_TEST_AWS_KMS_KEY.");
            var region = Environment.GetEnvironmentVariable("AWS_REGION");
            var kms = new AmazonKeyManagementServiceClient(region is null ? new AmazonKeyManagementServiceConfig() : new AmazonKeyManagementServiceConfig { RegionEndpoint = Amazon.RegionEndpoint.GetBySystemName(region) });
            return new AwsKmsUnderTest(kms, real, other);
        }

        return null;
    }

    public async Task<IServerKeyProvider> OtherKeyAsync() =>
        new AwsKmsKeyProvider(Kms, OtherKey ?? (await Kms.CreateKeyAsync(new CreateKeyRequest(), TestContext.Current.CancellationToken)).KeyMetadata.KeyId);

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

        Kms.Dispose();
        return ValueTask.CompletedTask;
    }
}

public sealed class AwsKmsConformance : KeyProviderConformance
{
    protected override string Configuration => "DSX_TEST_AWS_KMS_URL, or DSX_TEST_AWS_KMS_KEY and DSX_TEST_AWS_KMS_OTHER_KEY";

    protected override async Task<IProviderUnderTest?> CreateAsync() => await AwsKmsUnderTest.CreateAsync(Ct);
}

/// <summary>What only AWS KMS does.</summary>
public sealed class AwsKmsTests : IAsyncLifetime
{
    private AwsKmsUnderTest? _a;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private AwsKmsUnderTest A
    {
        get
        {
            Assert.SkipWhen(_a is null, "Not configured: DSX_TEST_AWS_KMS_URL, or DSX_TEST_AWS_KMS_KEY.");
            return _a!;
        }
    }

    public async ValueTask InitializeAsync() => _a = await AwsKmsUnderTest.CreateAsync(Ct);

    public async ValueTask DisposeAsync()
    {
        if (_a is not null)
        {
            await _a.DisposeAsync();
        }
    }

    [Fact]
    public async Task An_alias_is_resolved_to_its_key_and_envelopes_record_the_key_not_the_alias()
    {
        Assert.SkipUnless(A.Emulated, "Makes keys and aliases: emulator only.");
        var first = (await A.Kms.CreateKeyAsync(new CreateKeyRequest(), Ct)).KeyMetadata;
        var alias = "alias/dsx-" + Guid.NewGuid().ToString("N")[..12];
        await A.Kms.CreateAliasAsync(new CreateAliasRequest { AliasName = alias, TargetKeyId = first.KeyId }, Ct);
        using var p = new AwsKmsKeyProvider(A.Kms, alias);
        Assert.Throws<InvalidOperationException>(() => p.ActiveKeyId);
        await p.InitializeAsync(Ct);
        Assert.Equal(first.Arn, p.ActiveKeyId);
        var env = await new ServerSecretProtector(p).ProtectAsync("auth-pepper", "pepper", Ct);
        Assert.Equal(first.Arn, ServerSecretProtector.KeyIdOf(env));

        // Pointing the alias at another key is a move: a provider started on it doesn't own the old envelopes, and with
        // the first key as the previous provider they open and re-wrap onto the second.
        var second = (await A.Kms.CreateKeyAsync(new CreateKeyRequest(), Ct)).KeyMetadata;
        await A.Kms.UpdateAliasAsync(new UpdateAliasRequest { AliasName = alias, TargetKeyId = second.KeyId }, Ct);
        using var after = new AwsKmsKeyProvider(A.Kms, alias);
        await after.InitializeAsync(Ct);
        Assert.Equal(second.Arn, after.ActiveKeyId);
        Assert.False(after.Owns(first.Arn));
        using var firstKey = new AwsKmsKeyProvider(A.Kms, first.Arn);
        await firstKey.InitializeAsync(Ct);
        var moving = new ServerSecretProtector(after, previous: firstKey);
        Assert.False(moving.IsCurrent(env));
        var moved = await moving.RewrapAsync("auth-pepper", env, Ct);
        Assert.Equal(second.Arn, ServerSecretProtector.KeyIdOf(moved));
        Assert.Equal("pepper", await new ServerSecretProtector(after).UnprotectStringAsync("auth-pepper", moved, Ct));
    }

    [Fact]
    public async Task A_disabled_or_unusable_key_stops_the_start_up_check()
    {
        Assert.SkipUnless(A.Emulated, "Makes and disables keys: emulator only.");
        var key = (await A.Kms.CreateKeyAsync(new CreateKeyRequest(), Ct)).KeyMetadata;
        await A.Kms.DisableKeyAsync(new DisableKeyRequest { KeyId = key.KeyId }, Ct);
        using var disabled = new AwsKmsKeyProvider(A.Kms, key.KeyId);
        var e = await Assert.ThrowsAsync<ServerSecretException>(() => ServerSecretsServiceCollectionExtensions.CheckAsync(new ServerSecretProtector(disabled), Ct));
        Assert.Contains("is Disabled, not Enabled", e.Message, StringComparison.Ordinal);

        using var missing = new AwsKmsKeyProvider(A.Kms, "alias/dsx-nonexistent-" + Guid.NewGuid().ToString("N")[..8]);
        var m = await Assert.ThrowsAsync<ServerSecretException>(() => ServerSecretsServiceCollectionExtensions.CheckAsync(new ServerSecretProtector(missing), Ct));
        Assert.Contains("AWS KMS refused to describe", m.Message, StringComparison.Ordinal);
    }
}
