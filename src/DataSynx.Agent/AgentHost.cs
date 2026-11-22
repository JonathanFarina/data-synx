using DataSynx.Agent.Engine;
using DataSynx.Agent.Ipc;
using DataSynx.Agent.Session;
using DataSynx.Protocol.Account.V1;
using DataSynx.Protocol.Namespace.V1;
using DataSynx.Protocol.Transfer.V1;
using DataSynx.Sync.Local;
using DataSynx.Sync.Remote;
using DataSynx.Sync.Secrets;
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
        HttpHandler = options.ServerHandler ?? new SocketsHttpHandler { EnableMultipleHttp2Connections = true },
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
        var uploadLimit = new BandwidthLimiter(0, options.Time);
        var downloadLimit = new BandwidthLimiter(0, options.Time);
        var trash = new LocalTrash(options.SyncRoot, options.Time);
        var control = new AgentControl(state, gate, scheduler, trash, uploadLimit, downloadLimit, session.KeyMaterial.RootFolderId);
        Control = control;
        using var http = new HttpClient(options.ServerHandler ?? new SocketsHttpHandler(), disposeHandler: options.ServerHandler is null);
        var tickets = new TicketExecutor(http, options.Time, new TicketExecutorOptions { OnCongestion = scheduler.ReportCongestion });
        var transfer = new TransferService.TransferServiceClient(channel);
        var ns = new NamespaceService.NamespaceServiceClient(channel);
        using var uploads = new UploadPipeline(new GrpcTransferApi(transfer, tokens.Header), tickets, new UploadOptions { Scheduler = scheduler, Limiter = uploadLimit });
        var downloads = new DownloadPipeline(new GrpcDownloadApi(ns, transfer, tokens.Header), tickets, new DownloadOptions { Scheduler = scheduler, Limiter = downloadLimit });
        using var engine = new SyncEngine(state, gate, account, new GrpcNamespaceApi(ns, tokens.Header), uploads, downloads, control,
            new SyncEngineOptions(options.SyncRoot, options.DeviceName) { Time = options.Time, AccountEmail = session.Email },
            logging?.CreateLogger<SyncEngine>());
        await using var ipc = await IpcEndpoint.StartAsync(options.Ipc ?? IpcAddress.ForCurrentUser(options.DataDirectory), control, secrets, cancellationToken).ConfigureAwait(false);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var refresher = tokens.RunAsync(stop.Token);
        var syncing = engine.RunAsync(stop.Token);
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
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // stopping
        }

        foreach (var t in new[] { refresher, syncing }.Where(t => t != first))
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
            control.Publish(new Protocol.Agent.V1.AgentStatus { State = Protocol.Agent.V1.SyncState.SignedOut, AccountEmail = session.Email, SyncRoot = options.SyncRoot });
            Sessions.Clear();
            return false;
        }

        return true;
    }
}
