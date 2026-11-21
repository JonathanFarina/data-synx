using DataSynx.Storage.FileSystem;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DataSynx.Storage.Registry;

/// <summary>Registers the store registry.</summary>
public static class StoreRegistryServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="StoreRegistry"/> (kept current by <see cref="StoreRegistryListener"/>) and
    /// <see cref="StoreAdministration"/>. Needs the database and server secrets. Registry file-system stores are served
    /// by the file-system ticket endpoint alongside any configured ones.
    /// </summary>
    public static IServiceCollection AddStoreRegistry(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<StoreRegistry>();
        services.AddSingleton<IFileSystemStoreSource>(sp => sp.GetRequiredService<StoreRegistry>());
        services.AddSingleton<StoreAdministration>();
        services.AddHostedService<StoreRegistryListener>();
        return services;
    }
}
