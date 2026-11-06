using System.Web;
using DataSynx.Core.Crypto;
using DataSynx.Core.Transfer;
using DataSynx.Storage.Conformance;

namespace DataSynx.Storage.S3.Tests;

/// <summary>100% of the conformance suite against a real S3 endpoint (GUARDRAILS G3.3).</summary>
public sealed class S3ConformanceTests : BlobStoreConformanceTests
{
    protected override Task<IStoreUnderTest> CreateStoreAsync() => S3StoreUnderTest.CreateAsync();
}

/// <summary>Ticket shape, configuration and hygiene: no server needed (pre-signing is offline).</summary>
public sealed class S3StoreTests
{
    private const string Secret = "TEST-ONLY-NOT-A-REAL-SECRET-0123456789ab";

    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(15);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static S3StoreOptions Options(Uri? endpoint = null, string prefix = "", bool? sha = null) => new()
    {
        Id = "s3-unit",
        Bucket = "my-bucket",
        Region = "eu-west-2",
        ServiceUrl = endpoint,
        KeyPrefix = prefix,
        AccessKeyId = "AKIATESTONLY0000",
        SecretAccessKey = Secret,
        UseSha256Checksum = sha,
    };

    [Fact]
    public async Task Upload_ticket_signs_the_md5_and_hides_the_secret()
    {
        using var store = new S3BlobStore(Options(new Uri("http://127.0.0.1:8333"), "dsx/"));
        var data = new byte[] { 1, 2, 3 };
        var c = BlobChecksum.Compute(data);
        var t = await store.CreateUploadTicketAsync(new BlobKey("p/abc"), data.Length, c, Ttl, Ct);

        Assert.Equal("PUT", t.Method);
        Assert.Equal("http", t.Url.Scheme);
        Assert.Equal("/my-bucket/dsx/p/abc", t.Url.AbsolutePath); // path style for custom endpoints, with key prefix
        var q = HttpUtility.ParseQueryString(t.Url.Query);
        Assert.Contains("content-md5", q["X-Amz-SignedHeaders"]!.Split(';'));
        Assert.Equal("900", q["X-Amz-Expires"]);
        Assert.Equal(c.Md5Base64, t.Headers["Content-MD5"]);
        Assert.False(t.Headers.ContainsKey("x-amz-checksum-sha256")); // S3-compatible: off unless confirmed
        Assert.DoesNotContain(Secret, t.Url.AbsoluteUri, StringComparison.Ordinal);
        Assert.DoesNotContain("X-Amz-Signature", t.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Aws_tickets_are_https_virtual_hosted_and_sign_sha256_too()
    {
        using var store = new S3BlobStore(Options());
        var c = BlobChecksum.Compute([1]);
        var t = await store.CreateUploadTicketAsync(new BlobKey("k"), 1, c, Ttl, Ct);
        Assert.Equal("https", t.Url.Scheme);
        Assert.StartsWith("my-bucket.", t.Url.Host, StringComparison.Ordinal);
        Assert.Contains("eu-west-2", t.Url.Host, StringComparison.Ordinal);
        Assert.Equal(c.Sha256Base64, t.Headers["x-amz-checksum-sha256"]);
        var signed = HttpUtility.ParseQueryString(t.Url.Query)["X-Amz-SignedHeaders"]!.Split(';');
        Assert.Contains("content-md5", signed);
        Assert.Contains("x-amz-checksum-sha256", signed);
    }

    [Fact]
    public async Task Download_ticket_carries_the_range_as_a_header()
    {
        using var store = new S3BlobStore(Options(new Uri("http://127.0.0.1:8333")));
        var t = await store.CreateDownloadTicketAsync(new BlobKey("k"), new ByteRange(10, 5), Ttl, Ct);
        Assert.Equal("GET", t.Method);
        Assert.Equal("bytes=10-14", t.Headers["Range"]);
        Assert.Equal(new ByteRange(10, 5), t.Range);
    }

    [Fact]
    public async Task Ticket_lifetime_is_bounded()
    {
        using var store = new S3BlobStore(Options());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.CreateDownloadTicketAsync(new BlobKey("k"), null, TimeSpan.FromHours(13), Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.CreateDownloadTicketAsync(new BlobKey("k"), null, TimeSpan.Zero, Ct));
    }

    [Fact]
    public void Invalid_options_are_refused()
    {
        Assert.Throws<ArgumentException>(() => new S3BlobStore(Options().Also(o => o.Bucket = "")));
        Assert.Throws<ArgumentException>(() => new S3BlobStore(Options().Also(o => o.KeyPrefix = "Bad Prefix/")));
        Assert.Throws<ArgumentException>(() => new S3BlobStore(Options().Also(o => o.SecretAccessKey = null)));
        Assert.Throws<ArgumentException>(() => new S3BlobStore(Options().Also(o => o.ServiceUrl = new Uri("ftp://x.example"))));
        Assert.Throws<ArgumentException>(() => new S3BlobStore(Options().Also(o => o.MaxTicketTtl = TimeSpan.FromDays(8))));
        Assert.Throws<ArgumentException>(() => new S3BlobStore(Options().Also(o => o.Id = "Bad_Id")));
        Assert.Throws<ArgumentOutOfRangeException>(() => new S3BlobStore(Options().Also(o => o.ListPageSize = 1001)));
    }

    [Fact]
    public void Credential_chain_is_used_when_no_keys_are_given()
    {
        using var store = new S3BlobStore(Options().Also(o =>
        {
            o.AccessKeyId = null;
            o.SecretAccessKey = null;
        }));
        Assert.Equal("s3-unit", store.Id.Value);
    }

    // ---- ExactLengthStream ----

    [Fact]
    public async Task Exact_source_reads_through()
    {
        var s = new ExactLengthStream(new MemoryStream([1, 2, 3, 4, 5]), 5);
        using var ms = new MemoryStream();
        await s.CopyToAsync(ms, 2, Ct);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, ms.ToArray());
    }

    [Fact]
    public async Task Short_source_fails()
    {
        var s = new ExactLengthStream(new MemoryStream([1, 2, 3]), 5);
        await Assert.ThrowsAsync<ExactLengthStream.LengthMismatchException>(() => s.CopyToAsync(Stream.Null, Ct));
    }

    [Fact]
    public async Task Long_source_fails_before_the_last_bytes_are_handed_over()
    {
        var s = new ExactLengthStream(new MemoryStream([1, 2, 3, 4, 5, 6]), 5);
        var buffer = new byte[3];
        Assert.Equal(3, await s.ReadAsync(buffer, Ct));
        await Assert.ThrowsAsync<ExactLengthStream.LengthMismatchException>(async () => _ = await s.ReadAsync(buffer, Ct));

        var sync = new ExactLengthStream(new MemoryStream([1, 2, 3, 4, 5, 6]), 5);
        Assert.Equal(3, sync.Read(buffer, 0, 3));
        Assert.Throws<ExactLengthStream.LengthMismatchException>(() => sync.Read(buffer, 0, 3));
    }
}

internal static class OptionsExtensions
{
    public static S3StoreOptions Also(this S3StoreOptions o, Action<S3StoreOptions> change)
    {
        change(o);
        return o;
    }
}
