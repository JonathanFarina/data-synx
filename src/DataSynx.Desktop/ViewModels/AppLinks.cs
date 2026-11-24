namespace DataSynx.Desktop.ViewModels;

/// <summary>What a link given to the app asks for.</summary>
public enum AppLinkKind
{
    /// <summary>Not one of ours.</summary>
    None,

    /// <summary>Invitations and what's shared with this account (<c>datasynx://shares</c>).</summary>
    Shares,

    /// <summary>Share a folder (<c>datasynx://share?path=…</c>, from Finder or a file manager).</summary>
    Share,

    /// <summary>Make a link (<c>datasynx://link?path=…</c>).</summary>
    Link,

    /// <summary>A file's version history (<c>datasynx://history?path=…</c>).</summary>
    History,

    /// <summary>A public link (<c>https://host/l/id#secret</c>): opened in the web viewer, which decrypts it there.</summary>
    PublicLink,
}

/// <summary>A link given to the app, parsed.</summary>
/// <param name="Kind">What it asks for.</param>
/// <param name="Value">The path (relative to the sync folder, or full) or the public link's URL; empty otherwise.</param>
public sealed record AppLink(AppLinkKind Kind, string Value)
{
    /// <summary>The URL scheme the app registers (F-8.8, F-8.15).</summary>
    public const string Scheme = "datasynx";

    /// <summary>Not a link the app handles.</summary>
    public static AppLink None { get; } = new(AppLinkKind.None, string.Empty);

    /// <summary>Parses <c>datasynx:</c> links and public link URLs; anything else is <see cref="None"/>.</summary>
    public static AppLink Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || !Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri))
        {
            return None;
        }

        if (uri.Scheme is "https" or "http")
        {
            var segments = uri.AbsolutePath.Trim('/').Split('/');
            return segments is ["l", var id] && Guid.TryParse(id, out _) && uri.Fragment.Length > 1 ? new AppLink(AppLinkKind.PublicLink, uri.AbsoluteUri) : None;
        }

        if (!string.Equals(uri.Scheme, Scheme, StringComparison.OrdinalIgnoreCase))
        {
            return None;
        }

        // datasynx://share?path=… (host form) or datasynx:share?path=… (path form).
        var action = (uri.Host.Length > 0 ? uri.Host : uri.AbsolutePath.Split('?')[0]).Trim('/').ToLowerInvariant();
        var path = Query(uri.Query, "path");
        return action switch
        {
            "shares" => new AppLink(AppLinkKind.Shares, string.Empty),
            "share" when path.Length > 0 => new AppLink(AppLinkKind.Share, path),
            "link" when path.Length > 0 => new AppLink(AppLinkKind.Link, path),
            "history" when path.Length > 0 => new AppLink(AppLinkKind.History, path),
            _ => None,
        };
    }

    private static string Query(string query, string name)
    {
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0 && pair[..eq] == name)
            {
                return Uri.UnescapeDataString(pair[(eq + 1)..]);
            }
        }

        return string.Empty;
    }
}
