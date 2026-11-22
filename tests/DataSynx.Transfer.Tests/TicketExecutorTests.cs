using System.Diagnostics;
using DataSynx.Core.Transfer;
using Microsoft.AspNetCore.Http;

namespace DataSynx.Transfer.Tests;

public sealed class TicketExecutorTests : IAsyncLifetime
{
    private static readonly TicketExecutorOptions Fast = new()
    {
        MaxAttempts = 4,
        InitialBackoff = TimeSpan.FromMilliseconds(1),
        MaxBackoff = TimeSpan.FromMilliseconds(5),
        MaxRetryAfter = TimeSpan.FromSeconds(2),
        ExpirySafetyMargin = TimeSpan.FromSeconds(5),
    };

    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false });
    private ScriptedServer _server = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _server = await ScriptedServer.StartAsync();

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        _http.Dispose();
    }

    private TicketExecutor Executor(TimeProvider? time = null, TicketExecutorOptions? options = null) => new(_http, time, options ?? Fast);

    private TransferTicket Ticket(string method, Dictionary<string, string>? headers = null, TimeSpan? ttl = null, string path = "/bucket/p/abc?X-Sig=SECRET123") =>
        new(method, new Uri(_server.BaseUrl, path), headers ?? [], DateTimeOffset.UtcNow + (ttl ?? TimeSpan.FromMinutes(10)));

    // ---- Uploads ----

    [Fact]
    public async Task Upload_sends_method_url_headers_and_exact_body()
    {
        _server.ThenStatus(201);
        var body = Enumerable.Range(0, 300_000).Select(i => (byte)i).ToArray();
        var headers = new Dictionary<string, string> { ["x-amz-checksum-sha256"] = "abc=", ["Content-MD5"] = "md5=", ["x-ms-blob-type"] = "BlockBlob" };
        await Executor().UploadAsync(Ticket("PUT", headers), new MemoryStream(body), body.Length, Ct);

        var r = Assert.Single(_server.Requests);
        Assert.Equal("PUT", r.Method);
        Assert.Equal("/bucket/p/abc?X-Sig=SECRET123", r.PathAndQuery);
        Assert.Equal("abc=", r.Headers["x-amz-checksum-sha256"]);
        Assert.Equal("md5=", r.Headers["Content-MD5"]);
        Assert.Equal("BlockBlob", r.Headers["x-ms-blob-type"]);
        Assert.Equal(body.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), r.Headers["Content-Length"]);
        Assert.Equal(body, r.Body);
    }

    [Fact]
    public async Task Upload_sends_only_length_bytes_from_the_current_position()
    {
        _server.ThenStatus(200);
        var src = new MemoryStream([1, 2, 3, 4, 5, 6, 7, 8]) { Position = 2 };
        await Executor().UploadAsync(Ticket("PUT"), src, 4, Ct);
        Assert.Equal([3, 4, 5, 6], Assert.Single(_server.Requests).Body);
    }

    [Fact]
    public async Task Upload_retries_transient_failures_and_resends_the_whole_body()
    {
        _server.ThenStatus(503).ThenStatus(500).ThenStatus(429).ThenStatus(200);
        var body = new byte[] { 9, 8, 7 };
        await Executor().UploadAsync(Ticket("PUT"), new MemoryStream(body), 3, Ct);
        Assert.Equal(4, _server.Requests.Count);
        Assert.All(_server.Requests, r => Assert.Equal(body, r.Body));
    }

    [Fact]
    public async Task Each_sign_of_congestion_is_reported_and_a_refusal_isnt()
    {
        var congestion = 0;
        var options = Fast with { OnCongestion = () => Interlocked.Increment(ref congestion) };
        _server.ThenStatus(503).ThenStatus(429).ThenStatus(200);
        await Executor(options: options).UploadAsync(Ticket("PUT"), new MemoryStream([1]), 1, Ct);
        Assert.Equal(2, congestion);

        _server.ThenStatus(403);
        await Assert.ThrowsAsync<TransferException>(() => Executor(options: options).UploadAsync(Ticket("PUT"), new MemoryStream([1]), 1, Ct));
        Assert.Equal(2, congestion);
    }

    [Fact]
    public async Task Upload_gives_up_after_max_attempts()
    {
        _server.Fallback = c =>
        {
            c.Response.StatusCode = 503;
            return Task.CompletedTask;
        };
        var e = await Assert.ThrowsAsync<TransferException>(() => Executor().UploadAsync(Ticket("PUT"), new MemoryStream([1]), 1, Ct));
        Assert.Equal(TransferFailure.Transient, e.Failure);
        Assert.Equal(503, e.StatusCode);
        Assert.Equal(Fast.MaxAttempts, _server.Requests.Count);
    }

    [Fact]
    public async Task Non_seekable_upload_gets_one_attempt()
    {
        _server.ThenStatus(503).ThenStatus(200);
        var e = await Assert.ThrowsAsync<TransferException>(() => Executor().UploadAsync(Ticket("PUT"), new NonSeekable([1, 2]), 2, Ct));
        Assert.Equal(TransferFailure.Transient, e.Failure);
        Assert.Single(_server.Requests);
    }

    [Theory]
    [InlineData(400, TransferFailure.Rejected)]
    [InlineData(403, TransferFailure.Rejected)]
    [InlineData(409, TransferFailure.Rejected)]
    [InlineData(412, TransferFailure.Rejected)]
    [InlineData(404, TransferFailure.NotFound)]
    public async Task Permanent_failures_are_classified_and_not_retried(int status, TransferFailure expected)
    {
        _server.ThenStatus(status).ThenStatus(200);
        var e = await Assert.ThrowsAsync<TransferException>(() => Executor().UploadAsync(Ticket("PUT"), new MemoryStream([1]), 1, Ct));
        Assert.Equal(expected, e.Failure);
        Assert.Equal(status, e.StatusCode);
        Assert.Single(_server.Requests);
    }

    [Fact]
    public async Task Short_upload_source_is_an_integrity_failure()
    {
        _server.Fallback = c =>
        {
            c.Response.StatusCode = 200;
            return Task.CompletedTask;
        };
        var e = await Assert.ThrowsAsync<TransferException>(() => Executor().UploadAsync(Ticket("PUT"), new MemoryStream([1, 2]), 5, Ct));
        Assert.Equal(TransferFailure.Integrity, e.Failure);
    }

    // ---- Expiry and Retry-After ----

    [Fact]
    public async Task Expired_or_nearly_expired_tickets_are_not_sent()
    {
        var e = await Assert.ThrowsAsync<TransferException>(() => Executor().UploadAsync(Ticket("PUT", ttl: TimeSpan.FromSeconds(3)), new MemoryStream([1]), 1, Ct));
        Assert.Equal(TransferFailure.Expired, e.Failure);
        Assert.Empty(_server.Requests);
    }

    [Fact]
    public async Task Forbidden_after_expiry_is_reported_as_expired()
    {
        // The server rejects a ticket the executor believed valid; by then the (fake) clock is past expiry.
        var time = new SettableTime(DateTimeOffset.UtcNow);
        var ticket = new TransferTicket("GET", new Uri(_server.BaseUrl, "/x?sig=1"), new Dictionary<string, string>(), time.GetUtcNow() + TimeSpan.FromMinutes(1));
        _server.Then(c =>
        {
            time.Now += TimeSpan.FromMinutes(2);
            c.Response.StatusCode = 403;
            return Task.CompletedTask;
        });
        var e = await Assert.ThrowsAsync<TransferException>(() => Executor(time).OpenDownloadAsync(ticket, Ct));
        Assert.Equal(TransferFailure.Expired, e.Failure);
    }

    [Fact]
    public async Task Retry_after_is_honoured()
    {
        _server.ThenStatus(503, r => r.Headers.RetryAfter = "1").ThenStatus(200);
        var sw = Stopwatch.StartNew();
        await Executor().UploadAsync(Ticket("PUT"), new MemoryStream([1]), 1, Ct);
        Assert.True(sw.Elapsed >= TimeSpan.FromMilliseconds(950), $"retried after {sw.Elapsed}");
        Assert.Equal(2, _server.Requests.Count);
    }

    [Fact]
    public async Task Retry_after_longer_than_allowed_fails_fast()
    {
        _server.ThenStatus(503, r => r.Headers.RetryAfter = "3600").ThenStatus(200);
        var e = await Assert.ThrowsAsync<TransferException>(() => Executor().UploadAsync(Ticket("PUT"), new MemoryStream([1]), 1, Ct));
        Assert.Equal(TransferFailure.Transient, e.Failure);
        Assert.Single(_server.Requests);
    }

    [Fact]
    public async Task No_retry_that_would_outlive_the_ticket()
    {
        _server.ThenStatus(503, r => r.Headers.RetryAfter = "2").ThenStatus(200);
        var e = await Assert.ThrowsAsync<TransferException>(() => Executor().UploadAsync(Ticket("PUT", ttl: TimeSpan.FromSeconds(7)), new MemoryStream([1]), 1, Ct));
        Assert.Equal(TransferFailure.Expired, e.Failure);
        Assert.Single(_server.Requests);
    }

    [Fact]
    public async Task Network_errors_are_retried()
    {
        // A port with nothing listening: connection refused every time.
        int port;
        using (var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            l.Start();
            port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        }

        var ticket = new TransferTicket("GET", new Uri($"http://127.0.0.1:{port}/x?sig=SECRET"), new Dictionary<string, string>(), DateTimeOffset.UtcNow.AddMinutes(5));
        var e = await Assert.ThrowsAsync<TransferException>(() => Executor().OpenDownloadAsync(ticket, Ct));
        Assert.Equal(TransferFailure.Transient, e.Failure);
        Assert.IsType<HttpRequestException>(e.InnerException);
    }

    [Fact]
    public async Task Cancellation_propagates()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        _server.Then(async c => await Task.Delay(TimeSpan.FromSeconds(30), c.RequestAborted));
        cts.CancelAfter(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Executor().OpenDownloadAsync(Ticket("GET"), cts.Token));
    }

    // ---- Downloads ----

    [Fact]
    public async Task Download_returns_the_body()
    {
        var body = Enumerable.Range(0, 100_000).Select(i => (byte)(i * 7)).ToArray();
        _server.ThenBody(body);
        using var ms = new MemoryStream();
        Assert.Equal(body.Length, await Executor().DownloadToAsync(Ticket("GET"), ms, Ct));
        Assert.Equal(body, ms.ToArray());
    }

    [Fact]
    public async Task Range_download_checks_content_range()
    {
        _server.ThenBody([5, 6, 7], 206, r => r.Headers.ContentRange = "bytes 10-12/100");
        using var ms = new MemoryStream();
        await Executor().DownloadToAsync(Ticket("GET", new() { ["Range"] = "bytes=10-12" }), ms, Ct);
        Assert.Equal([5, 6, 7], ms.ToArray());
        Assert.Equal("bytes=10-12", Assert.Single(_server.Requests).Headers["Range"]);
    }

    [Fact]
    public async Task Wrong_range_is_an_integrity_failure()
    {
        _server.ThenBody([5, 6, 7], 206, r => r.Headers.ContentRange = "bytes 11-13/100");
        var e = await Assert.ThrowsAsync<TransferException>(() => Executor().OpenDownloadAsync(Ticket("GET", new() { ["Range"] = "bytes=10-12" }), Ct));
        Assert.Equal(TransferFailure.Integrity, e.Failure);
    }

    [Fact]
    public async Task Ignored_range_is_an_integrity_failure()
    {
        _server.ThenBody(new byte[100]);
        var e = await Assert.ThrowsAsync<TransferException>(() => Executor().OpenDownloadAsync(Ticket("GET", new() { ["Range"] = "bytes=10-12" }), Ct));
        Assert.Equal(TransferFailure.Integrity, e.Failure);
    }

    [Fact]
    public async Task Whole_object_range_may_come_back_as_200()
    {
        _server.ThenBody([1, 2, 3]);
        using var ms = new MemoryStream();
        await Executor().DownloadToAsync(Ticket("GET", new() { ["Range"] = "bytes=0-2" }), ms, Ct);
        Assert.Equal([1, 2, 3], ms.ToArray());
    }

    [Fact]
    public async Task Truncated_body_is_detected()
    {
        _server.Then(async c =>
        {
            c.Response.ContentLength = 1000;
            await c.Response.Body.WriteAsync(new byte[10]);
            await c.Response.Body.FlushAsync();
            c.Abort();
        });
        var e = await Assert.ThrowsAsync<TransferException>(() => Executor().DownloadToAsync(Ticket("GET"), new MemoryStream(), Ct));
        Assert.True(e.Failure is TransferFailure.Integrity or TransferFailure.Transient, e.Failure.ToString());
    }

    [Fact]
    public async Task Download_retries_then_succeeds()
    {
        _server.ThenStatus(502).ThenBody([42]);
        using var ms = new MemoryStream();
        await Executor().DownloadToAsync(Ticket("GET"), ms, Ct);
        Assert.Equal([42], ms.ToArray());
        Assert.Equal(2, _server.Requests.Count);
    }

    // ---- Tickets never leak their signature ----

    [Fact]
    public async Task Errors_and_ToString_never_contain_the_query()
    {
        var ticket = Ticket("PUT");
        Assert.DoesNotContain("SECRET123", ticket.ToString(), StringComparison.Ordinal);
        _server.ThenStatus(403);
        var e = await Assert.ThrowsAsync<TransferException>(() => Executor().UploadAsync(ticket, new MemoryStream([1]), 1, Ct));
        for (Exception? x = e; x is not null; x = x.InnerException)
        {
            Assert.DoesNotContain("SECRET123", x.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Tickets_reject_reserved_headers_and_bad_urls()
    {
        var u = new Uri("https://example.invalid/x");
        Assert.Throws<ArgumentException>(() => new TransferTicket("PUT", u, new Dictionary<string, string> { ["content-length"] = "1" }, DateTimeOffset.UtcNow));
        Assert.Throws<ArgumentException>(() => new TransferTicket("PUT", u, new Dictionary<string, string> { ["Host"] = "evil" }, DateTimeOffset.UtcNow));
        Assert.Throws<ArgumentException>(() => new TransferTicket("DELETE", u, new Dictionary<string, string>(), DateTimeOffset.UtcNow));
        Assert.Throws<ArgumentException>(() => new TransferTicket("GET", new Uri("ftp://example.invalid/x"), new Dictionary<string, string>(), DateTimeOffset.UtcNow));
        Assert.Throws<ArgumentException>(() => new TransferTicket("GET", new Uri("https://example.invalid/x#frag"), new Dictionary<string, string>(), DateTimeOffset.UtcNow));
    }

    [Theory]
    [InlineData("bytes=0-0", 0, 1)]
    [InlineData("bytes=10-19", 10, 10)]
    [InlineData("bytes=9223372036854775806-9223372036854775806", 9223372036854775806, 1)]
    public void Range_headers_round_trip(string header, long offset, long length)
    {
        Assert.True(ByteRange.TryParseHttpHeaderValue(header, out var r));
        Assert.Equal(new ByteRange(offset, length), r);
        Assert.Equal(header, r.ToHttpHeaderValue());
    }

    [Theory]
    [InlineData("bytes=5-4")]
    [InlineData("bytes=-5")]
    [InlineData("bytes=5-")]
    [InlineData("bytes=1-2,4-5")]
    [InlineData("items=1-2")]
    [InlineData("bytes=+1-2")]
    [InlineData("bytes= 1-2")]
    public void Unsupported_range_headers_are_rejected(string header) => Assert.False(ByteRange.TryParseHttpHeaderValue(header, out _));

    private sealed class SettableTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class NonSeekable(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }
}
