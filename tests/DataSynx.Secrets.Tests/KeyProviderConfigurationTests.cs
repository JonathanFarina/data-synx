using DataSynx.Secrets.Adapters.Aws;
using DataSynx.Secrets.Adapters.Azure;
using DataSynx.Secrets.Adapters.Gcp;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DataSynx.Secrets.Tests;

/// <summary>Choosing and configuring a master-key provider (F-2.10), as the API and Workers hosts do.</summary>
public sealed class KeyProviderConfigurationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IHost Host(Dictionary<string, string?> settings, bool adapters = true)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(settings);
        var services = builder.Services.AddServerSecrets(builder.Configuration.GetSection("ServerKeys"));
        if (adapters)
        {
            services.AddAwsKmsKeyProvider().AddAzureKeyVaultKeyProvider().AddGcpKmsKeyProvider();
        }

        return builder.Build();
    }

    public static TheoryData<string, string, Type> Kinds() => new()
    {
        { "aws-kms", "KeyId=alias/datasynx;Region=eu-west-2", typeof(AwsKmsKeyProvider) },
        { "azure-key-vault", "KeyId=https://dsx.vault.azure.net/keys/datasynx;ManagedIdentityClientId=00000000-0000-0000-0000-000000000001", typeof(AzureKeyVaultKeyProvider) },
        { "gcp-kms", "KeyName=projects/datasynx-prod/locations/europe-west2/keyRings/server/cryptoKeys/master", typeof(GcpKmsKeyProvider) },
        { "vault", "Address=https://vault.internal:8200;Key=datasynx;TokenFile=/var/run/vault/token;Mount=kv-transit;Namespace=ops", typeof(TransitKeyProvider) },
    };

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Each_provider_is_chosen_by_name_with_its_settings(string provider, string settings, Type expected)
    {
        var config = new Dictionary<string, string?> { ["ServerKeys:Provider"] = provider };
        foreach (var pair in settings.Split(';'))
        {
            config["ServerKeys:" + pair.Split('=', 2)[0]] = pair.Split('=', 2)[1];
        }

        using var host = Host(config);
        Assert.IsType(expected, host.Services.GetRequiredService<IServerKeyProvider>());
        Assert.Null(host.Services.GetRequiredService<ServerSecretProtector>().Previous);
    }

    [Theory]
    [InlineData("aws-kms", "KeyArn", "alias/x", null, "KeyArn isn't a setting of the 'aws-kms' provider (it takes KeyId, Region, ServiceUrl)")]
    [InlineData("azure-key-vault", "KeyId", "not a url", null, "KeyId must be a URL")]
    [InlineData("azure-key-vault", "KeyId", "https://dsx.vault.azure.net/secrets/x", null, "must be a URL such as https://my-vault.vault.azure.net/keys/datasynx")]
    [InlineData("gcp-kms", "KeyName", "projects/p/keyRings/r", null, "projects/<project>/locations/<location>/keyRings/<ring>/cryptoKeys/<key>")]
    [InlineData("vault", "Address", "https://vault.internal", null, "Key is required for the 'vault' key provider")]
    [InlineData("vault", "Address", "https://vault.internal", "Key=k", "Set exactly one of Token and TokenFile")]
    [InlineData("local", "KeyringPath", "/etc/keyring.json", null, "KeyringPath isn't a setting of the 'local' provider")]
    public void A_wrong_or_missing_setting_stops_the_host_and_says_which(string provider, string name, string value, string? more, string expected)
    {
        var config = new Dictionary<string, string?> { ["ServerKeys:Provider"] = provider, ["ServerKeys:" + name] = value };
        if (more is not null)
        {
            config["ServerKeys:" + more.Split('=')[0]] = more.Split('=')[1];
        }

        using var host = Host(config);
        var e = Assert.Throws<InvalidOperationException>(() => host.Services.GetRequiredService<ServerSecretProtector>());
        Assert.Contains(expected, e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_cloud_provider_whose_adapter_isnt_installed_says_so()
    {
        using var host = Host(new() { ["ServerKeys:Provider"] = "aws-kms", ["ServerKeys:KeyId"] = "alias/x" }, adapters: false);
        var e = Assert.Throws<InvalidOperationException>(() => host.Services.GetRequiredService<ServerSecretProtector>());
        Assert.Equal("Unknown server key provider 'aws-kms' (its adapter isn't installed in this host). Available: local, vault.", e.Message);
    }

    [Fact]
    public void A_previous_provider_is_configured_beside_the_current_one_and_cant_nest()
    {
        using var host = Host(new()
        {
            ["ServerKeys:Provider"] = "gcp-kms",
            ["ServerKeys:KeyName"] = "projects/datasynx-prod/locations/global/keyRings/server/cryptoKeys/master",
            ["ServerKeys:Previous:KeyringJson"] = LocalKeyringProvider.NewKeyringJson("2026-01"),
        });
        var protector = host.Services.GetRequiredService<ServerSecretProtector>();
        Assert.IsType<GcpKmsKeyProvider>(protector.Provider);
        Assert.IsType<LocalKeyringProvider>(protector.Previous);

        using var nested = Host(new()
        {
            ["ServerKeys:KeyringJson"] = LocalKeyringProvider.NewKeyringJson("2026-03"),
            ["ServerKeys:Previous:KeyringJson"] = LocalKeyringProvider.NewKeyringJson("2026-02"),
            ["ServerKeys:Previous:Previous:KeyringJson"] = LocalKeyringProvider.NewKeyringJson("2026-01"),
        });
        var e = Assert.Throws<InvalidOperationException>(() => nested.Services.GetRequiredService<ServerSecretProtector>());
        Assert.Contains("finish one move before starting another", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unreachable_provider_stops_the_host_at_start_up()
    {
        using var host = Host(new() { ["ServerKeys:Provider"] = "vault", ["ServerKeys:Address"] = "http://127.0.0.1:1", ["ServerKeys:Key"] = "k", ["ServerKeys:Token"] = "s.secret-token" });
        var e = await Assert.ThrowsAsync<ServerSecretException>(() => host.StartAsync(Ct));
        Assert.Contains("Can't reach Vault at http://127.0.0.1:1/", e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("s.secret-token", e.Message, StringComparison.Ordinal);
    }
}
