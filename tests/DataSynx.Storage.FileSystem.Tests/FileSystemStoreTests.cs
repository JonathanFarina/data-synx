using DataSynx.Core.Crypto;
using DataSynx.Core.Transfer;
using DataSynx.Storage.Conformance;
using DataSynx.Transfer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DataSynx.Storage.FileSystem.Tests;

/// <summary>100% of the conformance suite, through the real HTTP endpoint (GUARDRAILS G3.3).</summary>
public sealed class FileSystemConformanceTests : BlobStoreConformanceTests
{
    protected override async Task<IStoreUnderTest> CreateStoreAsync() => await FileSystemHost.StartAsync();
}

public sealed class FileSystemStoreTests : IAsyncLifetime
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);
    private FileSystemHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private FileSystemBlobStore Store => _host.FsStore;

    public async ValueTask InitializeAsync() => _host = await FileSystemHost.StartAsync();

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private async Task Put(string key, byte[] data) =>
        await Store.WriteAsync(new BlobKey(key), new MemoryStream(data), data.Length, BlobChecksum.Compute(data), Ct);

    private static string Token(TransferTicket t) => t.Headers["Authorization"]["DataSynx-Ticket ".Length..];

    private async Task<int> Send(string method, Uri url, string? authorization, byte[]? body = null)
    {
        using var req = new HttpRequestMessage(new HttpMethod(method), url);
        if (body is not null)
        {
            req.Content = new ByteArrayContent(body);
        }

        if (authorization is not null)
        {
            req.Headers.TryAddWithoutValidation("Authorization", authorization);
        }

        using var resp = await _host.Http.SendAsync(req, Ct);
        return (int)resp.StatusCode;
    }

    private Task<int> Send(string method, TransferTicket t, string? token = null, byte[]? body = null) =>
        Send(method, t.Url, "DataSynx-Ticket " + (token ?? Token(t)), body);

    // ---- Tickets are unforgeable and fixed ----

    [Fact]
    public async Task Any_change_to_the_token_is_refused()
    {
        await Put("p/x", [1, 2, 3]);
        var t = await Store.CreateDownloadTicketAsync(new BlobKey("p/x"), null, Ttl, Ct);
        Assert.Equal(200, await Send("GET", t));
        var token = Token(t);
        for (var i = 0; i < token.Length; i++)
        {
            var c = token[i] == 'A' ? 'B' : 'A';
            Assert.Equal(403, await Send("GET", t, token[..i] + c + token[(i + 1)..]));
        }

        Assert.Equal(403, await Send("GET", t, token[..^1]));
        Assert.Equal(403, await Send("GET", t, token + "A"));
        Assert.Equal(403, await Send("GET", t, string.Empty));
        Assert.Equal(403, await Send("GET", t.Url, null));
        Assert.Equal(403, await Send("GET", t.Url, "Bearer " + token));
        Assert.Equal(403, await Send("GET", new Uri(t.Url.AbsoluteUri + "?t=" + token), null));
    }

    [Fact]
    public async Task Tickets_are_bound_to_their_store_and_method()
    {
        await Put("p/x", [1]);
        var down = await Store.CreateDownloadTicketAsync(new BlobKey("p/x"), null, Ttl, Ct);
        var up = await Store.CreateUploadTicketAsync(new BlobKey("p/y"), 1, BlobChecksum.Compute([1]), Ttl, Ct);

        // Same token presented at the other store's endpoint (different signing key) or an unknown store.
        var auth = down.Headers["Authorization"];
        Assert.Equal(403, await Send("GET", new Uri(down.Url.AbsoluteUri.Replace("/fs-a", "/fs-b", StringComparison.Ordinal)), auth));
        Assert.Equal(403, await Send("GET", new Uri(down.Url.AbsoluteUri.Replace("/fs-a", "/nope", StringComparison.Ordinal)), auth));
        Assert.Equal(403, await Send("GET", new Uri(down.Url.AbsoluteUri.Replace("/fs-a", "/BAD_ID", StringComparison.Ordinal)), auth));

        // Download token used to upload, and vice versa.
        Assert.Equal(403, await Send("PUT", down, body: [9]));
        Assert.Equal(403, await Send("GET", up));
        Assert.Equal(new byte[] { 1 }, await Read("p/x"));
    }

    [Fact]
    public async Task Signed_range_wins_over_the_request_header()
    {
        await Put("p/r", [0, 1, 2, 3, 4, 5, 6, 7, 8, 9]);
        var t = await Store.CreateDownloadTicketAsync(new BlobKey("p/r"), new ByteRange(2, 3), Ttl, Ct);
        using var req = new HttpRequestMessage(HttpMethod.Get, t.Url);
        req.Headers.TryAddWithoutValidation("Range", "bytes=0-9");
        req.Headers.TryAddWithoutValidation("Authorization", t.Headers["Authorization"]);
        using var resp = await _host.Http.SendAsync(req, Ct);
        Assert.Equal(206, (int)resp.StatusCode);
        Assert.Equal(new byte[] { 2, 3, 4 }, await resp.Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal("bytes 2-4/10", resp.Content.Headers.ContentRange?.ToString());
    }

    [Fact]
    public async Task Upload_with_wrong_content_length_is_refused_before_reading()
    {
        var data = new byte[] { 1, 2, 3 };
        var t = await Store.CreateUploadTicketAsync(new BlobKey("p/len"), 4, BlobChecksum.Compute(data), Ttl, Ct);
        Assert.Equal(400, await Send("PUT", t, body: data));
        Assert.Null(await Store.HeadAsync(new BlobKey("p/len"), Ct));
    }

    [Fact]
    public async Task Ticket_responses_are_not_cacheable()
    {
        await Put("p/c", [1]);
        var t = await Store.CreateDownloadTicketAsync(new BlobKey("p/c"), null, Ttl, Ct);
        using var req = new HttpRequestMessage(HttpMethod.Get, t.Url);
        req.Headers.TryAddWithoutValidation("Authorization", t.Headers["Authorization"]);
        using var resp = await _host.Http.SendAsync(req, Ct);
        Assert.Equal(200, (int)resp.StatusCode);
        Assert.Contains("no-store", resp.Headers.CacheControl?.ToString(), StringComparison.Ordinal);
    }

    // ---- Paths: encoding, ordering, atomicity ----

    [Theory]
    [InlineData("con")]
    [InlineData("nul/aux")]
    [InlineData("com1.txt")]
    [InlineData("a.")]
    [InlineData("lpt9/prn.")]
    public async Task Windows_reserved_names_and_trailing_dots_are_ordinary_keys(string key)
    {
        await Put(key, [7]);
        Assert.Equal(new byte[] { 7 }, await Read(key));
        Assert.Equal(key, Assert.Single(await List(string.Empty)).Key.Value);
    }

    [Fact]
    public async Task A_key_and_keys_under_it_coexist()
    {
        await Put("a", [1]);
        await Put("a/b", [2]);
        await Put("a.", [3]);
        Assert.Equal(new byte[] { 1 }, await Read("a"));
        Assert.Equal(new byte[] { 2 }, await Read("a/b"));
        Assert.Equal(new byte[] { 3 }, await Read("a."));
    }

    [Fact]
    public async Task Listing_is_ordinal_across_separator_neighbours()
    {
        // '-' (2D) and '.' (2E) sort before '/' (2F); '0' (30) after. A naive directory walk gets this wrong.
        string[] keys = ["a", "a-b", "a.c", "a/b", "a/b/c", "a/b-c", "a0", "a_x", "ab", "b"];
        foreach (var k in keys.Reverse())
        {
            await Put(k, [1]);
        }

        Assert.Equal(keys.Order(StringComparer.Ordinal), (await List(string.Empty)).Select(b => b.Key.Value));
        Assert.Equal(["a/b", "a/b-c", "a/b/c"], (await List("a/b")).Select(b => b.Key.Value));
        Assert.Equal(["a/b/c"], (await List("a/b/")).Select(b => b.Key.Value));
    }

    [Fact]
    public async Task Rejected_writes_leave_no_files_behind()
    {
        var data = new byte[1000];
        await Assert.ThrowsAsync<BlobIntegrityException>(() => Store.WriteAsync(new BlobKey("p/bad"), new MemoryStream(data), data.Length, BlobChecksum.Compute([1]), Ct));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_host.RootDirectory, "a", "tmp")));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_host.RootDirectory, "a", "objects"), "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Overwrite_replaces_atomically()
    {
        await Put("p/o", [1, 1, 1]);
        await Put("p/o", [2, 2]);
        Assert.Equal(new byte[] { 2, 2 }, await Read("p/o"));
    }

    [Fact]
    public async Task Open_readers_are_never_disturbed_by_replacement()
    {
        await Put("p/v", [1, 2, 3, 4]);
        await using (var reader = await Store.OpenReadAsync(new BlobKey("p/v"), null, Ct))
        {
            if (OperatingSystem.IsWindows())
            {
                // Windows can't replace an open file: the write reports busy (retryable) and changes nothing.
                await Assert.ThrowsAsync<BlobBusyException>(() => Put("p/v", [9]));
            }
            else
            {
                // POSIX rename replaces atomically; the reader keeps the old version.
                await Put("p/v", [9]);
            }

            using var ms = new MemoryStream();
            await reader.CopyToAsync(ms, Ct);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, ms.ToArray());
        }

        await Put("p/v", [9]);
        Assert.Equal(new byte[] { 9 }, await Read("p/v"));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_host.RootDirectory, "a", "tmp")));
    }

    [Fact]
    public async Task Busy_ticket_upload_returns_503_with_retry_after()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // Only Windows locks open files against replacement.
        }

        await Put("p/busy", [1]);
        await using var reader = await Store.OpenReadAsync(new BlobKey("p/busy"), null, Ct);
        var t = await Store.CreateUploadTicketAsync(new BlobKey("p/busy"), 1, BlobChecksum.Compute([2]), Ttl, Ct);
        using var req = new HttpRequestMessage(HttpMethod.Put, t.Url) { Content = new ByteArrayContent([2]) };
        req.Headers.TryAddWithoutValidation("Authorization", t.Headers["Authorization"]);
        using var resp = await _host.Http.SendAsync(req, Ct);
        Assert.Equal(503, (int)resp.StatusCode);
        Assert.NotNull(resp.Headers.RetryAfter);
    }

    [Fact]
    public async Task Deleting_an_open_object_leaves_the_reader_intact()
    {
        await Put("p/d", [5, 6]);
        await using var reader = await Store.OpenReadAsync(new BlobKey("p/d"), null, Ct);
        await Store.DeleteAsync(new BlobKey("p/d"), Ct);
        Assert.Null(await Store.HeadAsync(new BlobKey("p/d"), Ct));
        using var ms = new MemoryStream();
        await reader.CopyToAsync(ms, Ct);
        Assert.Equal(new byte[] { 5, 6 }, ms.ToArray());
    }

    [Fact]
    public async Task Stale_temp_files_are_swept_on_start()
    {
        var root = Path.Combine(_host.RootDirectory, "sweep");
        var opts = FileSystemHost.Options("fs-s", root, new Uri("https://example.invalid/"));
        using (new FileSystemBlobStore(opts))
        {
        }

        var stale = Path.Combine(root, "tmp", "stale");
        var fresh = Path.Combine(root, "tmp", "fresh");
        await File.WriteAllBytesAsync(stale, [1], Ct);
        await File.WriteAllBytesAsync(fresh, [1], Ct);
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddDays(-2));
        using (new FileSystemBlobStore(opts))
        {
        }

        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(fresh));
    }

    // ---- Configuration ----

    [Fact]
    public async Task Ticket_urls_use_the_public_base_url()
    {
        var opts = FileSystemHost.Options("fs-u", Path.Combine(_host.RootDirectory, "u"), new Uri("https://files.example.com/api/"));
        using var s = new FileSystemBlobStore(opts);
        var t = await s.CreateDownloadTicketAsync(new BlobKey("k"), null, Ttl, Ct);
        Assert.Equal(new Uri("https://files.example.com/api/blob/fs/fs-u"), t.Url);
        Assert.Empty(t.Url.Query); // the token never travels in the URL (request URLs are logged)
        Assert.StartsWith("DataSynx-Ticket ", t.Headers["Authorization"], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Bad_Id", "https://x.example/", 32)]
    [InlineData("ok", "relative/path", 32)]
    [InlineData("ok", "ftp://x.example/", 32)]
    [InlineData("ok", "https://x.example/", 16)]
    public void Invalid_options_are_refused(string id, string baseUrl, int keyBytes)
    {
        var opts = new FileSystemStoreOptions
        {
            Id = id,
            Root = Path.Combine(_host.RootDirectory, "inv"),
            PublicBaseUrl = new Uri(baseUrl, UriKind.RelativeOrAbsolute),
            SigningKey = Convert.ToBase64String(new byte[keyBytes]),
        };
        Assert.Throws<ArgumentException>(() => new FileSystemBlobStore(opts));
    }

    [Fact]
    public void Stores_register_from_configuration()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Stores:0:Id"] = "local-one",
            ["Stores:0:Root"] = Path.Combine(_host.RootDirectory, "cfg1"),
            ["Stores:0:PublicBaseUrl"] = "https://api.example.com",
            ["Stores:0:SigningKey"] = FileSystemHost.NewKey(),
            ["Stores:1:Id"] = "local-two",
            ["Stores:1:Root"] = Path.Combine(_host.RootDirectory, "cfg2"),
            ["Stores:1:PublicBaseUrl"] = "https://api.example.com",
            ["Stores:1:SigningKey"] = FileSystemHost.NewKey(),
        }).Build();
        using var sp = new ServiceCollection().AddFileSystemBlobStores(config.GetSection("Stores")).BuildServiceProvider();
        var catalog = sp.GetRequiredService<FileSystemStoreCatalog>();
        Assert.Equal(["local-one", "local-two"], catalog.Stores.Select(s => s.Id.Value).Order());
        Assert.Null(catalog.Find("nope"));
        Assert.Null(catalog.Find("../etc"));
    }

    // ---- End to end with the executor (what a client does) ----

    [Fact]
    public async Task Client_round_trip_through_the_executor()
    {
        var data = PatternStream.Bytes(3, 2_000_000);
        var key = new BlobKey("p/client");
        var executor = new TicketExecutor(_host.Http, _host.Time);
        await executor.UploadAsync(await Store.CreateUploadTicketAsync(key, data.Length, BlobChecksum.Compute(data), Ttl, Ct), new MemoryStream(data), data.Length, Ct);
        using var ms = new MemoryStream();
        await executor.DownloadToAsync(await Store.CreateDownloadTicketAsync(key, new ByteRange(500_000, 1000), Ttl, Ct), ms, Ct);
        Assert.Equal(data.AsSpan(500_000, 1000).ToArray(), ms.ToArray());
    }

    private async Task<byte[]> Read(string key)
    {
        await using var s = await Store.OpenReadAsync(new BlobKey(key), null, Ct);
        using var ms = new MemoryStream();
        await s.CopyToAsync(ms, Ct);
        return ms.ToArray();
    }

    private async Task<List<BlobInfo>> List(string prefix)
    {
        var list = new List<BlobInfo>();
        await foreach (var b in Store.ListAsync(prefix, Ct))
        {
            list.Add(b);
        }

        return list;
    }
}
