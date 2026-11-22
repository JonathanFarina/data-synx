using DataSynx.Storage;
using DataSynx.Storage.Registry;

namespace DataSynx.Maintenance;

/// <summary>The stores maintenance works with: where an object lives, and where an account's new data goes.</summary>
public interface IMaintenanceStores
{
    /// <summary>The store with this ID (for reading and deleting).</summary>
    /// <exception cref="StoreUnavailableException">Unknown or can't be loaded.</exception>
    Task<IBlobStore> GetAsync(string storeId, CancellationToken cancellationToken);

    /// <summary>The store the account's new data is written to (for rewritten packs).</summary>
    /// <exception cref="StoreUnavailableException">None applies, or it's disabled or unavailable.</exception>
    Task<IBlobStore> WriteStoreAsync(Guid accountId, CancellationToken cancellationToken);
}

/// <summary>Maintenance stores from the admin store registry (F-2.7), kept current like the API's.</summary>
public sealed class RegistryMaintenanceStores(StoreRegistry registry) : IMaintenanceStores
{
    /// <inheritdoc />
    public Task<IBlobStore> GetAsync(string storeId, CancellationToken cancellationToken) => registry.GetAsync(storeId, cancellationToken);

    /// <inheritdoc />
    public Task<IBlobStore> WriteStoreAsync(Guid accountId, CancellationToken cancellationToken) => registry.ResolveWriteStoreAsync(accountId, cancellationToken);
}
