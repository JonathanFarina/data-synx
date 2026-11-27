using DataSynx.Agent.Engine;
using DataSynx.Agent.Ipc;
using DataSynx.Agent.Session;
using DataSynx.Agent.Sharing;
using DataSynx.Protocol.Account.V1;
using DataSynx.Protocol.Namespace.V1;
using DataSynx.Protocol.Sharing.V1;
using DataSynx.Protocol.Transfer.V1;
using DataSynx.Sync.Local;
using DataSynx.Sync.Remote;
using DataSynx.Sync.Secrets;
using DataSynx.Sync.Sharing;
using DataSynx.Sync.State;
using DataSynx.Transfer;
using DataSynx.Transfer.Download;
using DataSynx.Transfer.Scheduling;
using DataSynx.Transfer.Upload;
using Grpc.Net.Client;
using Microsoft.Extensions.Logging;

namespace DataSynx.Agent;

/// <summary>What the host runs.</summary>
/// <param name="DataDirectory">The agent's own folder: session, state database, local API socket.</param>
/// <param name="SyncRoot">The folder to keep in sync.</param>
public sealed record AgentHostOptions(string DataDirectory, string SyncRoot)
{
    /// <summary>This device's name (in conflicted copies' names).</summary>
    public string DeviceName { get; init; } = Environment.MachineName;

    /// <summary>The HTTP handler for the server (tests: an in-process server). Null: a normal network connection.</summary>
    public HttpMessageHandler? ServerHandler { get; init; }

    /// <summary>Where the local API listens. Null: <see cref="IpcAddress.ForCurrentUser"/>.</summary>
    public IpcAddress? Ipc { get; init; }

    /// <summary>The clock.</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>
    /// The background agent's local API (D-61): the host serves through it instead of starting its own, and hands it its
    /// control while running. Null: the host starts its own local API (the <c>run</c> command).
    /// </summary>
    public AgentSupervisor? Supervisor { get; init; }

    /// <summary>Wait for <c>StartSync</c> before syncing (the initial selective sync hasn't been done).</summary>
    public bool WaitForStart { get; init; }

    /// <summary>How to reach the server (proxy settings, F-8.4). Ignored with <see cref="ServerHandler"/>.</summary>
    public Daemon.NetworkSettings Network { get; init; } = Daemon.NetworkSettings.System;

    /// <summary>Names never synced, on top of the built-in ones (F-8.4).</summary>
    public IReadOnlyCollection<string>? Ignored { get; init; }

    /// <summary>Upload limit in bytes per second (0: none) to start with.</summary>
    public long UploadLimit { get; init; }

    /// <summary>Download limit in bytes per second (0: none) to start with.</summary>
    public long DownloadLimit { get; init; }

    /// <summary>Where Finder's badges are written (F-8.9): the app group's container on macOS, else null (none).</summary>
    public string? BadgeFolder { get; init; } = Daemon.FinderBadges.FolderFor(DataDirectory);
}

/// <summary>
/// The headless agent (F-5.14): loads this device's session, unlocks the account keys from the OS secret store, keeps the
/// access token fresh, and runs the sync engine on the folder with the local API beside it, until cancelled or the session
/// ends (then it reports signed out and stops).
/// </summary>
public sealed class AgentHost(AgentHostOptions options, ISecretStore secrets, ILoggerFactory? logging = null)
{
    /// <summary>The session store in <see cref="AgentHostOptions.DataDirectory"/>.</summary>
    public SessionStore Sessions { get; } = new(options.DataDirectory, secrets);

    /// <summary>The local API's control surface while running (tests read status through it).</summary>
    public AgentControl? Control { get; private set; }

    /// <summary>A channel to <paramref name="server"/> through the configured handler.</summary>
    public GrpcChannel Channel(Uri server) => GrpcChannel.ForAddress(server, new GrpcChannelOptions
    {
        HttpHandler = options.ServerHandler ?? options.Network.Handler(),
        DisposeHttpClient = options.ServerHandler is null,
    });

    /// <summary>Runs until cancelled. Returns false if there's no session (sign in first) or it ended while running.</summary>
    /// <exception cref="SyncRootMissingException">The sync folder doesn't exist.</exception>
    public async Task<bool> RunAsync(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(options.SyncRoot))
        {
            throw new SyncRootMissingException($"The sync folder {options.SyncRoot} doesn't exist.");
        }

        if (Sessions.Load() is not var (session, sessionSecrets))
        {
            return false;
        }

        using var _ = sessionSecrets;
        using var account = sessionSecrets.UnlockAccount(session.KeyMaterial);
        using var device = sessionSecrets.Device();
        using var channel = Channel(session.Server);
        var tokens = new AccessTokens(new AccountService.AccountServiceClient(channel), Sessions, session.DeviceId, device, sessionSecrets.RefreshTokenText(), options.Time);
        try
        {
            await tokens.RefreshAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SessionEndedException)
        {
            Sessions.Clear();
            return false;
        }

        using var state = SyncStateDb.Open(Path.Combine(options.DataDirectory, $"state-{session.AccountId:N}.db"), session.AccountId); // one per account
        var gate = new Lock();
        var scheduler = new TransferScheduler(new SchedulerOptions());
        var uploadLimit = new BandwidthLimiter(Math.Max(options.UploadLimit, 0), options.Time);
        var downloadLimit = new BandwidthLimiter(Math.Max(options.DownloadLimit, 0), options.Time);
        var trash = new LocalTrash(options.SyncRoot, options.Time);
        var control = new AgentControl(state, gate, scheduler, trash, uploadLimit, downloadLimit, session.KeyMaterial.RootFolderId);
        Control = control;
        using var http = new HttpClient(options.ServerHandler ?? options.Network.Handler(), disposeHandler: options.ServerHandler is null);
        var tickets = new TicketExecutor(http, options.Time, new TicketExecutorOptions { OnCongestion = scheduler.ReportCongestion });
        var transfer = new TransferService.TransferServiceClient(channel);
        var ns = new NamespaceService.NamespaceServiceClient(channel);
        UploadPipeline Uploads(ITransferApi api) => new(api, tickets, new UploadOptions { Scheduler = scheduler, Limiter = uploadLimit });
        DownloadPipeline Downloads(IDownloadApi api) => new(api, tickets, new DownloadOptions { Scheduler = scheduler, Limiter = downloadLimit });
        var transferApi = new GrpcTransferApi(transfer, tokens.Header);
        var downloadApi = new GrpcDownloadApi(ns, transfer, tokens.Header);
        var namespaces = new GrpcNamespaceApi(ns, tokens.Header);
        var directory = new GrpcShareDirectory(new SharingService.SharingServiceClient(channel), new KeyDirectoryService.KeyDirectoryServiceClient(channel),
            new LinkService.LinkServiceClient(channel), tokens.Header);
        using var uploads = Uploads(transferApi);
        ShareMounts? mounts = null;
        var engineOptions = new SyncEngineOptions(options.SyncRoot, options.DeviceName)
        {
            Time = options.Time,
            AccountEmail = session.Email,
            Ignored = options.Ignored,
            History = namespaces,
            AfterRound = () => mounts?.Wake(),
            Authors = new GrantAuthors(account.AccountId, account.Material.IdentitySigningPublicKey, account.AccountId, async ct =>
                [.. (await directory.OwnedAsync(ct).ConfigureAwait(false)).Where(s => s.Grant is not null).Select(s => (s.Grant.Grant.ToByteArray(), s.Grant.Signature.ToByteArray()))],
                directory, new IdentityPins(state, gate, options.Time), inTree: null, options.Time),
        };
        using var engine = new SyncEngine(state, gate, account, namespaces, uploads, Downloads(downloadApi), control, engineOptions, logging?.CreateLogger<SyncEngine>());
        mounts = new ShareMounts(state, gate, account, directory, new ShareEngineParts(namespaces, transferApi, downloadApi, Uploads, Downloads), control,
            engineOptions with { AfterRound = null, Authors = null }, options.DataDirectory, logging)
        {
            Invites = new InviteCompleter(state, gate, account, directory, new IdentityPins(state, gate, options.Time), options.Time, control.AddNotice,
                logging?.CreateLogger<InviteCompleter>()),
        };
        await using var mountsScope = mounts;
        control.Shares = new ShareActions(account, directory, engine, mounts, options.Time);
        control.Links = new LinkActions(new LinkService.LinkServiceClient(channel), engine, Sessions, options.SyncRoot, session.Server, tokens.Header, options.Time);
        control.Devices = new DeviceActions(new DeviceService.DeviceServiceClient(channel), account, tokens.Header);
        control.Security = new SecurityActions(new AccountService.AccountServiceClient(channel), new DeviceService.DeviceServiceClient(channel), account, Sessions,
            new IdentityPins(state, gate, options.Time), tokens.Header);
        control.Refresh = engine.RefreshRemoteAsync;
        control.Engine = engine;
        if (!options.WaitForStart)
        {
            control.Start();
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var signedOut = false;
        if (options.Supervisor?.Onboarding is { } onboarding)
        {
            onboarding.SignOutRunning = async ct =>
            {
                // End the session on the server while the channel is still up, then stop syncing.
                signedOut = true;
                await AgentSignIn.SignOutAsync(new AccountService.AccountServiceClient(channel), tokens.Current, Sessions, ct).ConfigureAwait(false);
                await stop.CancelAsync().ConfigureAwait(false);
            };
        }

        await using var ipc = options.Supervisor is null
            ? await IpcEndpoint.StartAsync(options.Ipc ?? IpcAddress.ForCurrentUser(options.DataDirectory), new AgentSupervisor(control), cancellationToken).ConfigureAwait(false)
            : null;
        options.Supervisor?.Attach(control);
        using var badgesStop = new CancellationTokenSource();
        var badges = options.BadgeFolder is { } badgeFolder
            ? new Daemon.FinderBadges(badgeFolder, logging?.CreateLogger<Daemon.FinderBadges>()).FollowAsync(control, TimeSpan.FromMilliseconds(500), badgesStop.Token)
            : Task.CompletedTask;
        try
        {
            return await RunSessionAsync(tokens, engine, mounts, control, session.Email, stop, cancellationToken).ConfigureAwait(false) && !signedOut;
        }
        finally
        {
            await badgesStop.CancelAsync().ConfigureAwait(false);
            await badges.ConfigureAwait(false);
            if (options.Supervisor is { } supervisor)
            {
                supervisor.Detach();
                if (supervisor.Onboarding is { } o)
                {
                    o.SignOutRunning = null;
                }
            }
        }
    }

    private async Task<bool> RunSessionAsync(AccessTokens tokens, SyncEngine engine, ShareMounts mounts, AgentControl control, string email, CancellationTokenSource stop, CancellationToken cancellationToken)
    {
        var refresher = tokens.RunAsync(stop.Token);
        try
        {
            await control.Started.WaitAsync(stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await stop.CancelAsync().ConfigureAwait(false);
            try
            {
                await refresher.ConfigureAwait(false);
            }
            catch (Exception e) when (e is OperationCanceledException or SessionEndedException)
            {
                // stopped before syncing started
            }

            return !cancellationToken.IsCancellationRequested;
        }

        var syncing = engine.RunAsync(stop.Token);
        var sharing = mounts.RunAsync(stop.Token);
        var first = await Task.WhenAny(refresher, syncing).ConfigureAwait(false);
        await stop.CancelAsync().ConfigureAwait(false);
        var ended = false;
        try
        {
            await first.ConfigureAwait(false);
        }
        catch (SessionEndedException)
        {
            ended = true;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // stopping (cancelled, or signed out)
        }

        foreach (var t in new[] { refresher, syncing, sharing }.Where(t => t != first))
        {
            try
            {
                await t.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // stopped with the host
            }
        }

        if (ended)
        {
            control.Publish(new Protocol.Agent.V1.AgentStatus { State = Protocol.Agent.V1.SyncState.SignedOut, AccountEmail = email, SyncRoot = options.SyncRoot });
            Sessions.Clear();
            return false;
        }

        return true;
    }
}
