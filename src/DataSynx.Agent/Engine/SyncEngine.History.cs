using DataSynx.Keys;
using DataSynx.Protocol.Agent.V1;
using DataSynx.Protocol.Namespace.V1;
using DataSynx.Sync.Local;
using DataSynx.Sync.State;
using Google.Protobuf;
using Grpc.Core;
using StateKind = DataSynx.Sync.State.NodeKind;

namespace DataSynx.Agent.Engine;

public sealed partial class SyncEngine
{
    private DataSynx.Sync.Remote.IHistoryApi HistoryApi =>
        _options.History ?? throw new RpcException(new Status(StatusCode.Unimplemented, "History isn't available here."));

    /// <summary>A synced file's versions, newest first (F-8.5).</summary>
    /// <exception cref="RpcException">Not a synced file here.</exception>
    public async Task<IReadOnlyList<FileVersion>> ListVersionsAsync(string localPath, CancellationToken cancellationToken)
    {
        var api = HistoryApi;
        var (node, current) = SyncedFile(localPath);
        var versions = new List<FileVersion>();
        string? page = null;
        do
        {
            var response = await api.GetVersionsAsync(new GetVersionsRequest { Scope = new NamespaceScope(), NodeId = Id(node), PageSize = 500, PageToken = page ?? string.Empty }, cancellationToken).ConfigureAwait(false);
            versions.AddRange(response.Versions.Select(v => new FileVersion
            {
                VersionId = v.VersionId,
                Size = v.SizeBytes,
                CreatedUnixSeconds = v.CreatedUnixSeconds,
                Current = new Guid(v.VersionId.Span, bigEndian: true) == current,
                ByMe = new Guid(v.AuthorAccountId.Span, bigEndian: true) == _accountId,
                ExpiresUnixSeconds = v.ExpiresUnixSeconds,
            }));
            page = response.NextPageToken.Length > 0 ? response.NextPageToken : null;
        }
        while (page is not null && versions.Count < 10_000);

        return versions;
    }

    /// <summary>
    /// Restores a version of a synced file (F-8.5): its content is downloaded (and checked) here, then it replaces the
    /// file if the file hasn't changed since it last synced, or else (or when asked) goes beside it as a copy. The next
    /// round uploads it as a new version; its chunks are already stored, so only the version itself is sent.
    /// </summary>
    /// <returns>Where the restored content is.</returns>
    public async Task<string> RestoreVersionAsync(string localPath, Guid versionId, bool asCopy, CancellationToken cancellationToken)
    {
        var api = HistoryApi;
        var (node, current) = SyncedFile(localPath);
        var path = LocalNames.Normalize(localPath.Replace('\\', '/').Trim('/'));
        if (versionId == current && !asCopy)
        {
            return path; // already that version
        }

        var known = false;
        string? page = null;
        do
        {
            var response = await api.GetVersionsAsync(new GetVersionsRequest { Scope = new NamespaceScope(), NodeId = Id(node), PageSize = 500, PageToken = page ?? string.Empty }, cancellationToken).ConfigureAwait(false);
            known |= response.Versions.Any(v => new Guid(v.VersionId.Span, bigEndian: true) == versionId);
            page = response.NextPageToken.Length > 0 ? response.NextPageToken : null;
        }
        while (!known && page is not null);

        if (!known)
        {
            throw new RpcException(new Status(StatusCode.NotFound, "That version isn't in the file's history (any more)."));
        }

        await _exclusive.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            NodeKey key;
            LocalEntry? expected;
            lock (_gate)
            {
                key = _keyring.KeyOf(node, Live) ?? throw new RpcException(new Status(StatusCode.FailedPrecondition, "The file has no key on this device."));
                expected = _state.GetLocal(path);
            }

            var temp = Os(LocalNames.Child(ParentOf(path), ".dsx-restore-" + versionId.ToString("N")));
            DownloadedVersionPath got;
            using (var fileKeys = key.DeriveFileKeys())
            {
                var downloaded = await _downloads.DownloadAsync(fileKeys, node, versionId, temp, cancellationToken: cancellationToken).ConfigureAwait(false);
                Interlocked.Add(ref _downloadedBytes, downloaded.BytesDownloaded);
                got = new DownloadedVersionPath(downloaded.Path, downloaded.Metadata.Modified);
            }

            try
            {
                if (!asCopy && expected is not null && Matches(path, expected) && SyncedMatchesLocal(path, node))
                {
                    File.Move(got.Path, Os(path), overwrite: true);
                    return path;
                }

                var copy = CopyName(path, _options.Time.GetUtcNow());
                File.Move(got.Path, Os(copy), overwrite: false);
                return copy;
            }
            finally
            {
                File.Delete(got.Path);
                Wake();
            }
        }
        finally
        {
            _exclusive.Release();
        }
    }

    private readonly record struct DownloadedVersionPath(string Path, DateTimeOffset Modified);

    /// <summary>Whether what's recorded as synced for the file is what's recorded locally (no local edit waiting).</summary>
    private bool SyncedMatchesLocal(string path, Guid node)
    {
        lock (_gate)
        {
            return _state.GetLocal(path) is { ContentHash: { } local } && _state.GetSynced(node) is { ContentHash: { } synced } && local.AsSpan().SequenceEqual(synced);
        }
    }

    /// <summary>"report (restored 2026-11-24 1530).txt", made unique.</summary>
    private string CopyName(string path, DateTimeOffset now)
    {
        var parent = ParentOf(path);
        var name = path[(path.LastIndexOf('/') + 1)..];
        var dot = name.LastIndexOf('.');
        var (stem, ext) = dot > 0 ? (name[..dot], name[dot..]) : (name, string.Empty);
        var stamp = now.ToLocalTime().ToString("yyyy-MM-dd HHmm", System.Globalization.CultureInfo.InvariantCulture);
        for (var n = 1; ; n++)
        {
            var candidate = LocalNames.Child(parent, $"{stem} (restored {stamp}{(n > 1 ? $" {n}" : string.Empty)}){ext}");
            if (!Exists(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>The node and current version of a synced file at <paramref name="localPath"/>.</summary>
    private (Guid Node, Guid? Current) SyncedFile(string localPath)
    {
        ArgumentNullException.ThrowIfNull(localPath);
        var path = LocalNames.Normalize(localPath.Replace('\\', '/').Trim('/'));
        lock (_gate)
        {
            return _state.GetLocal(path) is { NodeId: { } id } && _state.GetRemote(id) is { Deleted: false, Kind: StateKind.File } r
                ? (id, r.VersionId)
                : throw new RpcException(new Status(StatusCode.FailedPrecondition, $"\"{path}\" isn't a synced file here."));
        }
    }

    /// <summary>What's in the account's trash, newest first, with names and paths opened here (F-8.5).</summary>
    public async Task<IReadOnlyList<ServerTrashItem>> ListServerTrashAsync(CancellationToken cancellationToken)
    {
        var api = HistoryApi;
        var items = new List<ServerTrashItem>();
        string? page = null;
        do
        {
            var response = await api.ListTrashAsync(new ListTrashRequest { Scope = new NamespaceScope(), PageSize = 1000, PageToken = page ?? string.Empty }, cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                foreach (var n in response.Nodes)
                {
                    if (n.Kind is not (Protocol.Namespace.V1.NodeKind.File or Protocol.Namespace.V1.NodeKind.Folder) || n.ParentId.IsEmpty)
                    {
                        continue;
                    }

                    var id = new Guid(n.NodeId.Span, bigEndian: true);
                    var parent = new Guid(n.ParentId.Span, bigEndian: true);
                    items.Add(new ServerTrashItem
                    {
                        NodeId = n.NodeId,
                        Path = TrashedPath(id, parent, n.EncName),
                        Folder = n.Kind == Protocol.Namespace.V1.NodeKind.Folder,
                        Size = n.CurrentVersion?.SizeBytes ?? 0,
                        DeletedUnixSeconds = n.DeletedUnixSeconds,
                    });
                }
            }

            page = response.NextPageToken.Length > 0 ? response.NextPageToken : null;
        }
        while (page is not null && items.Count < 10_000);

        return items;
    }

    /// <summary>A trashed node's path: its folder's path here (as the server's tree has it) and its name (call holding the gate).</summary>
    private string TrashedPath(Guid id, Guid parent, ByteString encName)
    {
        string name;
        try
        {
            name = _keyring.KeyOf(parent, Known) is { } parentKey
                ? DeriveName(parentKey, id, parent, encName)
                : "(name can't be read)";
        }
        catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or InvalidDataException or ArgumentException)
        {
            name = "(name can't be read)";
        }

        var folder = parent == _rootId ? string.Empty : FolderPath(parent) ?? "(a deleted folder)";
        return folder.Length == 0 ? name : folder + "/" + name;

        static string DeriveName(NodeKey key, Guid id, Guid parent, ByteString encName)
        {
            using var names = key.DeriveFolderKeys();
            return names.OpenName(id, parent, encName.Span);
        }
    }

    private RemoteNode? Known(Guid id) => _state.GetRemote(id);

    /// <summary>A folder's path as the server's tree has it, or null if it's not known here.</summary>
    private string? FolderPath(Guid folder)
    {
        var names = new List<string>();
        for (Guid? at = folder; at is { } id && id != _rootId;)
        {
            if (_state.GetRemote(id) is not { Name: { } name } r)
            {
                return null;
            }

            names.Add(name);
            at = r.ParentId;
        }

        names.Reverse();
        return string.Join('/', names);
    }

    /// <summary>Brings nodes back from the account's trash, under their old folder and name; the next round downloads them.</summary>
    public async Task RestoreFromServerTrashAsync(IReadOnlyList<Guid> nodes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        var api = HistoryApi;
        if (nodes.Count == 0)
        {
            return;
        }

        // The node's current position in the journal, from the trash listing.
        var seqs = new Dictionary<Guid, ulong>();
        string? page = null;
        do
        {
            var response = await api.ListTrashAsync(new ListTrashRequest { Scope = new NamespaceScope(), PageSize = 1000, PageToken = page ?? string.Empty }, cancellationToken).ConfigureAwait(false);
            foreach (var n in response.Nodes)
            {
                seqs[new Guid(n.NodeId.Span, bigEndian: true)] = n.Seq;
            }

            page = response.NextPageToken.Length > 0 ? response.NextPageToken : null;
        }
        while (page is not null);

        var request = new CommitRequest { Scope = new NamespaceScope(), IdempotencyKey = ByteString.CopyFrom(Guid.NewGuid().ToByteArray()) };
        foreach (var node in nodes.Distinct())
        {
            var seq = seqs.TryGetValue(node, out var s) ? s : throw new RpcException(new Status(StatusCode.NotFound, "That item isn't in the trash any more."));
            request.Operations.Add(new Operation { Undelete = new Undelete { NodeId = Id(node), BaseSeq = seq } });
        }

        await _exclusive.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var response = await _api.CommitAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.OutcomeCase != CommitResponse.OutcomeOneofCase.Committed)
            {
                var reason = response.Conflicted?.Conflicts.FirstOrDefault()?.Reason ?? ConflictReason.Unspecified;
                throw new RpcException(new Status(StatusCode.FailedPrecondition, reason switch
                {
                    ConflictReason.NameTaken => "Something with that name is in its place now. Rename or move it, then restore again.",
                    ConflictReason.ParentMissing => "Its folder is gone. Restore the folder first.",
                    _ => "It couldn't be restored (it changed meanwhile). Try again.",
                }));
            }

            await _fetcher.ApplyCommittedAsync(response.Committed.Nodes, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _exclusive.Release();
        }

        Wake();
    }

    /// <summary>Deletes nodes from the account's trash for good.</summary>
    public async Task PurgeFromServerTrashAsync(IReadOnlyList<Guid> nodes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        if (nodes.Count is 0 or > 1000)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Choose 1–1,000 items."));
        }

        var request = new PurgeFromTrashRequest { Scope = new NamespaceScope() };
        request.NodeIds.AddRange(nodes.Distinct().Select(Id));
        await HistoryApi.PurgeFromTrashAsync(request, cancellationToken).ConfigureAwait(false);
    }
}
