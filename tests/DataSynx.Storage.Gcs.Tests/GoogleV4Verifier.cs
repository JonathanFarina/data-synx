using System.Security.Cryptography;
using System.Text;

namespace DataSynx.Storage.Gcs.Tests;

/// <summary>
/// An independent verifier for Google Cloud Storage V4 signed URLs, written from Google's published
/// algorithm (canonical request → string to sign → RSA-SHA256), not from the SDK. Validated against Google's
/// conformance vectors, then used to check DataSynx's tickets.
/// </summary>
internal static class GoogleV4Verifier
{
    public static bool Verify(Uri url, string method, IReadOnlyDictionary<string, string> headers, RSA publicKey)
    {
        var query = ParseQuery(url.Query);
        if (!query.TryGetValue("X-Goog-Signature", out var signatureHex) || !query.TryGetValue("X-Goog-SignedHeaders", out var signedHeaders) ||
            !query.TryGetValue("X-Goog-Credential", out var credential) || !query.TryGetValue("X-Goog-Date", out var date) ||
            query.GetValueOrDefault("X-Goog-Algorithm") != "GOOG4-RSA-SHA256")
        {
            return false;
        }

        var stringToSign = StringToSign(url, method, headers, query, signedHeaders, credential, date);
        byte[] signature;
        try
        {
            signature = Convert.FromHexString(signatureHex);
        }
        catch (FormatException)
        {
            return false;
        }

        return publicKey.VerifyData(Encoding.UTF8.GetBytes(stringToSign), signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    public static IReadOnlyList<string> SignedHeaders(Uri url) =>
        ParseQuery(url.Query).GetValueOrDefault("X-Goog-SignedHeaders")?.Split(';') ?? [];

    public static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=', StringComparison.Ordinal);
            var name = Uri.UnescapeDataString(eq < 0 ? part : part[..eq]);
            var value = eq < 0 ? string.Empty : Uri.UnescapeDataString(part[(eq + 1)..]);
            result[name] = value;
        }

        return result;
    }

    private static string StringToSign(Uri url, string method, IReadOnlyDictionary<string, string> headers, Dictionary<string, string> query, string signedHeaders, string credential, string date)
    {
        var canonicalQuery = string.Join("&", query
            .Where(kv => kv.Key != "X-Goog-Signature")
            .Select(kv => (Name: Encode(kv.Key), Value: Encode(kv.Value)))
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => p.Name + "=" + p.Value));

        var lowered = headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value, StringComparer.Ordinal);
        lowered["host"] = url.Host; // Google signs the host without the port (see the "non-default hostname" vectors)
        var canonicalHeaders = new StringBuilder();
        foreach (var name in signedHeaders.Split(';'))
        {
            if (!lowered.TryGetValue(name, out var value))
            {
                return string.Empty; // a signed header we weren't given: can't verify
            }

            canonicalHeaders.Append(name).Append(':').Append(string.Join(' ', value.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))).Append('\n'); // trim; collapse spaces and tabs
        }

        var payload = lowered.GetValueOrDefault("x-goog-content-sha256") ?? "UNSIGNED-PAYLOAD";
        var canonicalRequest = string.Join("\n", method, url.AbsolutePath, canonicalQuery, canonicalHeaders.ToString(), signedHeaders, payload);
        var scope = credential[(credential.IndexOf('/', StringComparison.Ordinal) + 1)..];
        return "GOOG4-RSA-SHA256\n" + date + "\n" + scope + "\n" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRequest)));
    }

    private static string Encode(string s)
    {
        var sb = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(s))
        {
            var c = (char)b;
            if (char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~')
            {
                sb.Append(c);
            }
            else
            {
                sb.Append('%').Append(b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        return sb.ToString();
    }
}
