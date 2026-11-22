extern alias agent;

using agent::DataSynx.Agent;
using agent::DataSynx.Agent.Ipc;
using agent::DataSynx.Agent.Session;
using DataSynx.Protocol.Account.V1;
using DataSynx.Sync.Secrets;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Data.Sqlite;

namespace DataSynx.Api.Tests;

/// <summary>The headless agent (F-5.14): sign-in with MFA, the saved session, refresh, running against the real API, sign-out.</summary>
public sealed partial class SignInTests
{
    private async Task<(AgentHost Host, string Data, InMemorySecretStore Secrets)> AgentHostAsync(string folder)
    {
        var data = Path.Combine(Path.GetTempPath(), "dsx-agent-" + Guid.NewGuid().ToString("N"));
        _cleanupDirectories.Add(data);
        Directory.CreateDirectory(folder);
        var secrets = new InMemorySecretStore();
        var host = new AgentHost(new AgentHostOptions(data, folder)
        {
            DeviceName = "headless",
            ServerHandler = _factory.Server.CreateHandler(),
            Ipc = new IpcAddress(OperatingSystem.IsWindows() ? null : Path.Combine(data, "agent.sock"), OperatingSystem.IsWindows() ? "dsx-test-" + Guid.NewGuid().ToString("N") : null),
        }, secrets);
        return await Task.FromResult((host, data, secrets));
    }

    [Fact]
    public async Task The_headless_agent_signs_in_with_MFA_names_its_device_and_syncs()
    {
        var mfa = await EnrolledAsync("headless@example.com");
        var a = mfa.Account;
        var store = await AddFileSystemStoreAsync("fs-headless");
        await VerifyEmailAsync(a.AccountId);
        await UseStoreAsync(a.AccountId, store);
        var folder = Path.Combine(Path.GetTempPath(), "dsx-headless-" + Guid.NewGuid().ToString("N"));
        _cleanupDirectories.Add(folder);
        var (host, _, secrets) = await AgentHostAsync(folder);

        // A wrong password is refused before anything is saved.
        await Assert.ThrowsAsync<SignInFailedException>(() => SignIn("wrong password"));
        Assert.Null(host.Sessions.Load());

        var asked = 0;
        var (session, account, access) = await SignIn(Password, () => asked++);
        using (account)
        {
            Assert.Equal(1, asked); // the second factor was asked for
            Assert.Equal((a.AccountId, a.Email), (session.AccountId, session.Email));

            // Only this account's devices can read the device's name.
            var devices = await new DeviceService.DeviceServiceClient(_channel).ListDevicesAsync(new ListDevicesRequest(), Bearer(access), cancellationToken: Ct);
            var mine = Assert.Single(devices.Devices, d => new Guid(d.DeviceId.Span, bigEndian: true) == session.DeviceId);
            Assert.Equal("headless", account.OpenDeviceName(session.DeviceId, mine.EncName.Span));
        }

        // The session survives a restart: loaded from session.json and the secret store, refreshed with a device proof, and the
        // new (single-use) refresh token saved at once.
        var (loaded, loadedSecrets) = host.Sessions.Load()!.Value;
        using (loadedSecrets)
        using (var device = loadedSecrets.Device())
        {
            var first = loadedSecrets.RefreshTokenText();
            var tokens = new AccessTokens(Client, host.Sessions, loaded.DeviceId, device, first);
            await tokens.RefreshAsync(Ct);
            Assert.NotNull(tokens.Current);
            using var saved = host.Sessions.Load()!.Value.Secrets;
            Assert.NotEqual(first, saved.RefreshTokenText());
        }

        // Running: a file written into the folder reaches another device, and the local API shows the status.
        using var run = new CancellationTokenSource();
        var running = host.RunAsync(run.Token);
        _time.Advance(TimeSpan.FromSeconds(DataSynx.Core.Crypto.Totp.StepSeconds)); // a fresh code for the other device's sign-in
        var challenge = (await LoginAsync(a, NewDevice())).MfaChallenge;
        var otherSession = (await Complete(challenge, totp: CodeAt(mfa.Secret))).Session;
        await using var other = await DeviceAsync(a, "other", session: otherSession);
        File.WriteAllText(Path.Combine(folder, "from-headless.txt"), "hello from the agent");
        for (var i = 0; !other.Exists("from-headless.txt"); i++)
        {
            Assert.True(i < 300, "The agent's file never reached the other device.");
            await Task.Delay(100, Ct);
            await other.SyncAsync();
        }

        other.Write("from-other.txt", "hi back");
        await other.SyncAsync();
        await WaitForAsync(() => File.Exists(Path.Combine(folder, "from-other.txt")) ? "ok" : null);
        Assert.Equal("hello from the agent", other.Read("from-headless.txt"));
        var status = await WaitForAsync(() => host.Control?.Status is { State: Protocol.Agent.V1.SyncState.UpToDate } s ? s : null);
        Assert.Equal((a.Email, folder), (status.AccountEmail, status.SyncRoot));
        await run.CancelAsync();
        Assert.True(await running);

        // Signing out ends the session on the server and forgets everything here; running again needs a new sign-in.
        var (_, signOutSecrets) = host.Sessions.Load()!.Value;
        string refresh;
        using (signOutSecrets)
        using (var device = signOutSecrets.Device())
        {
            var tokens = new AccessTokens(Client, host.Sessions, session.DeviceId, device, signOutSecrets.RefreshTokenText());
            await tokens.RefreshAsync(Ct);
            refresh = host.Sessions.Load()!.Value.Secrets.RefreshTokenText();
            await AgentSignIn.SignOutAsync(Client, tokens.Current, host.Sessions, Ct);
            var after = new AccessTokens(Client, new SessionStore(Path.Combine(folder, ".unused"), new InMemorySecretStore()), session.DeviceId, device, refresh);
            await Assert.ThrowsAsync<SessionEndedException>(() => after.RefreshAsync(Ct));
        }

        Assert.Null(host.Sessions.Load());
        Assert.False(await host.RunAsync(Ct));

        // Revoked from another device while signed in here: the next start finds the session ended and forgets it.
        _time.Advance(TimeSpan.FromSeconds(DataSynx.Core.Crypto.Totp.StepSeconds));
        var (again, againKeys, _) = await SignIn(Password);
        againKeys.Dispose();
        await new DeviceService.DeviceServiceClient(_channel).RevokeDeviceAsync(new RevokeDeviceRequest { DeviceId = ByteString.CopyFrom(again.DeviceId.ToByteArray(bigEndian: true)) },
            Bearer(otherSession.AccessToken), cancellationToken: Ct);
        Assert.NotNull(host.Sessions.Load());
        Assert.False(await host.RunAsync(Ct));
        Assert.Null(host.Sessions.Load());
        SqliteConnection.ClearAllPools();

        Task<(AgentSession, Keys.AccountKeys, string)> SignIn(string password, Action? onSecondFactor = null) =>
            AgentSignIn.SignInAsync(Client, new DeviceService.DeviceServiceClient(_channel), _factory.Server.BaseAddress, a.Email, password, "headless",
                _ =>
                {
                    onSecondFactor?.Invoke();
                    return Task.FromResult(new SecondFactor { TotpCode = CodeAt(mfa.Secret) });
                },
                host.Sessions, _time, Ct);
    }
}
