using System.Text.Json;
using DataSynx.Core.Crypto;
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
        headers["Cross-Origin-Resource-Policy"] = "same-origin";
        headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=()";
    }

    /// <summary>
    /// Checks the web root against <c>asset-hashes.json</c>, which the build writes and a release publishes (F-7.4): every
    /// listed file must be there with that SHA-256, and nothing else may be served. A host whose files were changed after
    /// the build refuses to start.
    /// </summary>
    /// <exception cref="InvalidOperationException">The manifest is missing or unreadable, or a file doesn't match it.</exception>
    public static IReadOnlyDictionary<string, string> VerifyAssets(string webRoot)
    {
        ArgumentNullException.ThrowIfNull(webRoot);
        var manifest = Path.Combine(webRoot, AssetHashesFile);
        if (!File.Exists(manifest))
        {
            throw new InvalidOperationException($"{webRoot} has no {AssetHashesFile}: build the web client first (npm test in web/).");
        }

        Dictionary<string, string> listed;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(manifest));
            listed = doc.RootElement.GetProperty("algorithm").GetString() == "sha256"
                ? doc.RootElement.GetProperty("files").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? string.Empty, StringComparer.Ordinal)
                : throw new InvalidOperationException($"{AssetHashesFile} must use sha256.");
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidOperationException($"{AssetHashesFile} can't be read: {e.Message}", e);
        }

        foreach (var (path, hash) in listed)
        {
            var file = Path.GetFullPath(Path.Combine(webRoot, path));
            if (!file.StartsWith(Path.GetFullPath(webRoot), StringComparison.Ordinal) || !File.Exists(file))
            {
                throw new InvalidOperationException($"{path} is in {AssetHashesFile} but not in the web root.");
            }

            if (!string.Equals(Sha256.Hash(File.ReadAllBytes(file)).ToString(), hash, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"{path} doesn't match its hash in {AssetHashesFile}: it changed after the build.");
            }
        }

        foreach (var file in Directory.EnumerateFiles(webRoot, "*", SearchOption.AllDirectories))
        {
            var path = Path.GetRelativePath(webRoot, file).Replace('\\', '/');
            if (path != AssetHashesFile && !listed.ContainsKey(path))
            {
                throw new InvalidOperationException($"{path} is in the web root but not in {AssetHashesFile}.");
            }
        }

        return listed;
    }

    /// <summary>The manifest of served files and their hashes.</summary>
    public const string AssetHashesFile = "asset-hashes.json";
}
