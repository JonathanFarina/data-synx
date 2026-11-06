using DataSynx.Storage.Conformance;

namespace DataSynx.Storage.Tests;

/// <summary>The suite passes against a correct store.</summary>
public sealed class ReferenceStoreConformanceTests : BlobStoreConformanceTests
{
    protected override async Task<IStoreUnderTest> CreateStoreAsync() => await ReferenceStoreUnderTest.StartAsync();
}

/// <summary>The suite catches each kind of broken store: every fault is caught by the named check.</summary>
public sealed class ConformanceSuiteCatchesBrokenStores
{
    public static TheoryData<Fault, string> Cases() => new()
    {
        { Fault.IgnoreChecksum, nameof(BlobStoreChecks.WriteRejectsWrongChecksumOrLength) },
        { Fault.IgnoreChecksum, nameof(BlobStoreChecks.UploadTicketRejectsCorruptedBody) },
        { Fault.TicketUploadKeepsCorruptBody, nameof(BlobStoreChecks.UploadTicketRejectsCorruptedBody) },
        { Fault.AcceptShortWrite, nameof(BlobStoreChecks.WriteRejectsWrongChecksumOrLength) },
        { Fault.IgnoreExpiry, nameof(BlobStoreChecks.TicketsExpire) },
        { Fault.NoTtlValidation, nameof(BlobStoreChecks.TicketLifetimeIsValidated) },
        { Fault.ListDropsPageBoundary, nameof(BlobStoreChecks.ListingPagesThroughEverything) },
        { Fault.ListUnordered, nameof(BlobStoreChecks.ListingPagesThroughEverything) },
        { Fault.RangeOffByOne, nameof(BlobStoreChecks.RangedReadsReturnExactBytes) },
        { Fault.RangeOffByOne, nameof(BlobStoreChecks.UploadAndDownloadTickets) },
        { Fault.RangeBeyondEndTruncates, nameof(BlobStoreChecks.RangedReadsReturnExactBytes) },
        // (Not UploadAndDownloadTickets: truncating a straddling range with an honest Content-Range is how S3
        // behaves, and the client's range check turns it into an error, so the ticket path allows it.)
        { Fault.DeleteMissingThrows, nameof(BlobStoreChecks.DeleteIsIdempotent) },
        { Fault.HeadReportsWrongLength, nameof(BlobStoreChecks.WriteThenHeadAndRead) },
        { Fault.MissingReturnsEmpty, nameof(BlobStoreChecks.MissingObjects) },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Fault_is_caught(Fault fault, string check)
    {
        await using var store = await ReferenceStoreUnderTest.StartAsync(fault);
        var e = await Record.ExceptionAsync(() => BlobStoreChecks.All[check](store, TestContext.Current.CancellationToken));
        Assert.NotNull(e);
    }

    [Fact]
    public void Every_fault_is_covered_by_a_case()
    {
        var covered = Cases().Select(row => (Fault)row.Data.Item1).ToHashSet();
        var all = Enum.GetValues<Fault>().Where(f => f != Fault.None);
        Assert.Empty(all.Except(covered));
    }

    [Fact]
    public void Every_check_is_a_test_in_the_base_class()
    {
        var facts = typeof(BlobStoreConformanceTests).GetMethods()
            .Where(m => m.GetCustomAttributes(typeof(FactAttribute), true).Length > 0)
            .Select(m => m.Name);
        Assert.Equal(BlobStoreChecks.All.Keys.Order(StringComparer.Ordinal), facts.Order(StringComparer.Ordinal));
    }
}

public sealed class BlobKeyTests
{
    [Theory]
    [InlineData("p/ab/0123")]
    [InlineData("a")]
    [InlineData("x.y_z-1/2")]
    public void Valid_keys(string k) => Assert.Equal(k, new BlobKey(k).Value);

    [Theory]
    [InlineData("")]
    [InlineData("/leading")]
    [InlineData("trailing/")]
    [InlineData("a//b")]
    [InlineData("a/../b")]
    [InlineData("./a")]
    [InlineData("Upper")]
    [InlineData("sp ace")]
    [InlineData("ü")]
    [InlineData("a?b")]
    [InlineData("a\\b")]
    public void Invalid_keys(string k) => Assert.Throws<ArgumentException>(() => new BlobKey(k));

    [Fact]
    public void Max_length() => Assert.Throws<ArgumentException>(() => new BlobKey(new string('a', 513)));

    [Fact]
    public void Ordering_is_ordinal() => Assert.True(new BlobKey("a/b") < new BlobKey("a0") && new BlobKey("B".ToLowerInvariant()) > new BlobKey("a"));

    [Theory]
    [InlineData("aws-euw2-primary")]
    [InlineData("a")]
    public void Valid_store_ids(string id) => Assert.Equal(id, new StoreId(id).Value);

    [Theory]
    [InlineData("")]
    [InlineData("1abc")]
    [InlineData("UPPER")]
    [InlineData("under_score")]
    public void Invalid_store_ids(string id) => Assert.Throws<ArgumentException>(() => new StoreId(id));
}
