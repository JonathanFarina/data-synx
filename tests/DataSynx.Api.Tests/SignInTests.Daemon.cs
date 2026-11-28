extern alias agent;

using agent::DataSynx.Agent;
using agent::DataSynx.Agent.Daemon;
using agent::DataSynx.Agent.Ipc;
using DataSynx.Sync.Secrets;
using Grpc.Core;
using Microsoft.Data.Sqlite;
using AgentV1 = DataSynx.Protocol.Agent.V1;

namespace DataSynx.Api.Tests;

/// <summary>
/// The background agent the desktop app drives (D-61, F-8.2): its local API is up while signed out, and onboarding runs
/// through it against the real API — sign-up with the recovery key confirmed, email, sign-in (with MFA in two steps), the
/// folder, the first selective sync, then syncing, and sign-out back to waiting.
/// </summary>
public sealed partial class SignInTests
{
    private sealed record RunningDaemon(AgentDaemon Daemon, Task Running, CancellationTokenSource Stop, AgentV1.AgentService.AgentServiceClient Client, Grpc.Net.Client.GrpcChannel Channel, IpcAddress Address, string Data)
        : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Channel.Dispose();
            await Stop.CancelAsync();
            await Running;
            Stop.Dispose();
            SqliteConnection.ClearAllPools();
        }
    }

    /// <summary>A power state the test sets.</summary>
    private sealed class FixedPower(PowerReading reading) : IPowerState
    {
        public PowerReading Reading { get; set; } = reading;

        public bool BatterySupported => true;

        public bool MeteredSupported => true;

        public Task<PowerReading> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(Reading);
    }

    private async Task<RunningDaemon> StartDaemonAsync(string? data = null, InMemorySecretStore? secrets = null, IPowerState? power = null)
    {
        data ??= Path.Combine(Path.GetTempPath(), "dsx-daemon-" + Guid.NewGuid().ToString("N")[..8]);
        _cleanupDirectories.Add(data);
        var address = OperatingSystem.IsWindows()
            ? new IpcAddress(null, "dsx-test-" + Guid.NewGuid().ToString("N")) { TokenFile = Path.Combine(data, IpcAddress.TokenFileName) }
            : new IpcAddress(Path.Combine(data, "agent.sock"), null);
        var daemon = new AgentDaemon(new AgentHostOptions(data, data) { DeviceName = "desktop", ServerHandler = _factory.Server.CreateHandler(), Ipc = address }, secrets ?? new InMemorySecretStore())
        {
            RetryDelay = TimeSpan.FromSeconds(1),
            PowerCheckInterval = TimeSpan.FromMilliseconds(200),
        };
        daemon.Onboarding.Kdf = DataSynx.Core.Crypto.Argon2idParameters.Minimum;
        daemon.Onboarding.ApprovalPollInterval = TimeSpan.FromMilliseconds(200);
        daemon.Preferences = new AgentPreferences(data, daemon.Supervisor, daemon.RunWhileStoppedAsync, power ?? new FixedPower(new PowerReading(false, false)), new LoginItems(Path.Combine(data, "home")))
        {
            AgentCommand = () => ["/opt/datasynx/datasynx-agent"],
            DesktopEntry = new DesktopEntry(Path.Combine(data, "home", ".local", "share"), Path.Combine(data, "home", ".config"), []),
        };
        var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        daemon.Listening += (_, _) => listening.TrySetResult();
        var stop = new CancellationTokenSource();
        var running = daemon.RunAsync(stop.Token);
        await Task.WhenAny(listening.Task, running).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        if (running.IsFaulted)
        {
            await running;
        }

        var (client, channel) = IpcEndpoint.Connect(address);
        return new RunningDaemon(daemon, running, stop, client, channel, address, data);
    }

    [Fact]
    public async Task The_background_agent_onboards_a_new_account_and_a_returning_one_then_syncs_what_was_chosen()
    {
        await using var d = await StartDaemonAsync();
        var c = d.Client;
        var server = _factory.Server.BaseAddress.ToString();

        // Signed out: the local API answers, the status says so, and sync calls wait for a session.
        var setup = await c.GetSetupAsync(new AgentV1.GetSetupRequest(), cancellationToken: Ct);
        Assert.Equal((false, false, false), (setup.SignedIn, setup.RecoveryKeyPending, setup.MfaPending));
        Assert.EndsWith("DataSynx", setup.DefaultFolder, StringComparison.Ordinal);
        Assert.Equal(AgentV1.SyncState.SignedOut, (await c.GetStatusAsync(new AgentV1.GetStatusRequest(), cancellationToken: Ct)).State);
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => c.PauseAsync(new AgentV1.PauseRequest(), cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => c.StartSyncAsync(new AgentV1.StartSyncRequest(), cancellationToken: Ct).ResponseAsync));

        // A second background agent for the same data folder refuses to start.
        var twin = new AgentDaemon(new AgentHostOptions(d.Data, d.Data) { Ipc = new IpcAddress(Path.Combine(d.Data, "twin.sock"), null) }, new InMemorySecretStore());
        await Assert.ThrowsAsync<AgentAlreadyRunningException>(() => twin.RunAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct));

        // Sign-up: plain http only to this machine; the recovery key is shown once and must be confirmed.
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => c.SignUpAsync(new AgentV1.SignUpRequest { Server = "http://example.com", Email = "x@example.com", Password = Password }, cancellationToken: Ct).ResponseAsync));
        var signUp = await c.SignUpAsync(new AgentV1.SignUpRequest { Server = server, Email = "Desktop.New@Example.com", Password = Password }, cancellationToken: Ct);
        var words = signUp.RecoveryKey.Split(' ');
        Assert.Equal(24u, signUp.Words);
        Assert.True((await c.GetSetupAsync(new AgentV1.GetSetupRequest(), cancellationToken: Ct)).RecoveryKeyPending);
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => c.ConfirmRecoveryKeyAsync(Check((1, words[0])), cancellationToken: Ct).ResponseAsync));
        Assert.False((await c.ConfirmRecoveryKeyAsync(Check((3, words[2]), (7, words[6]), (19, "wrong")), cancellationToken: Ct)).Confirmed);
        Assert.True((await c.ConfirmRecoveryKeyAsync(Check((3, words[2].ToUpperInvariant()), (7, " " + words[6]), (19, words[18])), cancellationToken: Ct)).Confirmed);
        Assert.False((await c.GetSetupAsync(new AgentV1.GetSetupRequest(), cancellationToken: Ct)).RecoveryKeyPending);
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => c.ConfirmRecoveryKeyAsync(Check((1, words[0]), (2, words[1]), (3, words[2])), cancellationToken: Ct).ResponseAsync));

        string body;
        await using (var outbox = _db.DataSource.CreateCommand("SELECT text_body FROM email_outbox WHERE to_address = 'desktop.new@example.com' ORDER BY id DESC LIMIT 1"))
        {
            body = (string)(await outbox.ExecuteScalarAsync(Ct))!;
        }

        var token = System.Text.RegularExpressions.Regex.Match(body, @"/verify-email#([A-Za-z0-9_-]{43})").Groups[1].Value;
        await c.VerifyEmailAsync(new AgentV1.VerifyEmailRequest { Token = token }, cancellationToken: Ct); // the server from the sign-up
        Assert.Equal(1L, await Count("SELECT count(*) FROM accounts WHERE email_normalized = 'desktop.new@example.com' AND email_verified_at IS NOT NULL"));

        // A returning user's account has folders already (from another device).
        var a = await SyncAccountAsync("desktop-returning@example.com");
        await using (var other = await DeviceAsync(a, "other"))
        {
            other.Write("Docs/a.txt", "a document");
            other.Write("Docs/Old/b.txt", "older");
            other.Write("Photos/big.jpg", "a big photo");
            await ConvergeAsync(other);
        }

        // Sign-in: a wrong password changes nothing; the right one signs in and saves the session.
        var refused = await Assert.ThrowsAsync<RpcException>(() => c.SignInAsync(new AgentV1.SignInRequest { Server = server, Email = a.Email, Password = "wrong password" }, cancellationToken: Ct).ResponseAsync);
        Assert.Equal(StatusCode.Unauthenticated, refused.StatusCode);
        Assert.Null(d.Daemon.Sessions.Load());
        var signedIn = await c.SignInAsync(new AgentV1.SignInRequest { Server = server, Email = a.Email.ToUpperInvariant(), Password = Password }, cancellationToken: Ct);
        Assert.Equal((true, false, a.Email), (signedIn.SignedIn, signedIn.MfaRequired, signedIn.AccountEmail));
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => c.SignInAsync(new AgentV1.SignInRequest { Server = server, Email = a.Email, Password = Password }, cancellationToken: Ct).ResponseAsync));
        setup = await c.GetSetupAsync(new AgentV1.GetSetupRequest(), cancellationToken: Ct);
        Assert.Equal((true, a.Email, string.Empty, false), (setup.SignedIn, setup.AccountEmail, setup.Folder, setup.SelectionPending));

        // The folder: a full path, not DataSynx's own folder; made if it's missing.
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => c.ChooseFolderAsync(new AgentV1.ChooseFolderRequest { Path = "relative/folder" }, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => c.ChooseFolderAsync(new AgentV1.ChooseFolderRequest { Path = Path.Combine(d.Data, "inside") }, cancellationToken: Ct).ResponseAsync));
        var folder = Path.Combine(Path.GetTempPath(), "dsx-desktop-" + Guid.NewGuid().ToString("N")[..8], "DataSynx");
        _cleanupDirectories.Add(Path.GetDirectoryName(folder)!);
        var chosen = await c.ChooseFolderAsync(new AgentV1.ChooseFolderRequest { Path = folder + Path.DirectorySeparatorChar }, cancellationToken: Ct);
        Assert.Equal((folder, 0u), (chosen.Path, chosen.ExistingItems));
        Assert.True(Directory.Exists(folder));
        Assert.True((await c.GetSetupAsync(new AgentV1.GetSetupRequest(), cancellationToken: Ct)).SelectionPending);

        // The session starts but holds off syncing while the first selection is made from the server's folders.
        Google.Protobuf.Collections.RepeatedField<AgentV1.RemoteFolder>? top = null;
        for (var i = 0; top is null; i++)
        {
            try
            {
                top = (await c.ListRemoteFoldersAsync(new AgentV1.ListRemoteFoldersRequest(), cancellationToken: Ct)).Folders;
            }
            catch (RpcException e) when (e.StatusCode == StatusCode.FailedPrecondition && i < 200)
            {
                await Task.Delay(100, Ct); // the session isn't attached yet
            }
        }

        Assert.Equal(["Docs", "Photos"], top.Select(f => f.Name));
        Assert.Equal([true, false], top.Select(f => f.HasFolders));
        Assert.All(top, f => Assert.False(f.Excluded));
        var docs = top[0];
        var inside = (await c.ListRemoteFoldersAsync(new AgentV1.ListRemoteFoldersRequest { ParentId = docs.NodeId }, cancellationToken: Ct)).Folders;
        Assert.Equal("Old", Assert.Single(inside).Name);
        await c.SetExcludedAsync(new AgentV1.SetExcludedRequest { NodeId = top[1].NodeId, Excluded = true }, cancellationToken: Ct);
        Assert.True((await c.ListRemoteFoldersAsync(new AgentV1.ListRemoteFoldersRequest(), cancellationToken: Ct)).Folders.Single(f => f.Name == "Photos").Excluded);
        await Task.Delay(500, Ct);
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder)); // nothing synced before StartSync

        await c.StartSyncAsync(new AgentV1.StartSyncRequest(), cancellationToken: Ct);
        await WaitForAsync(() => File.Exists(Path.Combine(folder, "Docs", "Old", "b.txt")) && File.Exists(Path.Combine(folder, "Docs", "a.txt")) ? "ok" : null);
        Assert.Equal("a document", await File.ReadAllTextAsync(Path.Combine(folder, "Docs", "a.txt"), Ct));
        var status = await WaitForAsync(() => d.Daemon.Supervisor.Status is { State: AgentV1.SyncState.UpToDate } s ? s : null);
        Assert.Equal((a.Email, folder), (status.AccountEmail, status.SyncRoot));
        Assert.False(Directory.Exists(Path.Combine(folder, "Photos")));
        Assert.False((await c.GetSetupAsync(new AgentV1.GetSetupRequest(), cancellationToken: Ct)).SelectionPending);
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => c.ChooseFolderAsync(new AgentV1.ChooseFolderRequest { Path = folder + "-2" }, cancellationToken: Ct).ResponseAsync));

        // Signing out ends the session on the server, stops syncing and goes back to waiting; the files stay.
        const string signedOutSessions = "SELECT count(*) FROM sessions WHERE account_id = @a AND revoked_at IS NOT NULL";
        var before = await Count(signedOutSessions, ("a", a.AccountId));
        await c.SignOutAsync(new AgentV1.SignOutRequest(), cancellationToken: Ct);
        await WaitForAsync(() => d.Daemon.Supervisor.Control is null && d.Daemon.Supervisor.Status.State == AgentV1.SyncState.SignedOut ? "ok" : null);
        Assert.Null(d.Daemon.Sessions.Load());
        Assert.True(await Count(signedOutSessions, ("a", a.AccountId)) > before, "the session was ended on the server");
        setup = await c.GetSetupAsync(new AgentV1.GetSetupRequest(), cancellationToken: Ct);
        Assert.Equal((false, folder, false), (setup.SignedIn, setup.Folder, setup.SelectionPending));
        Assert.True(File.Exists(Path.Combine(folder, "Docs", "a.txt")));
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => c.ListRemoteFoldersAsync(new AgentV1.ListRemoteFoldersRequest(), cancellationToken: Ct).ResponseAsync));

        static AgentV1.ConfirmRecoveryKeyRequest Check(params (uint Position, string Word)[] words)
        {
            var request = new AgentV1.ConfirmRecoveryKeyRequest();
            request.Words.AddRange(words.Select(w => new AgentV1.RecoveryWord { Position = w.Position, Word = w.Word }));
            return request;
        }
    }

    [Fact]
    public async Task The_background_agent_asks_for_the_second_factor_as_a_separate_step()
    {
        var mfa = await EnrolledAsync("desktop-mfa@example.com");
        await using var d = await StartDaemonAsync();
        var c = d.Client;
        var request = new AgentV1.SignInRequest { Server = _factory.Server.BaseAddress.ToString(), Email = mfa.Account.Email, Password = Password, DeviceName = "my desktop" };
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => c.CompleteSignInAsync(new AgentV1.CompleteSignInRequest { TotpCode = "123456" }, cancellationToken: Ct).ResponseAsync));

        // The first step stops at the second factor; a wrong code ends that attempt.
        var first = await c.SignInAsync(request, cancellationToken: Ct);
        Assert.Equal((false, true), (first.SignedIn, first.MfaRequired));
        Assert.True((await c.GetSetupAsync(new AgentV1.GetSetupRequest(), cancellationToken: Ct)).MfaPending);
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => c.CompleteSignInAsync(new AgentV1.CompleteSignInRequest { TotpCode = "000000" }, cancellationToken: Ct).ResponseAsync));
        Assert.False((await c.GetSetupAsync(new AgentV1.GetSetupRequest(), cancellationToken: Ct)).MfaPending);
        Assert.Null(d.Daemon.Sessions.Load());

        // Again, with a backup code: signed in, with the device named as asked.
        Assert.True((await c.SignInAsync(request, cancellationToken: Ct)).MfaRequired);
        var done = await c.CompleteSignInAsync(new AgentV1.CompleteSignInRequest { BackupCode = mfa.BackupCodes[0] }, cancellationToken: Ct);
        Assert.Equal((true, mfa.Account.Email), (done.SignedIn, done.AccountEmail));
        Assert.NotNull(d.Daemon.Sessions.Load());
        Assert.False((await c.GetSetupAsync(new AgentV1.GetSetupRequest(), cancellationToken: Ct)).MfaPending);

        // Signed in without a folder: signing out still ends the session on the server.
        const string signedOutSessions = "SELECT count(*) FROM sessions WHERE account_id = @a AND revoked_at IS NOT NULL";
        var before = await Count(signedOutSessions, ("a", mfa.Account.AccountId));
        await c.SignOutAsync(new AgentV1.SignOutRequest(), cancellationToken: Ct);
        Assert.Null(d.Daemon.Sessions.Load());
        Assert.True(await Count(signedOutSessions, ("a", mfa.Account.AccountId)) > before, "the session was ended on the server");
    }

    [Fact]
    public async Task The_background_agent_says_its_version_and_exits_cleanly_when_the_app_asks()
    {
        // F-8.13: an app updated in place finds an older agent still running, and restarts it from the new files.
        await using var d = await StartDaemonAsync();
        var setup = await d.Client.GetSetupAsync(new AgentV1.GetSetupRequest(), cancellationToken: Ct);
        Assert.Equal(AgentSupervisor.Version, setup.AgentVersion);
        Assert.Matches(@"^\d+\.\d+\.\d+", setup.AgentVersion);
        Assert.DoesNotContain("+", setup.AgentVersion, StringComparison.Ordinal); // no build metadata

        await d.Client.ShutdownAsync(new AgentV1.ShutdownRequest(), cancellationToken: Ct); // the reply arrives first
        await d.Running.WaitAsync(TimeSpan.FromSeconds(15), Ct); // then the daemon stops by itself
        Assert.False(d.Stop.IsCancellationRequested);
        if (!OperatingSystem.IsWindows())
        {
            Assert.False(File.Exists(Path.Combine(d.Data, "agent.sock")) && await SocketAnswersAsync(Path.Combine(d.Data, "agent.sock")), "the local API is gone");
        }
    }

    private static async Task<bool> SocketAnswersAsync(string path)
    {
        using var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new System.Net.Sockets.UnixDomainSocketEndPoint(path), Ct);
            return true;
        }
        catch (System.Net.Sockets.SocketException)
        {
            return false;
        }
    }

    [Fact]
    public async Task The_background_agent_reports_a_missing_folder_and_recovers_when_it_returns()
    {
        var a = await SyncAccountAsync("desktop-missing@example.com");
        var secrets = new InMemorySecretStore();
        await using var d = await StartDaemonAsync(secrets: secrets);
        var c = d.Client;
        await c.SignInAsync(new AgentV1.SignInRequest { Server = _factory.Server.BaseAddress.ToString(), Email = a.Email, Password = Password }, cancellationToken: Ct);
        var folder = Path.Combine(Path.GetTempPath(), "dsx-missing-" + Guid.NewGuid().ToString("N")[..8]);
        _cleanupDirectories.Add(folder);
        await c.ChooseFolderAsync(new AgentV1.ChooseFolderRequest { Path = folder }, cancellationToken: Ct);
        await WaitForAsync(() => d.Daemon.Supervisor.Control is not null ? "ok" : null);
        await c.StartSyncAsync(new AgentV1.StartSyncRequest(), cancellationToken: Ct);
        await WaitForAsync(() => d.Daemon.Supervisor.Status.State == AgentV1.SyncState.UpToDate ? "ok" : null);

        // The folder disappears (an unplugged drive): the agent stops, says why, and starts again once it's back.
        await d.Stop.CancelAsync();
        await d.Running;
        Directory.Delete(folder, recursive: true);
        d.Channel.Dispose();
        await using var again = await StartDaemonAsync(d.Data, secrets);
        var error = await WaitForAsync(() => again.Daemon.Supervisor.Status is { State: AgentV1.SyncState.Error } s ? s : null);
        Assert.Contains("is missing", error.Error, StringComparison.Ordinal);
        Directory.CreateDirectory(folder);
        // Recovering is a new session and a full first round: give a loaded CI machine time (it timed out at 30 s once,
        // in a full local Linux run, and passed 10 of 10 alone). The message tells slow from stuck if it fails again.
        await WaitForAsync(
            () => again.Daemon.Supervisor.Status.State == AgentV1.SyncState.UpToDate ? "ok" : null,
            TimeSpan.FromSeconds(60),
            () => $"Last status: {again.Daemon.Supervisor.Status.State} '{again.Daemon.Supervisor.Status.Error}'.");

        // The problem was cleared with it: signed out is just signed out.
        await again.Client.SignOutAsync(new AgentV1.SignOutRequest(), cancellationToken: Ct);
        await WaitForAsync(() => again.Daemon.Supervisor.Control is null ? "ok" : null);
        Assert.Equal(AgentV1.SyncState.SignedOut, (await again.Client.GetStatusAsync(new AgentV1.GetStatusRequest(), cancellationToken: Ct)).State);
    }
}
