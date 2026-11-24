using System.Diagnostics;
using System.Net.Sockets;
using DataSynx.Protocol.Agent.V1;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;

namespace DataSynx.Desktop.Agent;

/// <summary>
/// The app's line to the background agent (GUARDRAILS G3.5, D-61): gRPC over the agent's Unix socket, each call carrying
/// the token from the agent's token file (read again per call, so an agent restart is picked up). The app has no other
/// way to the user's data.
/// </summary>
public sealed class AgentConnection : IDisposable
{
    /// <summary>The header every call carries.</summary>
    public const string TokenHeader = "x-dsx-agent-token";

    private readonly GrpcChannel _channel;

    /// <summary>A connection to the agent at <paramref name="location"/>.</summary>
    public AgentConnection(AgentLocation location)
    {
        ArgumentNullException.ThrowIfNull(location);
        Location = location;
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(5),
            ConnectCallback = async (_, ct) =>
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(location.SocketPath), ct).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        };
        _channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions { HttpHandler = handler });
        var invoker = _channel.Intercept(metadata =>
        {
            metadata.Add(TokenHeader, location.ReadToken() ?? string.Empty);
            return metadata;
        });
        Client = new AgentService.AgentServiceClient(invoker);
    }

    /// <summary>Where the agent is.</summary>
    public AgentLocation Location { get; }

    /// <summary>The agent's local API.</summary>
    public AgentService.AgentServiceClient Client { get; }

    /// <summary>Whether the agent answers.</summary>
    public async Task<bool> IsRunningAsync(CancellationToken cancellationToken)
    {
        if (Location.ReadToken() is null)
        {
            return false;
        }

        try
        {
            await Client.GetStatusAsync(new GetStatusRequest(), deadline: DateTime.UtcNow.AddSeconds(5), cancellationToken: cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (RpcException e) when (e.StatusCode is StatusCode.Unavailable or StatusCode.DeadlineExceeded or StatusCode.Unauthenticated or StatusCode.Internal)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public void Dispose() => _channel.Dispose();
}

/// <summary>Starts the background agent when it isn't running (it normally starts at login).</summary>
public static class AgentLauncher
{
    /// <summary>The agent's executable: <c>DATASYNX_AGENT</c>, else <c>datasynx-agent</c> beside the app.</summary>
    public static string? AgentExecutable()
    {
        if (Environment.GetEnvironmentVariable("DATASYNX_AGENT") is { Length: > 0 } configured)
        {
            return configured;
        }

        foreach (var name in new[] { "datasynx-agent", "DataSynx.Agent" })
        {
            var path = Path.Combine(AppContext.BaseDirectory, name);
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    /// <summary>Starts <c>datasynx-agent serve</c> for the connection's data folder and waits (up to 20 seconds) for it to answer.</summary>
    /// <returns>Whether it answers.</returns>
    public static async Task<bool> EnsureRunningAsync(AgentConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (await connection.IsRunningAsync(cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        if (AgentExecutable() is not { } agent)
        {
            return false;
        }

        var start = new ProcessStartInfo(agent) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = false, RedirectStandardError = false };
        start.ArgumentList.Add("serve");
        start.ArgumentList.Add("--data");
        start.ArgumentList.Add(connection.Location.DataDirectory);
        using (Process.Start(start))
        {
            // runs on its own; it outlives the app
        }

        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            if (await connection.IsRunningAsync(cancellationToken).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }
}
