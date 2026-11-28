using DataSynx.Agent.Engine;
using DataSynx.Agent.Ipc;
using DataSynx.Core.Formats;
using DataSynx.Keys;
using MountStatus = DataSynx.Protocol.Agent.V1.MountStatus;
using DataSynx.Protocol.Sharing.V1;
using DataSynx.Sync.Remote;
using DataSynx.Sync.Sharing;
using DataSynx.Sync.State;
using DataSynx.Transfer.Download;
using DataSynx.Transfer.Upload;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using StateKind = DataSynx.Sync.State.NodeKind;

namespace DataSynx.Agent.Sharing;

/// <summary>One share as the agent sees it: where its mount is, and what it lets this account do.</summary>
/// <param name="ShareId">The share.</param>
/// <param name="MountId">Its mount node in this account's tree.</param>
/// <param name="LocalPath">The mount's folder, relative to the sync root.</param>
/// <param name="Name">The mount's name (its folder's name).</param>
public sealed record MountPlace(Guid ShareId, Guid MountId, string LocalPath, string Name);

/// <summary>What the agent needs from the server about shares (a seam for tests).</summary>
public interface IShareDirectory
{
    /// <summary>The shares this account received (every status).</summary>
    Task<IReadOnlyList<Share>> ReceivedAsync(CancellationToken cancellationToken);

    /// <summary>The shares this account granted, or that were granted on its tree (every status).</summary>
    Task<IReadOnlyList<Share>> OwnedAsync(CancellationToken cancellationToken);

    /// <summary>An account's published identity keys.</summary>
    Task<GetPublicIdentityResponse> IdentityAsync(Guid accountId, CancellationToken cancellationToken);

    /// <summary>Accepts a share with its new mount.</summary>
    Task AcceptAsync(AcceptShareRequest request, CancellationToken cancellationToken);

    /// <summary>Declines (or leaves) a share.</summary>
    Task DeclineAsync(Guid shareId, CancellationToken cancellationToken);

    /// <summary>Completes an invite with the grant for the account that signed up.</summary>
    Task CompletePendingAsync(Guid shareId, SealedGrant grant, CancellationToken cancellationToken);

    /// <summary>The signed grants on a share's node, above it and inside it (for checking authors).</summary>
    Task<IReadOnlyList<(byte[] Grant, byte[] Signature)>> GrantsAsync(Guid shareId, CancellationToken cancellationToken);

    /// <summary>An account's published identity keys by address; null if no account has it.</summary>
    Task<GetPublicIdentityResponse?> IdentityByEmailAsync(string email, CancellationToken cancellationToken);

    /// <summary>Creates shares of a node in this account's tree.</summary>
    Task<IReadOnlyList<Share>> CreateAsync(CreateSharesRequest request, CancellationToken cancellationToken);

    /// <summary>Ends a share this account granted (and what was shared onward from it).</summary>
    Task RevokeAsync(Guid shareId, CancellationToken cancellationToken);

    /// <summary>Replaces a share's grant (same terms, a new node key after a re-key).</summary>
    Task UpdateGrantAsync(Guid shareId, SealedGrant grant, CancellationToken cancellationToken);

    /// <summary>This account's links to a node.</summary>
    Task<IReadOnlyList<Link>> LinksAsync(Guid nodeId, CancellationToken cancellationToken);
}

/// <summary><see cref="IShareDirectory"/> over gRPC.</summary>
public sealed class GrpcShareDirectory(
    SharingService.SharingServiceClient sharing, KeyDirectoryService.KeyDirectoryServiceClient keys, LinkService.LinkServiceClient links, Func<Metadata> auth) : IShareDirectory
{
    /// <inheritdoc />
    public async Task<GetPublicIdentityResponse?> IdentityByEmailAsync(string email, CancellationToken cancellationToken)
    {
        try
        {
            return await keys.GetPublicIdentityAsync(new GetPublicIdentityRequest { Email = email }, auth(), cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (RpcException e) when (e.StatusCode == StatusCode.NotFound)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Share>> CreateAsync(CreateSharesRequest request, CancellationToken cancellationToken) =>
        [.. (await sharing.CreateSharesAsync(request, auth(), cancellationToken: cancellationToken).ConfigureAwait(false)).Shares];

    /// <inheritdoc />
    public async Task RevokeAsync(Guid shareId, CancellationToken cancellationToken) =>
        await sharing.RevokeShareAsync(new RevokeShareRequest { ShareId = Id(shareId) }, auth(), cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task UpdateGrantAsync(Guid shareId, SealedGrant grant, CancellationToken cancellationToken) =>
        await sharing.UpdateShareAsync(new UpdateShareRequest { ShareId = Id(shareId), Grant = grant }, auth(), cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Link>> LinksAsync(Guid nodeId, CancellationToken cancellationToken)
    {
        var all = new List<Link>();
        var request = new ListLinksRequest { NodeId = Id(nodeId), PageSize = 500 };
        do
        {
            var page = await links.ListLinksAsync(request, auth(), cancellationToken: cancellationToken).ConfigureAwait(false);
            all.AddRange(page.Links);
            request.PageToken = page.NextPageToken;
        }
        while (request.PageToken.Length > 0);
        return all;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<Share>> ReceivedAsync(CancellationToken cancellationToken) => ListAsync(ShareDirection.Received, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<Share>> OwnedAsync(CancellationToken cancellationToken) => ListAsync(ShareDirection.Owned, cancellationToken);

    private async Task<IReadOnlyList<Share>> ListAsync(ShareDirection direction, CancellationToken cancellationToken)
    {
        var all = new List<Share>();
        var request = new ListSharesRequest { Direction = direction, PageSize = 500 };
        do
        {
            var page = await sharing.ListSharesAsync(request, auth(), cancellationToken: cancellationToken).ConfigureAwait(false);
            all.AddRange(page.Shares);
            request.PageToken = page.NextPageToken;
        }
        while (request.PageToken.Length > 0);
        return all;
    }

    /// <inheritdoc />
    public async Task<GetPublicIdentityResponse> IdentityAsync(Guid accountId, CancellationToken cancellationToken) =>
        await keys.GetPublicIdentityAsync(new GetPublicIdentityRequest { AccountId = Id(accountId) }, auth(), cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task AcceptAsync(AcceptShareRequest request, CancellationToken cancellationToken) =>
        await sharing.AcceptShareAsync(request, auth(), cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task DeclineAsync(Guid shareId, CancellationToken cancellationToken) =>
        await sharing.DeclineShareAsync(new DeclineShareRequest { ShareId = Id(shareId) }, auth(), cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task CompletePendingAsync(Guid shareId, SealedGrant grant, CancellationToken cancellationToken) =>
        await sharing.CompletePendingShareAsync(new CompletePendingShareRequest { ShareId = Id(shareId), Grant = grant }, auth(), cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<(byte[] Grant, byte[] Signature)>> GrantsAsync(Guid shareId, CancellationToken cancellationToken) =>
        [.. (await sharing.ListShareGrantsAsync(new ListShareGrantsRequest { ShareId = Id(shareId) }, auth(), cancellationToken: cancellationToken).ConfigureAwait(false))
            .Grants.Select(g => (g.Grant.ToByteArray(), g.Signature.ToByteArray()))];

    private static ByteString Id(Guid id) => ByteString.CopyFrom(id.ToByteArray(bigEndian: true));
}

/// <summary>Builds the pieces a share's engine needs (a seam: the host passes its pipelines and server APIs).</summary>
/// <param name="Namespaces">The server's namespace API (unscoped; scoped per share here).</param>
/// <param name="Uploads">Makes an upload pipeline over a (scoped) transfer API.</param>
/// <param name="Downloads">Makes a download pipeline over a (scoped) download API.</param>
/// <param name="TransferApi">The unscoped transfer API.</param>
/// <param name="DownloadApi">The unscoped download API.</param>
public sealed record ShareEngineParts(
    INamespaceApi Namespaces, ITransferApi TransferApi, IDownloadApi DownloadApi, Func<ITransferApi, UploadPipeline> Uploads, Func<IDownloadApi, DownloadPipeline> Downloads);

/// <summary>
/// Syncs the shares placed in this account's tree (F-6.5). The own tree's engine keeps each mount's folder; this runs one
/// more engine per mount, through the share, with its own state database. Each share is checked before its engine starts:
/// <list type="bullet">
/// <item>active and a folder (file shares are listed, not synced, D-57);</item>
/// <item>its granter's identity keys match what this device pinned (a change stops the share until accepted);</item>
/// <item>its grant verifies under those keys and opens the folder key.</item>
/// </list>
/// A viewer's mount runs read-only: edits are kept as copies in the user's own tree. A change of role, a move of the
/// mount, or the share ending restarts or stops its engine within <see cref="RecheckInterval"/>; the own tree's engine
/// removes the folder of a mount the server trashed.
/// </summary>
public sealed partial class ShareMounts : IAsyncDisposable
{
    /// <summary>How often the shares are checked again (and at each <see cref="Wake"/>).</summary>
    public static TimeSpan RecheckInterval { get; set; } = TimeSpan.FromSeconds(30);

    private readonly SyncStateDb _ownState;
    private readonly Lock _ownGate;
    private readonly AccountKeys _account;
    private readonly IShareDirectory _directory;
    private readonly ShareEngineParts _parts;
    private readonly AgentControl? _control;
    private readonly SyncEngineOptions _ownOptions;
    private readonly string _dataDirectory;
    private readonly ILoggerFactory? _logging;
    private readonly ILogger _log;
    private readonly IdentityPins _pins;
    private readonly Dictionary<Guid, Running> _running = [];
    private readonly SemaphoreSlim _reconciling = new(1, 1); // one check at a time: two would start the same mount twice
    private readonly Dictionary<Guid, string> _states = [];
    private readonly System.Threading.Channels.Channel<bool> _wake = System.Threading.Channels.Channel.CreateBounded<bool>(1);

    private sealed record Running(MountPlace Place, bool ReadOnly, byte[] Grant, SyncEngine Engine, SyncStateDb State, UploadPipeline Uploads, NodeKey Key, CancellationTokenSource Stop, Task Task);

    /// <summary>Mounts for the account whose own tree is <paramref name="ownState"/>.</summary>
    public ShareMounts(SyncStateDb ownState, Lock ownGate, AccountKeys account, IShareDirectory directory, ShareEngineParts parts, AgentControl? control,
        SyncEngineOptions ownOptions, string dataDirectory, ILoggerFactory? logging = null)
    {
        _ownState = ownState ?? throw new ArgumentNullException(nameof(ownState));
        _ownGate = ownGate ?? throw new ArgumentNullException(nameof(ownGate));
        _account = account ?? throw new ArgumentNullException(nameof(account));
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        _parts = parts ?? throw new ArgumentNullException(nameof(parts));
        _control = control;
        _ownOptions = ownOptions ?? throw new ArgumentNullException(nameof(ownOptions));
        _dataDirectory = dataDirectory ?? throw new ArgumentNullException(nameof(dataDirectory));
        _logging = logging;
        _log = logging?.CreateLogger<ShareMounts>() ?? (ILogger)NullLogger.Instance;
        _pins = new IdentityPins(ownState, ownGate, ownOptions.Time);
    }

    /// <summary>Completes this account's invites as their recipients sign up (checked with the shares).</summary>
    public InviteCompleter? Invites { get; init; }

    /// <summary>This device's pins of other people's identity keys.</summary>
    public IdentityPins Pins => _pins;

    /// <summary>The mounts whose engines are running now.</summary>
    public IReadOnlyCollection<MountPlace> Active
    {
        get
        {
            lock (_running)
            {
                return [.. _running.Values.Select(r => r.Place)];
            }
        }
    }

    /// <summary>Asks for a check as soon as possible (the own engine calls this after each round).</summary>
    public void Wake() => _wake.Writer.TryWrite(true);

    /// <summary>Checks the shares, then again at each wake-up or <see cref="RecheckInterval"/>, until cancelled (then returns).</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await ReconcileAsync(cancellationToken).ConfigureAwait(false);
                if (Invites is { } invites)
                {
                    await invites.RunDueAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                // a server or network failure, or a share that doesn't decode: logged, tried again at the next check
                LogCheckFailed(_log, e);
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                return; // stopping mid-check
            }

            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            wait.CancelAfter(RecheckInterval);
            try
            {
                await _wake.Reader.ReadAsync(wait.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // time for the periodic check, or stopping
            }
        }
    }

    /// <summary>The mounts in the own tree that this device holds: each a folder on disk the own engine agreed on.</summary>
    public List<MountPlace> Places()
    {
        lock (_ownGate)
        {
            var snapshot = _ownState.Snapshot(_account.RootFolder.NodeId);
            var mounts = snapshot.Remote.Where(r => r is { Kind: StateKind.Mount, Deleted: false, MountShareId: not null }).ToDictionary(r => r.NodeId);
            var synced = snapshot.Synced.Where(n => mounts.ContainsKey(n.NodeId)).Select(n => n.NodeId).ToHashSet();
            return [.. snapshot.Local
                .Where(e => e.Kind == LocalKind.Folder && e.NodeId is { } id && synced.Contains(id) && !e.Dirty)
                .Select(e => new MountPlace(mounts[e.NodeId!.Value].MountShareId!.Value, e.NodeId!.Value, e.Path, e.Path[(e.Path.LastIndexOf('/') + 1)..]))];
        }
    }

    /// <summary>One check: starts, restarts and stops share engines to match the mounts and the shares' current terms.</summary>
    public async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        await _reconciling.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ReconcileCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _reconciling.Release();
        }
    }

    private async Task ReconcileCoreAsync(CancellationToken cancellationToken)
    {
        var places = Places().ToDictionary(p => p.ShareId);
        var shares = places.Count == 0 && _running.Count == 0 ? [] : await _directory.ReceivedAsync(cancellationToken).ConfigureAwait(false);
        var byId = shares.ToDictionary(s => new Guid(s.ShareId.Span, bigEndian: true));

        // Stop what no longer matches: gone, moved, ended, or with another role.
        foreach (var (shareId, run) in _running.ToList())
        {
            var share = byId.GetValueOrDefault(shareId);
            var place = places.GetValueOrDefault(shareId);
            var reason = run.Task.IsFaulted ? $"Stopped syncing: {run.Task.Exception!.GetBaseException().Message}"
                : share is not { Status: ShareStatus.Active } ? "The share has ended."
                : share.AccountDeletionUnixSeconds > 0 ? Paused(share)
                : place is null ? null
                : place.LocalPath != run.Place.LocalPath ? null
                : (share.Role == Protocol.Sharing.V1.ShareRole.Viewer) != run.ReadOnly ? (run.ReadOnly ? "You can now edit this share." : "This share is now view-only.")
                : share.Grant is not { } g || !g.Grant.Span.SequenceEqual(run.Grant) ? null // renewed (a re-key): restart with the new key
                : "";
            if (reason == string.Empty)
            {
                continue;
            }

            await StopAsync(shareId).ConfigureAwait(false);
            if (reason is { Length: > 0 })
            {
                Notice($"{run.Place.LocalPath}: {reason}");
                _states[shareId] = reason;
            }
        }

        // Start what should run.
        foreach (var (shareId, place) in places)
        {
            if (_running.ContainsKey(shareId))
            {
                continue;
            }

            if (byId.GetValueOrDefault(shareId) is not { Status: ShareStatus.Active, Grant: { } grant } share)
            {
                _states[shareId] = "The share has ended.";
                continue;
            }

            if (share.AccountDeletionUnixSeconds > 0)
            {
                // Paused (F-3.9): its files stay here, nothing syncs either way; it starts again if they keep their account.
                var paused = Paused(share);
                if (_states.GetValueOrDefault(shareId) != paused)
                {
                    Notice($"{place.LocalPath}: {paused}");
                }

                _states[shareId] = paused;
                continue;
            }

            try
            {
                await StartAsync(place, share, grant, cancellationToken).ConfigureAwait(false);
            }
            catch (ShareRefusedException e)
            {
                if (_states.GetValueOrDefault(shareId) != e.Message)
                {
                    Notice($"{place.LocalPath}: {e.Message}");
                }

                _states[shareId] = e.Message;
            }
        }

        PublishMounts(places.Values, byId);
    }

    /// <summary>What a paused share says: whose account is going, and when the share ends.</summary>
    internal static string Paused(Share share) =>
        $"{share.OwnerEmail} is deleting their account. This folder is paused, and stops being shared on {DateTimeOffset.FromUnixTimeSeconds(share.AccountDeletionUnixSeconds).UtcDateTime.ToString("d MMMM", System.Globalization.CultureInfo.InvariantCulture)}. Copy anything you want to keep into your own folders.";

    private async Task StartAsync(MountPlace place, Share share, SealedGrant grant, CancellationToken cancellationToken)
    {
        var granter = new Guid(share.GranterAccountId.Span, bigEndian: true);
        var check = _pins.Check(await _directory.IdentityAsync(granter, cancellationToken).ConfigureAwait(false));
        if (check.Outcome == PinOutcome.Changed)
        {
            throw new ShareRefusedException($"{check.Pin.Email}'s keys have changed since this device last saw them. Compare safety numbers with them, then accept the change.");
        }

        ShareGrant accepted;
        NodeKey key;
        try
        {
            (accepted, key) = ShareSeal.Accept(_account, new SealedShare(grant.Grant.ToByteArray(), grant.Signature.ToByteArray(), grant.SealedNodeKey.ToByteArray()),
                check.Pin.SigningPublicKey, _ownOptions.Time.GetUtcNow());
        }
        catch (Exception e) when (e is InvalidDataException or KeyUnwrapException or ArgumentException)
        {
            throw new ShareRefusedException("The share's grant doesn't check out, so it isn't synced.");
        }

        if (accepted.ShareId != place.ShareId || !accepted.NodeIsFolder)
        {
            key.Dispose();
            throw new ShareRefusedException(accepted.NodeIsFolder ? "The share's grant is for another share." : "Shared files are listed but not synced by this agent yet; open them from the app.");
        }

        var readOnly = accepted.Role == Core.Formats.ShareRole.Viewer;
        var root = Path.Combine(_ownOptions.Root, place.LocalPath.Replace('/', Path.DirectorySeparatorChar));
        if (!readOnly)
        {
            Writable(root); // it may have been a viewer's mount
        }

        var dir = Path.Combine(_dataDirectory, "shares");
        Directory.CreateDirectory(dir);
        var state = SyncStateDb.Open(Path.Combine(dir, $"{place.ShareId:N}.db"), _account.AccountId);
        var uploads = _parts.Uploads(new ScopedTransferApi(_parts.TransferApi, place.ShareId));
        var options = _ownOptions with
        {
            Root = root,
            ReadOnly = readOnly,
            CopiesTo = Path.Combine(_ownOptions.Root, $"{place.Name} (my changes)"),
            OnCopiedOut = (path, copy) => Notice($"You can only view {place.LocalPath}: your change to {path} was kept as {Path.GetRelativePath(_ownOptions.Root, copy)}."),
            ConfirmMassDelete = _ownOptions.ConfirmMassDelete,
        };
        var stateGate = new Lock();
        options = options with
        {
            Authors = new GrantAuthors(_account.AccountId, _account.Material.IdentitySigningPublicKey, new Guid(share.OwnerAccountId.Span, bigEndian: true),
                ct => _directory.GrantsAsync(place.ShareId, ct), _directory, _pins, id =>
                {
                    lock (stateGate)
                    {
                        return state.GetRemote(id) is not null;
                    }
                }, _ownOptions.Time),
        };
        var engine = new SyncEngine(state, stateGate, _account, new ScopedNamespaceApi(_parts.Namespaces, place.ShareId), uploads,
            _parts.Downloads(new ScopedDownloadApi(_parts.DownloadApi, place.ShareId)), null, options, _logging?.CreateLogger<SyncEngine>(), key);
        var stop = new CancellationTokenSource();
        var task = Task.Run(() => engine.RunAsync(stop.Token), CancellationToken.None);
        lock (_running)
        {
            _running[place.ShareId] = new Running(place, readOnly, grant.Grant.ToByteArray(), engine, state, uploads, key, stop, task);
        }

        _states[place.ShareId] = readOnly ? "syncing (view only)" : "syncing";
        LogStarted(_log, place.LocalPath, readOnly);
    }

    private async Task StopAsync(Guid shareId)
    {
        Running? run;
        lock (_running)
        {
            if (!_running.Remove(shareId, out run))
            {
                return;
            }
        }

        await run.Stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await run.Task.ConfigureAwait(false);
        }
        catch (Exception) when (run.Stop.IsCancellationRequested)
        {
            // stopped, or had already failed (reported by the caller)
        }

        run.Engine.Dispose();
        run.Uploads.Dispose();
        run.State.Dispose();
        run.Key.Dispose();
        run.Stop.Dispose();
        _states.Remove(shareId);
        LogStopped(_log, run.Place.LocalPath);
    }

    /// <summary>Gives back write permission to every file under <paramref name="root"/>.</summary>
    private static void Writable(string root)
    {
        if (!Directory.Exists(root))
        {
            return;
        }

        foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            try
            {
                SyncEngine.Writable(f, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // gone, or not ours to change: the engine reports what it can't sync
            }
        }
    }

    private void PublishMounts(IEnumerable<MountPlace> places, Dictionary<Guid, Share> shares) =>
        _control?.SetMounts([.. places.Select(p => new MountStatus
        {
            Path = p.LocalPath,
            OwnerEmail = shares.GetValueOrDefault(p.ShareId)?.OwnerEmail ?? string.Empty,
            ReadOnly = shares.GetValueOrDefault(p.ShareId)?.Role == Protocol.Sharing.V1.ShareRole.Viewer,
            State = _states.GetValueOrDefault(p.ShareId) ?? string.Empty,
        })]);

    private void Notice(string text)
    {
        LogNotice(_log, text);
        _control?.AddNotice(text);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _reconciling.WaitAsync().ConfigureAwait(false);
        foreach (var id in _running.Keys.ToList())
        {
            await StopAsync(id).ConfigureAwait(false);
        }
    }

    [LoggerMessage(EventId = 5101, Level = LogLevel.Warning, Message = "Checking shares failed; trying again later")]
    private static partial void LogCheckFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 5102, Level = LogLevel.Information, Message = "Syncing the share mounted at {Path} (view only: {ReadOnly})")]
    private static partial void LogStarted(ILogger logger, string path, bool readOnly);

    [LoggerMessage(EventId = 5104, Level = LogLevel.Information, Message = "Stopped syncing the share mounted at {Path}")]
    private static partial void LogStopped(ILogger logger, string path);

    [LoggerMessage(EventId = 5103, Level = LogLevel.Information, Message = "{Notice}")]
    private static partial void LogNotice(ILogger logger, string notice);
}

/// <summary>A share this device won't sync, with the reason for the user.</summary>
public sealed class ShareRefusedException(string message) : Exception(message);
