using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using DataSynx.Core.Crypto;
using DataSynx.Protocol.Agent.V1;
using DataSynx.Sync.Secrets;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DataSynx.Agent.Ipc;

/// <summary>Where the local API listens: a Unix domain socket (macOS, Linux) or a named pipe (Windows).</summary>
/// <param name="SocketPath">The socket file (Unix).</param>
/// <param name="PipeName">The pipe's name (Windows).</param>
public sealed record IpcAddress(string? SocketPath, string? PipeName)
{
    /// <summary>
    /// The address for this user and data folder on this platform: <c>agent.sock</c> in the agent's data folder, or a pipe
    /// named for the user's SID and the data folder (so two agents with their own data folders don't collide).
    /// </summary>
    public static IpcAddress ForCurrentUser(string appDataDirectory)
    {
        ArgumentException.ThrowIfNullOrEmpty(appDataDirectory);
        if (OperatingSystem.IsWindows())
        {
            var folder = Path.GetFullPath(appDataDirectory).TrimEnd(Path.DirectorySeparatorChar).ToUpperInvariant(); // Windows paths ignore case
            var tag = Convert.ToHexStringLower(Blake3Hashing.Hash(System.Text.Encoding.UTF8.GetBytes(folder)).AsSpan()[..6]);
            return new IpcAddress(null, $"datasynx-agent-{CurrentSid()}-{tag}");
        }

        return new IpcAddress(Path.Combine(appDataDirectory, "agent.sock"), null);
    }

    [SupportedOSPlatform("windows")]
    internal static string CurrentSid() => WindowsIdentity.GetCurrent().User!.Value;
}

/// <summary>
/// The local API's endpoint (clients.md §1): gRPC on <see cref="IpcAddress"/>, reachable only by this OS user (the
/// socket's folder is 0700 and the socket 0600; the pipe's ACL grants only the user's SID), and every call must carry the
/// per-boot token in the <c>x-dsx-agent-token</c> header (compared in constant time). The token is made at start and kept
/// in the user's secret store, where the UI (the same user) reads it.
/// </summary>
public sealed class IpcEndpoint : IAsyncDisposable
{
    /// <summary>The header every call carries.</summary>
    public const string TokenHeader = "x-dsx-agent-token";

    /// <summary>How long a client waits for the agent's pipe before giving up (the agent isn't running).</summary>
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

    /// <summary>The token's name in the secret store.</summary>
    public const string TokenSecretName = "agent-ipc-token";

    private readonly WebApplication _app;

    private IpcEndpoint(WebApplication app, IpcAddress address)
    {
        _app = app;
        Address = address;
    }

    /// <summary>Where it listens.</summary>
    public IpcAddress Address { get; }

    /// <summary>
    /// Makes a fresh token, stores it in <paramref name="secrets"/>, and starts serving <paramref name="control"/> at
    /// <paramref name="address"/>.
    /// </summary>
    public static async Task<IpcEndpoint> StartAsync(IpcAddress address, AgentControl control, ISecretStore secrets, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(secrets);
        using var token = SecretBytes.Random(32);
        secrets.Store(TokenSecretName, token);
        var expected = Convert.ToBase64String(token.Span);

        var builder = WebApplication.CreateSlimBuilder();
        // Listening is decided here and nowhere else: no Kestrel endpoints or URLs from the environment or settings files,
        // which could otherwise put the local API on a network port (found by the M1 run: the server's Kestrel__Endpoints
        // variables were inherited by the agent).
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(control);
        builder.Services.AddGrpc(o => o.Interceptors.Add<TokenCheck>(expected));
        if (address.PipeName is { } pipe)
        {
            if (!OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("Named pipes are for Windows; use a socket.");
            }

            ConfigurePipe(builder, pipe);
        }
        else
        {
            var path = address.SocketPath ?? throw new ArgumentException("A socket path or a pipe name is needed.", nameof(address));
            var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
            Directory.CreateDirectory(folder);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); // 0700: nobody else even reaches the socket
            }

            File.Delete(path); // a stale socket from a crash
            builder.WebHost.ConfigureKestrel(k => k.ListenUnixSocket(path, l => l.Protocols = HttpProtocols.Http2));
        }

        var app = builder.Build();
        app.MapGrpcService<AgentGrpcService>();
        await app.StartAsync(cancellationToken).ConfigureAwait(false);
        if (address.SocketPath is { } socket && !OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(socket, UnixFileMode.UserRead | UnixFileMode.UserWrite); // 0600
        }

        return new IpcEndpoint(app, address);
    }

    [SupportedOSPlatform("windows")]
    private static void ConfigurePipe(WebApplicationBuilder builder, string pipe)
    {
        builder.WebHost.UseNamedPipes(o =>
        {
            // Only this user: an ACL with the user's SID alone (no Everyone, no other users, no network).
            var security = new PipeSecurity();
            security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
            o.PipeSecurity = security;
            o.CurrentUserOnly = false; // the explicit ACL above replaces it (the two can't be combined)
        });
        builder.WebHost.ConfigureKestrel(k => k.ListenNamedPipe(pipe, l => l.Protocols = HttpProtocols.Http2));
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync().ConfigureAwait(false);
        await _app.DisposeAsync().ConfigureAwait(false);
        if (Address.SocketPath is { } path)
        {
            File.Delete(path);
        }
    }

    /// <summary>A client for the local API at <paramref name="address"/> with the token from <paramref name="secrets"/> (what the UI does).</summary>
    public static (AgentService.AgentServiceClient Client, GrpcChannel Channel) Connect(IpcAddress address, ISecretStore secrets)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(secrets);
        using var token = secrets.Read(TokenSecretName) ?? throw new InvalidOperationException("The agent isn't running (no IPC token).");
        return Connect(address, Convert.ToBase64String(token.Span));
    }

    /// <summary>A client for the local API at <paramref name="address"/> sending <paramref name="token"/>.</summary>
    public static (AgentService.AgentServiceClient Client, GrpcChannel Channel) Connect(IpcAddress address, string token)
    {
        ArgumentNullException.ThrowIfNull(address);
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (_, ct) =>
            {
                if (address.PipeName is { } pipe)
                {
                    var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    try
                    {
                        await client.ConnectAsync(ConnectTimeout, ct).ConfigureAwait(false);
                    }
                    catch (TimeoutException e)
                    {
                        await client.DisposeAsync().ConfigureAwait(false);
                        throw new IOException("The agent isn't listening (is it running?).", e);
                    }

                    return client;
                }

                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(address.SocketPath!), ct).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        };
        var channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions { HttpHandler = handler });
        var invoker = channel.Intercept(metadata =>
        {
            metadata.Add(TokenHeader, token);
            return metadata;
        });
        return (new AgentService.AgentServiceClient(invoker), channel);
    }

    /// <summary>Refuses calls without the right token.</summary>
    private sealed class TokenCheck(string expected) : Interceptor, IDisposable
    {
        private readonly SecretBytes _expected = SecretBytes.CopyOf(System.Text.Encoding.ASCII.GetBytes(expected));

        public void Dispose() => _expected.Dispose();

        public override Task<TResponse> UnaryServerHandler<TRequest, TResponse>(TRequest request, ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
        {
            Check(context);
            return continuation(request, context);
        }

        public override Task ServerStreamingServerHandler<TRequest, TResponse>(TRequest request, IServerStreamWriter<TResponse> responseStream, ServerCallContext context, ServerStreamingServerMethod<TRequest, TResponse> continuation)
        {
            Check(context);
            return continuation(request, responseStream, context);
        }

        private void Check(ServerCallContext context)
        {
            var sent = context.RequestHeaders.GetValue(TokenHeader);
            var bytes = sent is null ? [] : System.Text.Encoding.ASCII.GetBytes(sent);
            if (!_expected.FixedTimeEquals(bytes))
            {
                throw new RpcException(new Status(StatusCode.Unauthenticated, "A valid agent token is required."));
            }
        }
    }
}
