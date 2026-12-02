using System.Net.Sockets;
using System.Text;

namespace DataSynx.Desktop.Agent;

/// <summary>How the app was started.</summary>
/// <param name="Background">Just the menu-bar / tray icon, no window (<c>--background</c>, at login).</param>
/// <param name="Links">
/// The <c>datasynx:</c> or public links to open (a desktop's handler passes one as <c>%u</c>). <c>--share</c>,
/// <c>--link</c> and <c>--history</c> followed by a path (Windows Explorer's items, F-8.11) become the matching link, the
/// path escaped, since Explorer hands over raw paths.
/// </param>
public sealed record StartupOptions(bool Background, IReadOnlyList<string> Links)
{
    /// <summary>From the command line; anything else is ignored.</summary>
    public static StartupOptions Parse(IEnumerable<string>? args)
    {
        var list = args?.ToList() ?? [];
        var links = new List<string>();
        for (var i = 0; i < list.Count; i++)
        {
            var action = list[i] switch { "--share" => "share", "--link" => "link", "--history" => "history", _ => null };
            if (action is not null && i + 1 < list.Count && list[i + 1].Length > 0)
            {
                links.Add($"{ViewModels.AppLink.Scheme}://{action}?path={Uri.EscapeDataString(list[++i])}");
            }
            else if (ViewModels.AppLink.Parse(list[i]).Kind != ViewModels.AppLinkKind.None)
            {
                links.Add(list[i]);
            }
        }

        return new StartupOptions(list.Contains("--background", StringComparer.Ordinal), links);
    }
}

/// <summary>
/// One app per user (F-8.15, F-8.10): a second start hands its link (or just "show the window") to the running app over a
/// socket beside the agent's, in the same data folder (0700; on Windows, under the user's own profile), and exits.
/// Windows has Unix-domain sockets too (10 1803 and later). On macOS the OS sends links to the running app itself,
/// but a second start from the command line still lands here.
/// </summary>
public sealed class AppInstance : IDisposable
{
    /// <summary>The socket's file name.</summary>
    public const string SocketFileName = "app.sock";

    /// <summary>What a start without a link sends: bring the window up.</summary>
    public const string Show = "show";

    private const int MaxMessage = 4096;
    private readonly Socket _listener;
    private readonly CancellationTokenSource _stop = new();

    private AppInstance(Socket listener, Action<string> onMessage)
    {
        _listener = listener;
        Accepting = AcceptAsync(onMessage);
    }

    /// <summary>The accept loop (tests wait for it after <see cref="Dispose"/>).</summary>
    public Task Accepting { get; }

    /// <summary>Sends <paramref name="message"/> to a running app. False if none is running.</summary>
    public static bool TryForward(string socketPath, string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Connect(new UnixDomainSocketEndPoint(socketPath));
            socket.Send(Encoding.UTF8.GetBytes(message.ReplaceLineEndings(string.Empty) + "\n"));
            socket.Shutdown(SocketShutdown.Send);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    /// <summary>
    /// Becomes the running app: listens at <paramref name="socketPath"/>, calling <paramref name="onMessage"/> (on a
    /// background thread) for each start handed over. Null if another app took the socket first.
    /// </summary>
    public static AppInstance? Listen(string socketPath, Action<string> onMessage)
    {
        ArgumentNullException.ThrowIfNull(onMessage);
        var folder = Path.GetDirectoryName(socketPath)!;
        if (!Directory.Exists(folder))
        {
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(folder);
            }
            else
            {
                Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        if (File.Exists(socketPath) && !TryForward(socketPath, string.Empty))
        {
            File.Delete(socketPath); // left by an app that didn't exit cleanly
        }

        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(socketPath));
            listener.Listen(8);
            return new AppInstance(listener, onMessage);
        }
        catch (SocketException)
        {
            listener.Dispose();
            return null;
        }
    }

    private async Task AcceptAsync(Action<string> onMessage)
    {
        while (!_stop.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await _listener.AcceptAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }

            using (client)
            {
                var message = await ReadLineAsync(client).ConfigureAwait(false);
                if (message is { Length: > 0 })
                {
                    onMessage(message);
                }
            }
        }
    }

    private async Task<string?> ReadLineAsync(Socket client)
    {
        var buffer = new byte[MaxMessage];
        var length = 0;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            while (length < buffer.Length)
            {
                var read = await client.ReceiveAsync(buffer.AsMemory(length), timeout.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                length += read;
                if (Array.IndexOf(buffer, (byte)'\n', 0, length) >= 0)
                {
                    break;
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException)
        {
            return null;
        }

        var text = Encoding.UTF8.GetString(buffer, 0, length);
        var end = text.IndexOf('\n', StringComparison.Ordinal);
        return end >= 0 ? text[..end] : null; // a message without its line end was cut short: ignore it
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _stop.Cancel();
        var path = (_listener.LocalEndPoint as UnixDomainSocketEndPoint)?.ToString();
        _listener.Dispose();
        if (path is { Length: > 0 })
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
            }
        }
    }
}
