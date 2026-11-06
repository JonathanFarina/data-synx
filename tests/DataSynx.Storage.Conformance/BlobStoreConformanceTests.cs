using Xunit;

namespace DataSynx.Storage.Conformance;

/// <summary>
/// Derive from this in a provider's test project and implement <see cref="CreateStoreAsync"/>; every
/// check in <see cref="BlobStoreChecks"/> then runs as a test. A provider is done only at 100%
/// (GUARDRAILS G3.3).
/// </summary>
public abstract class BlobStoreConformanceTests : IAsyncLifetime
{
    private IStoreUnderTest? _store;

    /// <summary>The store for the current test.</summary>
    protected IStoreUnderTest Store => _store ?? throw new InvalidOperationException("Not initialised.");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Creates a fresh, isolated store instance.</summary>
    protected abstract Task<IStoreUnderTest> CreateStoreAsync();

    /// <inheritdoc />
    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_store is not null)
        {
            await _store.DisposeAsync();
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public Task WriteThenHeadAndRead() => BlobStoreChecks.WriteThenHeadAndRead(Store, Ct);

    [Fact]
    public Task RangedReadsReturnExactBytes() => BlobStoreChecks.RangedReadsReturnExactBytes(Store, Ct);

    [Fact]
    public Task MissingObjects() => BlobStoreChecks.MissingObjects(Store, Ct);

    [Fact]
    public Task DeleteIsIdempotent() => BlobStoreChecks.DeleteIsIdempotent(Store, Ct);

    [Fact]
    public Task WriteRejectsWrongChecksumOrLength() => BlobStoreChecks.WriteRejectsWrongChecksumOrLength(Store, Ct);

    [Fact]
    public Task UploadAndDownloadTickets() => BlobStoreChecks.UploadAndDownloadTickets(Store, Ct);

    [Fact]
    public Task UploadTicketRejectsCorruptedBody() => BlobStoreChecks.UploadTicketRejectsCorruptedBody(Store, Ct);

    [Fact]
    public Task TicketsExpire() => BlobStoreChecks.TicketsExpire(Store, Ct);

    [Fact]
    public Task TicketLifetimeIsValidated() => BlobStoreChecks.TicketLifetimeIsValidated(Store, Ct);

    [Fact]
    public Task ListingPagesThroughEverything() => BlobStoreChecks.ListingPagesThroughEverything(Store, Ct);

    [Fact]
    public Task LargeObjects() => BlobStoreChecks.LargeObjects(Store, Ct);

    [Fact]
    public Task ConcurrentUploads() => BlobStoreChecks.ConcurrentUploads(Store, Ct);
}
