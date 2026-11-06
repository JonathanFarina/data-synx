using System.Web;
using DataSynx.Core.Crypto;
using DataSynx.Core.Transfer;
using DataSynx.Storage.Conformance;

namespace DataSynx.Storage.Azure.Tests;

/// <summary>100% of the conformance suite against a real Azure Blob endpoint (GUARDRAILS G3.3).</summary>
public sealed class AzureConformanceTests : BlobStoreConformanceTests
{
    protected override Task<IStoreUnderTest> CreateStoreAsync() => AzureStoreUnderTest.CreateAsync();
}

/// <summary>Ticket shape, configuration and hygiene: no server needed (SAS signing is offline).</summary>
public sealed class AzureStoreTests
{
    // Not a real key: 64 random-looking bytes, base64. SAS signing just needs valid base64.
    private static readonly string FakeKey = Convert.ToBase64String(Enumerable.Range(0, 64).Select(i => (byte)(i * 37)).ToArray());

    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(15);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AzureBlobStoreOptions Options(string url = "https://acct.blob.core.windows.net", string prefix = "") => new()
    {
        Id = "azure-unit",
        ServiceUrl = new Uri(url),
        AccountName = "acct",
        AccountKey = FakeKey,
        Container = "packs",
        KeyPrefix = prefix,
    };

    [Fact]
    public async Task Upload_ticket_is_a_create_write_sas_with_md5_and_blob_type()
    {
        var store = new AzureBlobStore(Options(prefix: "dsx/"));
        var c = BlobChecksum.Compute([1, 2, 3]);
        var t = await store.CreateUploadTicketAsync(new BlobKey("p/abc"), 3, c, Ttl, Ct);
        Assert.Equal("PUT", t.Method);
        Assert.Equal("https", t.Url.Scheme);
        Assert.Equal("/packs/dsx/p/abc", t.Url.AbsolutePath);
        var q = HttpUtility.ParseQueryString(t.Url.Query);
        Assert.Equal("cw", q["sp"]);
        Assert.Equal("b", q["sr"]);
        Assert.Equal("https", q["spr"]);
        Assert.NotNull(q["sig"]);
        Assert.Equal("BlockBlob", t.Headers["x-ms-blob-type"]);
        Assert.Equal(c.Md5Base64, t.Headers["Content-MD5"]);
        Assert.DoesNotContain(FakeKey, t.Url.AbsoluteUri, StringComparison.Ordinal);
        Assert.DoesNotContain("sig=", t.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Download_ticket_is_read_only_with_range_header()
    {
        var store = new AzureBlobStore(Options());
        var t = await store.CreateDownloadTicketAsync(new BlobKey("k"), new ByteRange(0, 10), Ttl, Ct);
        Assert.Equal("r", HttpUtility.ParseQueryString(t.Url.Query)["sp"]);
        Assert.Equal("bytes=0-9", t.Headers["Range"]);
    }

    [Fact]
    public async Task Ticket_expiry_matches_the_sas()
    {
        var store = new AzureBlobStore(Options());
        var t = await store.CreateDownloadTicketAsync(new BlobKey("k"), null, Ttl, Ct);
        var se = DateTimeOffset.Parse(HttpUtility.ParseQueryString(t.Url.Query)["se"]!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.True((t.ExpiresAt - se).Duration() < TimeSpan.FromSeconds(1), $"{t.ExpiresAt:O} vs {se:O}");
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.CreateDownloadTicketAsync(new BlobKey("k"), null, TimeSpan.FromHours(13), Ct));
    }

    [Fact]
    public async Task Http_endpoints_allow_http_sas_for_the_emulator()
    {
        var store = new AzureBlobStore(Options("http://127.0.0.1:10000/acct"));
        var t = await store.CreateDownloadTicketAsync(new BlobKey("k"), null, Ttl, Ct);
        Assert.Equal("https,http", HttpUtility.ParseQueryString(t.Url.Query)["spr"]);
    }

    [Fact]
    public void Invalid_options_are_refused()
    {
        Assert.Throws<ArgumentException>(() => new AzureBlobStore(Change(o => o.Container = "")));
        Assert.Throws<ArgumentException>(() => new AzureBlobStore(Change(o => o.AccountKey = "")));
        Assert.Throws<ArgumentException>(() => new AzureBlobStore(Change(o => o.AccountKey = "not base64!")));
        Assert.Throws<ArgumentException>(() => new AzureBlobStore(Change(o => o.ServiceUrl = new Uri("ftp://x.example"))));
        Assert.Throws<ArgumentException>(() => new AzureBlobStore(Change(o => o.KeyPrefix = "Bad/")));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AzureBlobStore(Change(o => o.BlockBytes = 1000)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AzureBlobStore(Change(o => o.ListPageSize = 5001)));
    }

    private static AzureBlobStoreOptions Change(Action<AzureBlobStoreOptions> change)
    {
        var o = Options();
        change(o);
        return o;
    }
}
