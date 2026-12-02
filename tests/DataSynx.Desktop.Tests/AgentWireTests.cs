using DataSynx.Agent.Ipc;
using DataSynx.Desktop.Agent;
using DataSynx.Protocol.Agent.V1;
using Grpc.Core;

namespace DataSynx.Desktop.Tests;

/// <summary>The app's own connection (it can't use the agent's code, G3.5) agrees with the agent on the socket and the token file.</summary>
public sealed class AgentWireTests : IAsyncLifetime
{
    // Unix socket paths are limited to about 100 bytes: keep the folder short.
    private readonly string _dir = Path.Combine(OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp", "dsx-wire-" + Guid.NewGuid().ToString("N")[..8]); // short, for macOS's socket path limit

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
        var location = new AgentLocation(_dir);
        using var connection = new AgentConnection(location);
        Assert.False(await connection.IsRunningAsync(Ct));

        var supervisor = new AgentSupervisor();
        var endpoint = await IpcEndpoint.StartAsync(IpcAddress.ForCurrentUser(_dir), supervisor, Ct);
        try
        {
            var address = IpcAddress.ForCurrentUser(_dir);
            if (OperatingSystem.IsWindows())
            {
                Assert.Equal(address.PipeName, location.ReadPipeName()); // the agent names its pipe for the app (F-8.10)
                Assert.Equal(address.PipeFilePath, location.PipeFilePath);
            }
            else
            {
                Assert.Equal(address.SocketPath, location.SocketPath);
            }

            Assert.Equal(address.TokenPath, location.TokenPath);
            Assert.True(await connection.IsRunningAsync(Ct));
            Assert.Equal(SyncState.SignedOut, (await connection.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: Ct)).State);

            // A restart makes a new token: the same connection picks it up.
            await endpoint.DisposeAsync();
            Assert.False(await connection.IsRunningAsync(Ct));
            Assert.Null(location.ReadPipeName()); // gone with the agent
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
