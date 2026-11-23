using Microsoft.Extensions.Primitives;

namespace DataSynx.Web;

/// <summary>The web host's settings and response headers (F-7.2, D-55).</summary>
public static class WebSite
{
    /// <summary>The API's origin (<c>Web:ApiUrl</c>), which the browser calls over gRPC-Web.</summary>
    public static string ApiOrigin(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var url = configuration["Web:ApiUrl"];
        return Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.IsLoopback)
            ? u.GetLeftPart(UriPartial.Authority)
            : throw new InvalidOperationException("Web:ApiUrl must be the API's https URL.");
    }

    /// <summary>
    /// Headers for every response: a content security policy allowing only this origin's scripts and styles, calls to
    /// the API and to the storage origins download tickets point at, and blob: media for previews (decrypted in the page);
    /// no framing by others, no referrer, no MIME sniffing.
    /// </summary>
    public static void SecurityHeaders(IHeaderDictionary headers, string apiOrigin, IReadOnlyCollection<string> storageOrigins)
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(storageOrigins);
        var connect = string.Join(' ', new[] { "'self'", apiOrigin }.Concat(storageOrigins));
        headers.ContentSecurityPolicy = new StringValues(
            $"default-src 'none'; script-src 'self' 'wasm-unsafe-eval'; style-src 'self'; img-src 'self' blob:; media-src blob:; frame-src 'self' blob:; " +
            $"connect-src {connect}; worker-src 'self'; manifest-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'");
        headers["Referrer-Policy"] = "no-referrer";
        headers.XContentTypeOptions = "nosniff";
        headers["Cross-Origin-Opener-Policy"] = "same-origin";
        headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=()";
    }
}
