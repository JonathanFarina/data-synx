using DataSynx.Secrets;
using Microsoft.Extensions.DependencyInjection;
using static DataSynx.Secrets.ServerSecretsServiceCollectionExtensions;

namespace DataSynx.Secrets.Adapters.Aws;

/// <summary>Makes <c>ServerKeys:Provider = aws-kms</c> available.</summary>
public static class AwsKmsRegistration
{
    /// <summary>The kind: <c>KeyId</c> (a key ARN, ID or alias), optionally <c>Region</c> and <c>ServiceUrl</c>.</summary>
    public static ServerKeyProviderKind Kind { get; } = new("aws-kms", ["KeyId", "Region", "ServiceUrl"], s => new AwsKmsKeyProvider(new AwsKmsKeyProviderOptions
    {
        KeyId = Required(s, "KeyId"),
        Region = Optional(s, "Region"),
        ServiceUrl = Optional(s, "ServiceUrl") is { } url ? Url(s, "ServiceUrl", url) : null,
    }));

    /// <summary>Registers it with <see cref="ServerSecretsServiceCollectionExtensions.AddServerSecrets"/>.</summary>
    public static IServiceCollection AddAwsKmsKeyProvider(this IServiceCollection services) => services.AddServerKeyProvider(Kind);
}
