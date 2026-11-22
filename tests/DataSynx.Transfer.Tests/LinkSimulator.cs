using System.Net;
using DataSynx.Transfer.Scheduling;

namespace DataSynx.Transfer.Tests;

/// <summary>
/// A shaped network link in process: a shared capacity (a 1 Gbps line, say), a round trip before each request's body
/// moves, and a cap per connection (what one TCP stream gets through its window over that round trip). One connection
/// can't fill the link; enough of them can, which is what the scheduler has to find out. Requests are passed on to
/// <paramref name="inner"/> once their bytes have crossed the link.
/// </summary>
internal sealed class LinkSimulator(HttpMessageHandler inner, long linkBytesPerSecond, long perConnectionBytesPerSecond, TimeSpan roundTrip) : DelegatingHandler(inner)
{
    private readonly BandwidthLimiter _link = new(linkBytesPerSecond);
    private long _bytes;

    /// <summary>Request and response body bytes that crossed the link.</summary>
    public long Bytes => Interlocked.Read(ref _bytes);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await Task.Delay(roundTrip, cancellationToken);
        var connection = new BandwidthLimiter(perConnectionBytesPerSecond);
        if (request.Content is { } content)
        {
            // The body crosses the link first, at whatever both the link and this connection allow.
            using var crossed = new MemoryStream();
            await using (var wire = new ThrottledStream(crossed, connection, n => Interlocked.Add(ref _bytes, n), leaveOpen: true))
            await using (var line = new ThrottledStream(wire, _link, leaveOpen: true))
            {
                await content.CopyToAsync(line, cancellationToken);
            }

            var replay = new ByteArrayContent(crossed.ToArray());
            foreach (var h in content.Headers)
            {
                replay.Headers.TryAddWithoutValidation(h.Key, h.Value);
            }

            request.Content = replay;
        }

        var response = await base.SendAsync(request, cancellationToken);
        if (response.Content is { } body && response.StatusCode is HttpStatusCode.OK or HttpStatusCode.PartialContent)
        {
            var bytes = await body.ReadAsByteArrayAsync(cancellationToken);
            var slow = new ThrottledStream(new ThrottledStream(new MemoryStream(bytes), connection, n => Interlocked.Add(ref _bytes, n)), _link);
            var replay = new StreamContent(slow);
            foreach (var h in body.Headers)
            {
                replay.Headers.TryAddWithoutValidation(h.Key, h.Value);
            }

            response.Content = replay;
        }

        return response;
    }
}
