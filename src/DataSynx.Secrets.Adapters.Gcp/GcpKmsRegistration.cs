using DataSynx.Secrets;
using Microsoft.Extensions.DependencyInjection;
using static DataSynx.Secrets.ServerSecretsServiceCollectionExtensions;

namespace DataSynx.Secrets.Adapters.Gcp;

/// <summary>Makes <c>ServerKeys:Provider = gcp-kms</c> available.</summary>
public static class GcpKmsRegistration
{
    /// <summary>The kind: <c>KeyName</c>, optionally <c>Endpoint</c>.</summary>
    public static ServerKeyProviderKind Kind { get; } = new("gcp-kms", ["KeyName", "Endpoint"], s => new GcpKmsKeyProvider(new GcpKmsKeyProviderOptions
    {
        KeyName = Required(s, "KeyName"),
        Endpoint = Optional(s, "Endpoint") is { } e ? Url(s, "Endpoint", e) : new Uri("https://cloudkms.googleapis.com/"),
    }));

    /// <summary>Registers it with <see cref="ServerSecretsServiceCollectionExtensions.AddServerSecrets"/>.</summary>
    public static IServiceCollection AddGcpKmsKeyProvider(this IServiceCollection services) => services.AddServerKeyProvider(Kind);
}
