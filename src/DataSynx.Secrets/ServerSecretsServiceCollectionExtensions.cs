using DataSynx.Core.Crypto;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DataSynx.Secrets;

/// <summary>A kind of master-key provider that can be configured by name (F-2.10).</summary>
/// <param name="Name">The <c>Provider</c> setting that selects it, e.g. <c>aws-kms</c>.</param>
/// <param name="Settings">Its settings; any other is refused, so a typo stops the host instead of being ignored.</param>
/// <param name="Create">Makes it from its configuration section (settings checked first). Throws <see cref="ArgumentException"/> for bad values.</param>
public sealed record ServerKeyProviderKind(string Name, IReadOnlyList<string> Settings, Func<IConfiguration, IServerKeyProvider> Create);

/// <summary>Registers the master-key provider and <see cref="ServerSecretProtector"/>.</summary>
public static class ServerSecretsServiceCollectionExtensions
{
    /// <summary>The kinds built in: the local keyring (the portable default) and Vault / OpenBao Transit.</summary>
    public static IReadOnlyList<ServerKeyProviderKind> BuiltIn { get; } =
    [
        new("local", ["KeyringFile", "KeyringJson"], Local),
        new("vault", ["Address", "Mount", "Key", "Token", "TokenFile", "Namespace", "CaFile"], s => new TransitKeyProvider(new TransitKeyProviderOptions
        {
            Address = Url(s, "Address", Required(s, "Address")),
            Mount = Optional(s, "Mount") ?? "transit",
            Key = Required(s, "Key"),
            Token = Optional(s, "Token"),
            TokenFile = Optional(s, "TokenFile"),
            Namespace = Optional(s, "Namespace"),
            CaFile = Optional(s, "CaFile"),
        })),
    ];

    /// <summary>
    /// Registers the master-key provider from <paramref name="section"/> (normally <c>ServerKeys</c>). <c>Provider</c>
    /// names its kind: <c>local</c> (the default: exactly one of <c>KeyringFile</c>, e.g. a mounted Kubernetes secret,
    /// or <c>KeyringJson</c>, e.g. from <c>ServerKeys__KeyringJson</c>), <c>vault</c> (Vault or OpenBao Transit:
    /// <c>Address</c>, <c>Key</c>, one of <c>Token</c> / <c>TokenFile</c>, optionally <c>Mount</c>, <c>Namespace</c>,
    /// <c>CaFile</c>), or a kind an adapter added with <see cref="AddServerKeyProvider"/> (<c>aws-kms</c>,
    /// <c>azure-key-vault</c>, <c>gcp-kms</c>). A <c>Previous</c> sub-section, shaped the same, names the provider being
    /// moved away from: its secrets still open, and the Workers re-wrap them onto the new one. Made when first needed;
    /// at host start-up the provider connects and wraps and unwraps a test key, and a missing, invalid or unreachable
    /// provider stops the host.
    /// </summary>
    public static IServiceCollection AddServerSecrets(this IServiceCollection services, IConfiguration section)
    {
        ArgumentNullException.ThrowIfNull(section);
        services.AddSingleton(sp =>
        {
            var kinds = BuiltIn.Concat(sp.GetServices<ServerKeyProviderKind>()).ToList();
            var previous = section.GetSection("Previous");
            return new ServerKeyProviders(Create(section, kinds), previous.GetChildren().Any() ? CreatePrevious(previous, kinds) : null);
        });
        services.AddSingleton<IServerKeyProvider>(sp => sp.GetRequiredService<ServerKeyProviders>().Current);
        services.AddSingleton(sp =>
        {
            var p = sp.GetRequiredService<ServerKeyProviders>();
            return new ServerSecretProtector(p.Current, p.Previous);
        });
        services.AddHostedService<ServerKeyStartup>();
        return services;
    }

    /// <summary>Makes a kind of provider available to <see cref="AddServerSecrets"/> (what each adapter's registration calls).</summary>
    public static IServiceCollection AddServerKeyProvider(this IServiceCollection services, ServerKeyProviderKind kind)
    {
        ArgumentNullException.ThrowIfNull(kind);
        services.AddSingleton(kind);
        return services;
    }

    /// <summary>Connects the providers and proves the current one can wrap and unwrap (what host start-up does).</summary>
    /// <exception cref="ServerSecretException">It can't.</exception>
    public static async Task CheckAsync(ServerSecretProtector protector, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(protector);
        await protector.Provider.InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (protector.Previous is { } previous)
        {
            await previous.InitializeAsync(cancellationToken).ConfigureAwait(false);
        }

        using var probe = SecretBytes.Random(32);
        var wrapped = await protector.Provider.WrapAsync(probe, "server-key-check", cancellationToken).ConfigureAwait(false);
        using var back = await protector.Provider.UnwrapAsync(wrapped, "server-key-check", cancellationToken).ConfigureAwait(false);
        if (!back.Span.SequenceEqual(probe.Span))
        {
            throw new ServerSecretException($"Key provider '{protector.Provider.Name}' gave back a different key than it wrapped.");
        }
    }

    /// <summary>A required setting of a provider's section.</summary>
    /// <exception cref="ArgumentException">Missing.</exception>
    public static string Required(IConfiguration section, string name) =>
        section?[name] is { Length: > 0 } v ? v : throw new ArgumentException($"{name} is required for the '{section?["Provider"] ?? "local"}' key provider (see docs/runbooks/server-master-keys.md).");

    /// <summary>An optional setting.</summary>
    public static string? Optional(IConfiguration section, string name) => section?[name] is { Length: > 0 } v ? v : null;

    /// <summary>A setting that must be an absolute URL.</summary>
    /// <exception cref="ArgumentException">It isn't.</exception>
    public static Uri Url(IConfiguration section, string name, string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var u) ? u : throw new ArgumentException($"{name} must be a URL.");

    internal static IServerKeyProvider CreatePrevious(IConfiguration section, IReadOnlyList<ServerKeyProviderKind> kinds)
    {
        if (section.GetSection("Previous").GetChildren().Any())
        {
            throw new InvalidOperationException("ServerKeys:Previous can't have a Previous of its own: finish one move before starting another.");
        }

        return Create(section, kinds);
    }

    internal static IServerKeyProvider Create(IConfiguration section, IReadOnlyList<ServerKeyProviderKind> kinds)
    {
        var path = (section as IConfigurationSection)?.Path ?? "ServerKeys";
        var name = section["Provider"] ?? "local";
        if (kinds.FirstOrDefault(k => k.Name == name) is not { } kind)
        {
            var hint = name is "aws-kms" or "azure-key-vault" or "gcp-kms" ? " (its adapter isn't installed in this host)" : string.Empty;
            throw new InvalidOperationException($"Unknown server key provider '{name}'{hint}. Available: {string.Join(", ", kinds.Select(k => k.Name))}.");
        }

        var unknown = section.GetChildren().Select(c => c.Key).Where(k => k is not ("Provider" or "Previous") && !kind.Settings.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList();
        if (unknown.Count > 0)
        {
            throw new InvalidOperationException($"{path}: {string.Join(", ", unknown)} isn't a setting of the '{name}' provider (it takes {string.Join(", ", kind.Settings)}).");
        }

        try
        {
            return kind.Create(section);
        }
        catch (ArgumentException e)
        {
            throw new InvalidOperationException($"{path}: {e.Message}", e);
        }
    }

    private static LocalKeyringProvider Local(IConfiguration section)
    {
        var path = (section as IConfigurationSection)?.Path ?? "ServerKeys";
        var file = section["KeyringFile"];
        var json = section["KeyringJson"];
        return (string.IsNullOrWhiteSpace(file), string.IsNullOrWhiteSpace(json)) switch
        {
            (false, true) => LocalKeyringProvider.FromFile(file!),
            (true, false) => LocalKeyringProvider.FromJson(json!),
            (true, true) => throw new InvalidOperationException($"No master keyring configured: set {path}:KeyringFile or :KeyringJson (see docs/runbooks/server-master-keys.md)."),
            _ => throw new InvalidOperationException("Set only one of KeyringFile and KeyringJson."),
        };
    }

    /// <summary>The configured providers.</summary>
    /// <param name="Current">What new secrets use.</param>
    /// <param name="Previous">What's being moved away from, if anything.</param>
    internal sealed record ServerKeyProviders(IServerKeyProvider Current, IServerKeyProvider? Previous);

    private sealed class ServerKeyStartup(ServerSecretProtector protector) : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            try
            {
                await CheckAsync(protector, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
            {
                throw new ServerSecretException($"Key provider '{protector.Provider.Name}' didn't answer within 60 seconds.", e);
            }
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
