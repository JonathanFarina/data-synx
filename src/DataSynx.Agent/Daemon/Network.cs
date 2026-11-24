using System.Net;

namespace DataSynx.Agent.Daemon;

/// <summary>How the agent reaches the server (F-8.4): the system's proxy settings, direct, or a given proxy.</summary>
/// <param name="Mode"><c>system</c>, <c>none</c> or <c>manual</c>.</param>
/// <param name="ProxyUrl">With <c>manual</c>: <c>http://host:port</c>.</param>
public sealed record NetworkSettings(string Mode, Uri? ProxyUrl)
{
    /// <summary>The system's settings (the default).</summary>
    public static NetworkSettings System { get; } = new("system", null);

    /// <summary>From saved settings.</summary>
    public static NetworkSettings Of(AgentSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings.Proxy switch
        {
            "none" => new("none", null),
            "manual" when settings.ProxyUrl is { } url && Uri.TryCreate(url, UriKind.Absolute, out var u) => new("manual", u),
            _ => System,
        };
    }

    /// <summary>A manual proxy's address, checked: http or https, a host, nothing else.</summary>
    /// <exception cref="ArgumentException">It isn't one.</exception>
    public static Uri ParseProxy(string text)
    {
        if (!Uri.TryCreate(text?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0
            || uri.UserInfo.Length > 0 || uri.PathAndQuery is not ("/" or ""))
        {
            throw new ArgumentException("A proxy address looks like http://proxy.example.com:8080 (no user name or path).");
        }

        return uri;
    }

    /// <summary>A handler for the server with these settings.</summary>
    public SocketsHttpHandler Handler()
    {
        var handler = new SocketsHttpHandler { EnableMultipleHttp2Connections = true };
        switch (Mode)
        {
            case "none":
                handler.UseProxy = false;
                break;
            case "manual":
                handler.UseProxy = true;
                handler.Proxy = new WebProxy(ProxyUrl);
                break;
            default:
                handler.UseProxy = true; // the default proxy: environment variables (and the OS's, where .NET reads them)
                break;
        }

        return handler;
    }
}
