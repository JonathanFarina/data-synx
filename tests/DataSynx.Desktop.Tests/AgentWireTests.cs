using DataSynx.Agent.Ipc;
using DataSynx.Desktop.Agent;
using DataSynx.Protocol.Agent.V1;
using Grpc.Core;

namespace DataSynx.Desktop.Tests;

/// <summary>The app's own connection (it can't use the agent's code, G3.5) agrees with the agent on the socket and the token file.</summary>
public sealed class AgentWireTests : IAsyncLifetime
{
    // Unix socket paths are limited to about 100 bytes: keep the folder short.
    private readonly string _dir = Path.Combine("/tmp", "dsx-wire-" + Guid.NewGuid().ToString("N")[..8]);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task The_app_reaches_the_agent_by_its_data_folder_and_notices_when_it_stops_or_restarts()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The Windows client is deferred (D-53, D-61).");
        var location = new AgentLocation(_dir);
        using var connection = new AgentConnection(location);
        Assert.False(await connection.IsRunningAsync(Ct));

        var supervisor = new AgentSupervisor();
        var endpoint = await IpcEndpoint.StartAsync(IpcAddress.ForCurrentUser(_dir), supervisor, Ct);
        try
        {
            Assert.Equal(IpcAddress.ForCurrentUser(_dir).SocketPath, location.SocketPath);
            Assert.Equal(IpcAddress.ForCurrentUser(_dir).TokenPath, location.TokenPath);
            Assert.True(await connection.IsRunningAsync(Ct));
            Assert.Equal(SyncState.SignedOut, (await connection.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: Ct)).State);

            // A restart makes a new token: the same connection picks it up.
            await endpoint.DisposeAsync();
            Assert.False(await connection.IsRunningAsync(Ct));
            endpoint = await IpcEndpoint.StartAsync(IpcAddress.ForCurrentUser(_dir), supervisor, Ct);
            Assert.Equal(SyncState.SignedOut, (await connection.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: Ct)).State);

            // Without the token, nothing.
            File.WriteAllText(location.TokenPath, "not-the-token");
            Assert.Equal(StatusCode.Unauthenticated, (await Assert.ThrowsAsync<RpcException>(() => connection.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: Ct).ResponseAsync)).StatusCode);
        }
        finally
        {
            await endpoint.DisposeAsync();
        }
    }
}
