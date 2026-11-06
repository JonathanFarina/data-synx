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
    public async ValueTask InitializeAsync()
    {
        _store = await CreateStoreAsync();
        var unknown = _store.EmulatorGaps.Keys.Where(k => !BlobStoreChecks.All.ContainsKey(k)).ToList();
        if (unknown.Count > 0)
        {
            throw new InvalidOperationException("Unknown checks declared as emulator gaps: " + string.Join(", ", unknown));
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_store is not null)
        {
            await _store.DisposeAsync();
        }

        GC.SuppressFinalize(this);
    }

    private Task Run(string name, Func<IStoreUnderTest, CancellationToken, Task> check)
    {
        if (Store.EmulatorGaps.TryGetValue(name, out var reason))
        {
            Assert.Skip($"Emulator can't enforce this ({reason}); covered by the real-store run.");
        }

        return check(Store, Ct);
    }

    [Fact]
    public Task WriteThenHeadAndRead() => Run(nameof(BlobStoreChecks.WriteThenHeadAndRead), BlobStoreChecks.WriteThenHeadAndRead);

    [Fact]
    public Task RangedReadsReturnExactBytes() => Run(nameof(BlobStoreChecks.RangedReadsReturnExactBytes), BlobStoreChecks.RangedReadsReturnExactBytes);

    [Fact]
    public Task MissingObjects() => Run(nameof(BlobStoreChecks.MissingObjects), BlobStoreChecks.MissingObjects);

    [Fact]
    public Task DeleteIsIdempotent() => Run(nameof(BlobStoreChecks.DeleteIsIdempotent), BlobStoreChecks.DeleteIsIdempotent);

    [Fact]
    public Task WriteRejectsWrongChecksumOrLength() => Run(nameof(BlobStoreChecks.WriteRejectsWrongChecksumOrLength), BlobStoreChecks.WriteRejectsWrongChecksumOrLength);

    [Fact]
    public Task UploadAndDownloadTickets() => Run(nameof(BlobStoreChecks.UploadAndDownloadTickets), BlobStoreChecks.UploadAndDownloadTickets);

    [Fact]
    public Task UploadTicketRejectsCorruptedBody() => Run(nameof(BlobStoreChecks.UploadTicketRejectsCorruptedBody), BlobStoreChecks.UploadTicketRejectsCorruptedBody);

    [Fact]
    public Task TicketsExpire() => Run(nameof(BlobStoreChecks.TicketsExpire), BlobStoreChecks.TicketsExpire);

    [Fact]
    public Task TicketLifetimeIsValidated() => Run(nameof(BlobStoreChecks.TicketLifetimeIsValidated), BlobStoreChecks.TicketLifetimeIsValidated);

    [Fact]
    public Task ListingPagesThroughEverything() => Run(nameof(BlobStoreChecks.ListingPagesThroughEverything), BlobStoreChecks.ListingPagesThroughEverything);

    [Fact]
    public Task LargeObjects() => Run(nameof(BlobStoreChecks.LargeObjects), BlobStoreChecks.LargeObjects);

    [Fact]
    public Task ConcurrentUploads() => Run(nameof(BlobStoreChecks.ConcurrentUploads), BlobStoreChecks.ConcurrentUploads);
}
