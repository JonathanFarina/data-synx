using System.Buffers;
using System.Globalization;
using System.Net;
using DataSynx.Core.Transfer;

namespace DataSynx.Transfer;

/// <summary>Why a ticket couldn't be executed.</summary>
public enum TransferFailure
{
    /// <summary>The ticket expired (or would before it could be retried). Get a new ticket.</summary>
    Expired,

    /// <summary>The object doesn't exist.</summary>
    NotFound,

    /// <summary>The store refused the request (bad checksum, bad range, denied). Retrying won't help.</summary>
    Rejected,

    /// <summary>Network or server trouble that outlasted the retries. Worth trying again later.</summary>
    Transient,

    /// <summary>The response wasn't what the ticket asked for (wrong status, length or range), or the upload source was short.</summary>
    Integrity,
}

/// <summary>A ticket failed. The message never contains the ticket URL's query (its signature).</summary>
public sealed class TransferException : Exception
{
    /// <summary>Creates the exception.</summary>
    public TransferException(TransferFailure failure, string message, int? statusCode = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
        StatusCode = statusCode;
    }

    /// <summary>Creates the exception.</summary>
    public TransferException()
        : this(TransferFailure.Transient, "Transfer failed.")
    {
    }

    /// <summary>Creates the exception.</summary>
    public TransferException(string message)
        : this(TransferFailure.Transient, message)
    {
    }

    /// <summary>Creates the exception.</summary>
    public TransferException(string message, Exception innerException)
        : this(TransferFailure.Transient, message, null, innerException)
    {
    }

    /// <summary>What went wrong.</summary>
    public TransferFailure Failure { get; }

    /// <summary>The HTTP status, if a response arrived.</summary>
    public int? StatusCode { get; }
}

/// <summary>Retry and safety settings.</summary>
public sealed record TicketExecutorOptions
{
    /// <summary>Attempts per ticket, including the first (default 5).</summary>
    public int MaxAttempts { get; init; } = 5;

    /// <summary>Backoff before the first retry (doubles each time, with full jitter).</summary>
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>Longest backoff between attempts.</summary>
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Longest <c>Retry-After</c> honoured; longer requests fail as transient.</summary>
    public TimeSpan MaxRetryAfter { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>A ticket this close to expiry isn't sent (clocks differ; the request takes time).</summary>
    public TimeSpan ExpirySafetyMargin { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Called on each sign of congestion (a network error, a timeout, a 408/429/5xx), retried or not: the transfer
    /// scheduler halves its concurrency (<see cref="Scheduling.TransferScheduler.ReportCongestion"/>).
    /// </summary>
    public Action? OnCongestion { get; init; }
}

/// <summary>An open download. Dispose it to release the connection.</summary>
public sealed class TicketDownload : IAsyncDisposable, IDisposable
{
    private readonly HttpResponseMessage _response;

    internal TicketDownload(HttpResponseMessage response, Stream content, long length)
    {
        _response = response;
        Content = content;
        Length = length;
    }

    /// <summary>The body. Ends with a <see cref="TransferException"/> (Integrity) if it is shorter or longer than <see cref="Length"/>.</summary>
    public Stream Content { get; }

    /// <summary>Number of bytes the body will contain.</summary>
    public long Length { get; }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await Content.DisposeAsync().ConfigureAwait(false);
        _response.Dispose();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Content.Dispose();
        _response.Dispose();
    }
}

/// <summary>
/// Executes <see cref="TransferTicket"/>s over plain HTTP. It knows nothing about storage providers
/// (GUARDRAILS G3.2): it sends the ticket's method, URL and headers, retries transient failures with
/// exponential backoff and full jitter (honouring <c>Retry-After</c>), refuses to send tickets that are
/// about to expire, and checks that what comes back is exactly what the ticket asked for.
/// </summary>
public sealed class TicketExecutor
{
    private static readonly HashSet<string> ContentHeaderNames =
        new(["Content-MD5", "Content-Type", "Content-Encoding", "Content-Language", "Content-Disposition"], StringComparer.OrdinalIgnoreCase);

    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private readonly TicketExecutorOptions _options;

    /// <summary>Creates an executor.</summary>
    public TicketExecutor(HttpClient http, TimeProvider? timeProvider = null, TicketExecutorOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        _http = http;
        _time = timeProvider ?? TimeProvider.System;
        _options = options ?? new TicketExecutorOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.MaxAttempts, 1);
    }

    /// <summary>
    /// Uploads exactly <paramref name="length"/> bytes from <paramref name="content"/> (from its current
    /// position). Retries need a seekable stream; a non-seekable one gets a single attempt.
    /// </summary>
    /// <exception cref="TransferException">The upload failed.</exception>
    public async Task UploadAsync(TransferTicket ticket, Stream content, long length, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (ticket.Method != "PUT")
        {
            throw new ArgumentException("Not an upload ticket.", nameof(ticket));
        }

        var start = content.CanSeek ? content.Position : -1;
        var attempts = content.CanSeek ? _options.MaxAttempts : 1;
        using var response = await SendWithRetriesAsync(
            ticket,
            attempts,
            () =>
            {
                if (start >= 0)
                {
                    content.Position = start;
                }

                var request = NewRequest(ticket);
                request.Content = new ExactLengthContent(content, length);
                foreach (var (name, value) in ticket.Headers)
                {
                    if (ContentHeaderNames.Contains(name))
                    {
                        request.Content.Headers.TryAddWithoutValidation(name, value);
                    }
                }

                return request;
            },
            HttpCompletionOption.ResponseContentRead,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Opens a download. The returned stream is length-checked against what the ticket asked for.</summary>
    /// <exception cref="TransferException">The download couldn't start.</exception>
    public async Task<TicketDownload> OpenDownloadAsync(TransferTicket ticket, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        if (ticket.Method != "GET")
        {
            throw new ArgumentException("Not a download ticket.", nameof(ticket));
        }

        var range = ticket.Range;
        if (ticket.Headers.ContainsKey("Range") && range is null)
        {
            throw new ArgumentException("Ticket has an unsupported Range header.", nameof(ticket));
        }

        var response = await SendWithRetriesAsync(ticket, _options.MaxAttempts, () => NewRequest(ticket), HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        try
        {
            var length = CheckDownloadResponse(ticket, response, range);
            var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return new TicketDownload(response, new LengthCheckedStream(body, length, ticket), length);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <summary>Downloads the whole ticket into <paramref name="destination"/>. Returns the byte count.</summary>
    /// <exception cref="TransferException">The download failed.</exception>
    public async Task<long> DownloadToAsync(TransferTicket ticket, Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var download = await OpenDownloadAsync(ticket, cancellationToken).ConfigureAwait(false);
        await using (download.ConfigureAwait(false))
        {
            try
            {
                await download.Content.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException && !cancellationToken.IsCancellationRequested)
            {
                throw new TransferException(TransferFailure.Transient, $"Download interrupted: {ticket}.", null, ex);
            }

            return download.Length;
        }
    }

    private static long CheckDownloadResponse(TransferTicket ticket, HttpResponseMessage response, ByteRange? range)
    {
        var status = (int)response.StatusCode;
        var contentLength = response.Content.Headers.ContentLength;
        if (range is not { } r)
        {
            if (response.StatusCode != HttpStatusCode.OK || contentLength is null)
            {
                throw new TransferException(TransferFailure.Integrity, $"Expected 200 with a length for {ticket}, got {status}.", status);
            }

            return contentLength.Value;
        }

        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            var cr = response.Content.Headers.ContentRange;
            if (cr is null || cr.Unit != "bytes" || cr.From != r.Offset || cr.To != r.Last || (contentLength is { } cl && cl != r.Length))
            {
                throw new TransferException(TransferFailure.Integrity, $"Store returned a different range than {r} for {ticket}.", status);
            }

            return r.Length;
        }

        // Some stores answer a range covering the whole object with 200. Only accept that if it's exactly the range.
        if (response.StatusCode == HttpStatusCode.OK && r.Offset == 0 && contentLength == r.Length)
        {
            return r.Length;
        }

        throw new TransferException(TransferFailure.Integrity, $"Store ignored the range {r} for {ticket} (status {status}).", status);
    }

    private static HttpRequestMessage NewRequest(TransferTicket ticket)
    {
        var request = new HttpRequestMessage(new HttpMethod(ticket.Method), ticket.Url);
        foreach (var (name, value) in ticket.Headers)
        {
            if (!ContentHeaderNames.Contains(name) && !request.Headers.TryAddWithoutValidation(name, value))
            {
                throw new ArgumentException($"Ticket header '{name}' can't be sent.", nameof(ticket));
            }
        }

        return request;
    }

    private async Task<HttpResponseMessage> SendWithRetriesAsync(TransferTicket ticket, int maxAttempts, Func<HttpRequestMessage> newRequest, HttpCompletionOption completion, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            if (_time.GetUtcNow() + _options.ExpirySafetyMargin >= ticket.ExpiresAt)
            {
                throw new TransferException(TransferFailure.Expired, $"Ticket expired or about to: {ticket}.");
            }

            TransferException failure;
            TimeSpan? retryAfter = null;
            using (var request = newRequest())
            {
                HttpResponseMessage response;
                try
                {
                    response = await _http.SendAsync(request, completion, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (ShortSourceException ex)
                {
                    throw new TransferException(TransferFailure.Integrity, $"Upload source ended early for {ticket}.", null, ex);
                }
                catch (HttpRequestException ex) when (ex.InnerException is ShortSourceException s)
                {
                    throw new TransferException(TransferFailure.Integrity, $"Upload source ended early for {ticket}.", null, s);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
                {
                    // Network failure or HttpClient timeout.
                    failure = new TransferException(TransferFailure.Transient, $"Network error for {ticket}.", null, ex);
                    goto Retry;
                }

                if (response.IsSuccessStatusCode)
                {
                    return response;
                }

                using (response)
                {
                    var status = (int)response.StatusCode;
                    retryAfter = RetryAfter(response);
                    failure = status switch
                    {
                        404 => new TransferException(TransferFailure.NotFound, $"Not found: {ticket}.", status),
                        408 or 429 or >= 500 => new TransferException(TransferFailure.Transient, $"Store returned {status} for {ticket}.", status),
                        401 or 403 when _time.GetUtcNow() >= ticket.ExpiresAt - _options.ExpirySafetyMargin =>
                            new TransferException(TransferFailure.Expired, $"Ticket expired: {ticket}.", status),
                        _ => new TransferException(TransferFailure.Rejected, $"Store rejected {ticket} with {status}.", status),
                    };
                }
            }

        Retry:
            if (failure.Failure == TransferFailure.Transient)
            {
                _options.OnCongestion?.Invoke();
            }

            if (failure.Failure != TransferFailure.Transient || attempt >= maxAttempts)
            {
                throw failure;
            }

            var delay = retryAfter ?? Backoff(attempt);
            if (delay > _options.MaxRetryAfter)
            {
                throw failure;
            }

            if (_time.GetUtcNow() + delay + _options.ExpirySafetyMargin >= ticket.ExpiresAt)
            {
                throw new TransferException(TransferFailure.Expired, $"Ticket would expire before the next retry: {ticket}.", failure.StatusCode, failure);
            }

            await Task.Delay(delay, _time, ct).ConfigureAwait(false);
        }
    }

    private TimeSpan Backoff(int attempt)
    {
        var cap = Math.Min(_options.MaxBackoff.TotalMilliseconds, _options.InitialBackoff.TotalMilliseconds * Math.Pow(2, attempt - 1));
#pragma warning disable CA5394 // Jitter, not security.
        return TimeSpan.FromMilliseconds(Random.Shared.NextDouble() * cap);
#pragma warning restore CA5394
    }

    private TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter is not { } ra)
        {
            return null;
        }

        if (ra.Delta is { } d)
        {
            return d < TimeSpan.Zero ? TimeSpan.Zero : d;
        }

        if (ra.Date is { } date)
        {
            var d2 = date - _time.GetUtcNow();
            return d2 < TimeSpan.Zero ? TimeSpan.Zero : d2;
        }

        return null;
    }

    /// <summary>Sends exactly <c>length</c> bytes from the source; fails if the source is shorter.</summary>
    private sealed class ExactLengthContent : HttpContent
    {
        private readonly Stream _source;
        private readonly long _length;

        public ExactLengthContent(Stream source, long length)
        {
            _source = source;
            _length = length;
            Headers.ContentLength = length;
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(256 * 1024);
            try
            {
                var remaining = _length;
                while (remaining > 0)
                {
                    var n = await _source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancellationToken).ConfigureAwait(false);
                    if (n == 0)
                    {
                        throw new ShortSourceException();
                    }

                    await stream.WriteAsync(buffer.AsMemory(0, n), cancellationToken).ConfigureAwait(false);
                    remaining -= n;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override bool TryComputeLength(out long length)
        {
            length = _length;
            return true;
        }
    }

    private sealed class ShortSourceException : IOException
    {
        public ShortSourceException()
            : base("Upload source ended before the declared length.")
        {
        }

        public ShortSourceException(string message)
            : base(message)
        {
        }

        public ShortSourceException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }

    /// <summary>Wraps a response body and fails if it is shorter or longer than expected.</summary>
    private sealed class LengthCheckedStream(Stream inner, long expected, TransferTicket ticket) : Stream
    {
        private long _read;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => expected;

        public override long Position
        {
            get => _read;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var n = inner.Read(buffer);
            return Account(n, buffer.Length);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var n = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            return Account(n, buffer.Length);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }

        private int Account(int n, int requested)
        {
            _read += n;
            if (_read > expected)
            {
                throw new TransferException(TransferFailure.Integrity, $"Download returned more than {expected} bytes: {ticket}.");
            }

            if (n == 0 && requested > 0 && _read < expected)
            {
                throw new TransferException(TransferFailure.Integrity, $"Download ended after {_read.ToString(CultureInfo.InvariantCulture)} of {expected} bytes: {ticket}.");
            }

            return n;
        }
    }
}
