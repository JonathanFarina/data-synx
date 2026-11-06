using System.Security.Cryptography;
using System.Text.Json;
using DataSynx.Core.Crypto;
using DataSynx.Core.Transfer;
using DataSynx.Storage.Conformance;

namespace DataSynx.Storage.Gcs.Tests;

/// <summary>
/// The conformance suite against GCS: fake-gcs-server in CI with two declared emulator gaps (D-36), and real
/// GCS nightly with none (GUARDRAILS G3.3).
/// </summary>
public sealed class GcsConformanceTests : BlobStoreConformanceTests
{
    protected override Task<IStoreUnderTest> CreateStoreAsync() => GcsStoreUnderTest.CreateAsync();
}

/// <summary>The independent V4 verifier agrees with Google's published conformance vectors.</summary>
public sealed class GoogleV4VerifierTests
{
    private static readonly JsonElement Vectors =
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "golden", "gcs-v4-signatures.json"))).RootElement;

    private static RSA GooglePublicTestKey()
    {
        var sa = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "golden", "gcs-test-service-account.not-a-test.json"))).RootElement;
        var rsa = RSA.Create();
        rsa.ImportFromPem(sa.GetProperty("private_key").GetString());
        var pub = RSA.Create();
        pub.ImportRSAPublicKey(rsa.ExportRSAPublicKey(), out _);
        return pub;
    }

    public static TheoryData<string> Descriptions()
    {
        var d = new TheoryData<string>();
        foreach (var t in Vectors.GetProperty("signingV4Tests").EnumerateArray())
        {
            d.Add(t.GetProperty("description").GetString()!);
        }

        return d;
    }

    [Theory]
    [MemberData(nameof(Descriptions))]
    public void Google_vectors_verify_and_tampering_fails(string description)
    {
        var t = Vectors.GetProperty("signingV4Tests").EnumerateArray().Single(x => x.GetProperty("description").GetString() == description);
        var url = new Uri(t.GetProperty("expectedUrl").GetString()!);
        var method = t.GetProperty("method").GetString()!;
        var headers = t.TryGetProperty("headers", out var h)
            ? h.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var key = GooglePublicTestKey();

        Assert.True(GoogleV4Verifier.Verify(url, method, headers, key), "published vector should verify");
        Assert.False(GoogleV4Verifier.Verify(url, method == "GET" ? "PUT" : "GET", headers, key), "method is signed");
        Assert.False(GoogleV4Verifier.Verify(new Uri(url.AbsoluteUri.Replace(url.AbsolutePath, url.AbsolutePath + "x", StringComparison.Ordinal)), method, headers, key), "path is signed");
        foreach (var signed in headers.Keys.Where(k => GoogleV4Verifier.SignedHeaders(url).Contains(k.ToLowerInvariant())))
        {
            var changed = new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase) { [signed] = headers[signed] + "x" };
            Assert.False(GoogleV4Verifier.Verify(url, method, changed, key), $"header {signed} is signed");
        }
    }
}

/// <summary>DataSynx's tickets are valid V4 signed URLs that bind Content-MD5 (what real GCS enforces).</summary>
public sealed class GcsTicketTests : IDisposable
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(15);
    private readonly RSA _key;
    private readonly string _json;

    public GcsTicketTests() => (_json, _key) = GcsStoreUnderTest.NewServiceAccount();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _key.Dispose();

    private GcsBlobStore Store(Uri? endpoint = null, string prefix = "") => new(new GcsBlobStoreOptions
    {
        Id = "gcs-unit",
        Bucket = "my-bucket",
        ServiceAccountJson = _json,
        Endpoint = endpoint,
        UnauthenticatedServerAccess = endpoint is not null,
        KeyPrefix = prefix,
    });

    [Fact]
    public async Task Upload_ticket_signature_binds_content_md5()
    {
        using var store = Store(prefix: "dsx/");
        var c = BlobChecksum.Compute([1, 2, 3]);
        var t = await store.CreateUploadTicketAsync(new BlobKey("p/abc"), 3, c, Ttl, Ct);

        Assert.Equal("https://storage.googleapis.com/my-bucket/dsx/p/abc", t.Url.GetLeftPart(UriPartial.Path));
        Assert.Contains("content-md5", GoogleV4Verifier.SignedHeaders(t.Url));
        Assert.True(GoogleV4Verifier.Verify(t.Url, "PUT", t.Headers, _key));

        // A client sending a different MD5 (i.e. different bytes) no longer matches the signature, so GCS refuses it.
        var other = new Dictionary<string, string>(t.Headers) { ["Content-MD5"] = BlobChecksum.Compute([9]).Md5Base64 };
        Assert.False(GoogleV4Verifier.Verify(t.Url, "PUT", other, _key));
        Assert.False(GoogleV4Verifier.Verify(t.Url, "PUT", new Dictionary<string, string>(), _key));
        Assert.False(GoogleV4Verifier.Verify(t.Url, "GET", t.Headers, _key));
        Assert.DoesNotContain("X-Goog-Signature", t.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Download_ticket_is_a_signed_get_with_the_right_expiry()
    {
        using var store = Store();
        var t = await store.CreateDownloadTicketAsync(new BlobKey("k"), new ByteRange(5, 10), Ttl, Ct);
        Assert.True(GoogleV4Verifier.Verify(t.Url, "GET", new Dictionary<string, string>(), _key));
        Assert.Equal("bytes=5-14", t.Headers["Range"]);
        var q = GoogleV4Verifier.ParseQuery(t.Url.Query);
        var signedAt = DateTimeOffset.ParseExact(q["X-Goog-Date"], "yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal);
        var expiresAt = signedAt.AddSeconds(int.Parse(q["X-Goog-Expires"], System.Globalization.CultureInfo.InvariantCulture));
        Assert.True((expiresAt - t.ExpiresAt).Duration() <= TimeSpan.FromSeconds(2), $"{expiresAt:O} vs {t.ExpiresAt:O}");
    }

    [Fact]
    public async Task Emulator_tickets_point_at_the_emulator_path_style()
    {
        using var store = Store(new Uri("http://127.0.0.1:4443"));
        var t = await store.CreateDownloadTicketAsync(new BlobKey("k"), null, Ttl, Ct);
        Assert.Equal("http://127.0.0.1:4443/my-bucket/k", t.Url.GetLeftPart(UriPartial.Path));
        Assert.True(GoogleV4Verifier.Verify(t.Url, "GET", new Dictionary<string, string>(), _key));
    }

    [Fact]
    public async Task Ticket_lifetime_is_bounded()
    {
        using var store = Store();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.CreateDownloadTicketAsync(new BlobKey("k"), null, TimeSpan.FromHours(13), Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.CreateDownloadTicketAsync(new BlobKey("k"), null, TimeSpan.Zero, Ct));
    }

    [Fact]
    public void Invalid_options_are_refused()
    {
        GcsBlobStoreOptions Opts(Action<GcsBlobStoreOptions> change)
        {
            var o = new GcsBlobStoreOptions { Id = "gcs-unit", Bucket = "b", ServiceAccountJson = _json };
            change(o);
            return o;
        }

        Assert.Throws<ArgumentException>(() => new GcsBlobStore(Opts(o => o.Bucket = "")));
        Assert.Throws<ArgumentException>(() => new GcsBlobStore(Opts(o => o.ServiceAccountJson = "{}")));
        Assert.Throws<ArgumentException>(() => new GcsBlobStore(Opts(o => o.ServiceAccountJson = "not json")));
        Assert.Throws<ArgumentException>(() => new GcsBlobStore(Opts(o => o.UnauthenticatedServerAccess = true))); // emulator only
        Assert.Throws<ArgumentException>(() => new GcsBlobStore(Opts(o => o.MaxTicketTtl = TimeSpan.FromDays(8))));
        Assert.Throws<ArgumentException>(() => new GcsBlobStore(Opts(o => o.KeyPrefix = "Bad/")));
    }
}
