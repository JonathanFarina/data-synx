namespace DataSynx.Core.Transfer;

/// <summary>An inclusive-exclusive byte range: <see cref="Length"/> bytes starting at <see cref="Offset"/>.</summary>
public readonly record struct ByteRange
{
    /// <summary>Creates a range.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Negative offset or non-positive length.</exception>
    public ByteRange(long offset, long length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfLessThan(length, 1);
        if (offset > long.MaxValue - length)
        {
            throw new ArgumentOutOfRangeException(nameof(length), "Range overflows.");
        }

        Offset = offset;
        Length = length;
    }

    /// <summary>First byte.</summary>
    public long Offset { get; }

    /// <summary>Number of bytes.</summary>
    public long Length { get; }

    /// <summary>Last byte (inclusive).</summary>
    public long Last => Offset + Length - 1;

    /// <summary>The HTTP <c>Range</c> header value, e.g. <c>bytes=0-99</c>.</summary>
    public string ToHttpHeaderValue() => FormattableString.Invariant($"bytes={Offset}-{Last}");

    /// <summary>Parses a single-range <c>bytes=a-b</c> header value (the only form tickets use).</summary>
    public static bool TryParseHttpHeaderValue(string? value, out ByteRange range)
    {
        range = default;
        if (value is null || !value.StartsWith("bytes=", StringComparison.Ordinal))
        {
            return false;
        }

        var parts = value["bytes=".Length..].Split('-');
        if (parts.Length != 2 || !IsDigits(parts[0]) || !IsDigits(parts[1]) ||
            !long.TryParse(parts[0], System.Globalization.CultureInfo.InvariantCulture, out var first) ||
            !long.TryParse(parts[1], System.Globalization.CultureInfo.InvariantCulture, out var last) || last < first)
        {
            return false;
        }

        range = new ByteRange(first, last - first + 1);
        return true;
    }

    /// <inheritdoc />
    public override string ToString() => ToHttpHeaderValue();

    private static bool IsDigits(string s) => s.Length is > 0 and <= 19 && s.All(char.IsAsciiDigit);
}

/// <summary>
/// A single pre-authorised HTTP request against blob storage: the only thing a client ever receives
/// about storage (GUARDRAILS G3.2). Executed by the client's generic ticket executor without knowing
/// which provider issued it. <b>The URL is a bearer credential</b> (it usually carries a signature),
/// so it is never logged: <see cref="ToString"/> omits the query string.
/// </summary>
public sealed record TransferTicket
{
    /// <summary>Headers the executor sets itself; a ticket may not carry them.</summary>
    public static readonly IReadOnlySet<string> ReservedHeaders =
        new HashSet<string>(["Host", "Content-Length", "Transfer-Encoding", "Connection", "Expect"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Creates a ticket.</summary>
    /// <param name="method">"PUT" (upload) or "GET" (download).</param>
    /// <param name="url">Absolute http(s) URL.</param>
    /// <param name="headers">Headers to send verbatim (e.g. checksum, blob type, Range).</param>
    /// <param name="expiresAt">When the store stops accepting this ticket.</param>
    public TransferTicket(string method, Uri url, IReadOnlyDictionary<string, string> headers, DateTimeOffset expiresAt)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(headers);
        if (method is not ("PUT" or "GET"))
        {
            throw new ArgumentException("Ticket method must be PUT or GET.", nameof(method));
        }

        if (!url.IsAbsoluteUri || url.Scheme is not ("https" or "http") || !string.IsNullOrEmpty(url.Fragment))
        {
            throw new ArgumentException("Ticket URL must be an absolute http(s) URL without a fragment.", nameof(url));
        }

        foreach (var name in headers.Keys)
        {
            if (ReservedHeaders.Contains(name))
            {
                throw new ArgumentException($"Ticket may not set the {name} header.", nameof(headers));
            }
        }

        Method = method;
        Url = url;
        Headers = new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase);
        ExpiresAt = expiresAt;
    }

    /// <summary>"PUT" or "GET".</summary>
    public string Method { get; }

    /// <summary>Request URL (secret: may contain a signature).</summary>
    public Uri Url { get; }

    /// <summary>Headers to send.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; }

    /// <summary>Expiry.</summary>
    public DateTimeOffset ExpiresAt { get; }

    /// <summary>The byte range a download ticket asks for, if it has a <c>Range</c> header.</summary>
    public ByteRange? Range =>
        Headers.TryGetValue("Range", out var v) && ByteRange.TryParseHttpHeaderValue(v, out var r) ? r : null;

    /// <summary>Method, scheme, host and path only: never the query (signature) or headers.</summary>
    public override string ToString() =>
        FormattableString.Invariant($"{Method} {Url.GetLeftPart(UriPartial.Path)} (expires {ExpiresAt:O})");
}
