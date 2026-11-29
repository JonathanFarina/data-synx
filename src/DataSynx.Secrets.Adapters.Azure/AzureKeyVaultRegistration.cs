using DataSynx.Secrets;
using Microsoft.Extensions.DependencyInjection;
using static DataSynx.Secrets.ServerSecretsServiceCollectionExtensions;

namespace DataSynx.Secrets.Adapters.Azure;

/// <summary>Makes <c>ServerKeys:Provider = azure-key-vault</c> available.</summary>
public static class AzureKeyVaultRegistration
{
    /// <summary>The kind: <c>KeyId</c> (the key's URL), optionally <c>ManagedIdentityClientId</c>.</summary>
    public static ServerKeyProviderKind Kind { get; } = new("azure-key-vault", ["KeyId", "ManagedIdentityClientId"], s => new AzureKeyVaultKeyProvider(new AzureKeyVaultKeyProviderOptions
    {
        KeyId = Url(s, "KeyId", Required(s, "KeyId")),
        ManagedIdentityClientId = Optional(s, "ManagedIdentityClientId"),
    }));

    /// <summary>Registers it with <see cref="ServerSecretsServiceCollectionExtensions.AddServerSecrets"/>.</summary>
    public static IServiceCollection AddAzureKeyVaultKeyProvider(this IServiceCollection services) => services.AddServerKeyProvider(Kind);
}
