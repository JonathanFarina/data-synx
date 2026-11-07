using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DataSynx.Secrets;

/// <summary>Registers the master-key provider and <see cref="ServerSecretProtector"/>.</summary>
public static class ServerSecretsServiceCollectionExtensions
{
    /// <summary>
    /// Registers the master-key provider from <paramref name="section"/> (normally <c>ServerKeys</c>):
    /// <c>Provider</c> = <c>local</c> (default) with exactly one of <c>KeyringFile</c> (a path, e.g. a mounted
    /// Kubernetes secret) or <c>KeyringJson</c> (inline, e.g. from the environment variable
    /// <c>ServerKeys__KeyringJson</c>). Read at host start-up; a missing or invalid keyring stops the host.
    /// </summary>
    public static IServiceCollection AddServerSecrets(this IServiceCollection services, IConfiguration section)
    {
        ArgumentNullException.ThrowIfNull(section);
        services.AddSingleton<IServerKeyProvider>(_ => Create(section));
        services.AddSingleton<ServerSecretProtector>();
        services.AddHostedService<ServerKeyStartup>();
        return services;
    }

    internal static IServerKeyProvider Create(IConfiguration section)
    {
        var provider = section["Provider"] ?? "local";
        if (provider != "local")
        {
            throw new InvalidOperationException($"Unknown server key provider '{provider}'. Available: local (external KMS adapters arrive with F-2.10).");
        }

        var file = section["KeyringFile"];
        var json = section["KeyringJson"];
        return (string.IsNullOrWhiteSpace(file), string.IsNullOrWhiteSpace(json)) switch
        {
            (false, true) => LocalKeyringProvider.FromFile(file!),
            (true, false) => LocalKeyringProvider.FromJson(json!),
            (true, true) => throw new InvalidOperationException($"No master keyring configured: set {(section as IConfigurationSection)?.Path ?? "ServerKeys"}:KeyringFile or :KeyringJson (see docs/runbooks/server-master-keys.md)."),
            _ => throw new InvalidOperationException("Set only one of KeyringFile and KeyringJson."),
        };
    }

    private sealed class ServerKeyStartup(IServerKeyProvider provider) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            _ = provider.ActiveKeyId;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
