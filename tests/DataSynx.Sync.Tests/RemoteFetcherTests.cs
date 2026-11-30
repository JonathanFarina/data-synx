using System.Runtime.CompilerServices;
using System.Text;
using DataSynx.Core.Crypto;
using DataSynx.Core.Formats;
using DataSynx.Keys;
using DataSynx.Protocol.Namespace.V1;
using DataSynx.Sync.Remote;
using DataSynx.Sync.State;
using Google.Protobuf;
using Microsoft.Data.Sqlite;
using KeyKind = DataSynx.Keys.NodeKind;
using ProtoKind = DataSynx.Protocol.Namespace.V1.NodeKind;
using StateKind = DataSynx.Sync.State.NodeKind;

namespace DataSynx.Sync.Tests;

/// <summary>
/// The Remote tree from the server (F-5.13): snapshot and change feed decoded with real keys (names, keys, manifests,
/// version seals), tombstones, rebuilds, and tampering refused.
/// </summary>
public sealed class RemoteFetcherTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dsx-fetch-" + Guid.NewGuid().ToString("N"));
    private readonly FakeNamespace _server = new();
    private readonly SyncStateDb _state;
    private readonly Lock _gate = new();
    private readonly RemoteKeyring _keyring;
    private readonly RemoteFetcher _fetcher;

    public RemoteFetcherTests()
    {
        Directory.CreateDirectory(_dir);
        _state = SyncStateDb.Open(Path.Combine(_dir, "state.db"), _server.AccountId);
        _keyring = new RemoteKeyring(_server.Root);
        _fetcher = new RemoteFetcher(_state, _gate, _server, _keyring, _server.AccountId, _server.Author.PublicKey) { PageSize = 2 };
    }

    public void Dispose()
    {
        _keyring.Dispose();
        _state.Dispose();
        _server.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private RemoteNode Remote(Guid id) => _state.GetRemote(id) ?? throw new InvalidOperationException($"{id} isn't in the Remote tree.");

    [Fact]
    public async Task A_snapshot_decodes_names_keys_and_file_content_across_pages()
    {
        var docs = _server.Folder(_server.Root.NodeId, "Docs");
        var modified = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
        var file = _server.File(docs, "Cafe\u0301.txt", "hello"u8.ToArray(), modified); // given as NFD, sealed as NFC
        var big = _server.File(_server.Root.NodeId, "big.bin", new byte[300], modified, inline: false);

        var result = await _fetcher.FetchAsync(Ct);
        Assert.Equal((4, true), (result.Changes, result.Reset));
        Assert.True(_server.SnapshotPages >= 2);
        Assert.Equal($"c{_server.Seq}", _state.Cursor);
        Assert.Equal(("Docs", StateKind.Folder, _server.Root.NodeId), (Remote(docs).Name, Remote(docs).Kind, Remote(docs).ParentId));
        var f = Remote(file);
        Assert.Equal(("Café.txt", 5L, modified.ToUnixTimeMilliseconds()), (f.Name, f.Size, f.ModifiedAt));
        Assert.Equal(Blake3Hashing.Hash("hello"u8).AsSpan().ToArray(), f.ContentHash);
        Assert.Equal(_server.VersionOf(file), f.VersionId);
        Assert.Equal(300, Remote(big).Size);
        Assert.Equal(1, _server.ManifestFetches); // only the one that wasn't inline
        Assert.Null(Remote(_server.Root.NodeId).Name);
    }

    [Fact]
    public async Task Changes_move_rename_edit_and_reuse_what_was_already_checked()
    {
        var a = _server.Folder(_server.Root.NodeId, "A");
        var b = _server.Folder(_server.Root.NodeId, "B");
        var file = _server.File(a, "f.txt", "v1"u8.ToArray(), inline: false);
        await _fetcher.FetchAsync(Ct);
        Assert.Equal(1, _server.ManifestFetches);

        _server.Move(file, b, "g.txt");
        _server.Move(a, b, "A2");
        var result = await _fetcher.FetchAsync(Ct);
        Assert.Equal((2, false), (result.Changes, result.Reset));
        Assert.Equal((b, "g.txt"), (Remote(file).ParentId, Remote(file).Name));
        Assert.Equal((b, "A2"), (Remote(a).ParentId, Remote(a).Name));
        Assert.Equal(1, _server.ManifestFetches); // same version: its checked hash is kept

        _server.Edit(file, "v2, longer"u8.ToArray(), inline: false);
        await _fetcher.FetchAsync(Ct);
        Assert.Equal(Blake3Hashing.Hash("v2, longer"u8).AsSpan().ToArray(), Remote(file).ContentHash);
        Assert.Equal(2, _server.ManifestFetches);

        // A new folder and a file in it, in one batch, the child listed first: parents are decoded first anyway.
        var c = _server.Folder(_server.Root.NodeId, "C");
        var inC = _server.File(c, "in.txt", "x"u8.ToArray());
        _server.Touch(c); // moves C after its child in the feed
        await _fetcher.FetchAsync(Ct);
        Assert.Equal((c, "in.txt"), (Remote(inC).ParentId, Remote(inC).Name));
        Assert.Equal(0, _server.SnapshotsAfterFirst);
    }

    [Fact]
    public async Task A_delete_tombstones_its_subtree_and_an_undelete_brings_it_back()
    {
        var top = _server.Folder(_server.Root.NodeId, "Top");
        var mid = _server.Folder(top, "Mid");
        var leaf = _server.File(mid, "leaf.txt", "x"u8.ToArray());
        var lone = _server.File(top, "lone.txt", "y"u8.ToArray());
        await _fetcher.FetchAsync(Ct);

        _server.Delete(lone);
        _server.Delete(top);
        await _fetcher.FetchAsync(Ct);
        Assert.All(new[] { top, mid, leaf, lone }, id => Assert.True(Remote(id).Deleted));

        _server.Undelete(top);
        var back = await _fetcher.FetchAsync(Ct);
        Assert.False(back.Reset);
        Assert.All(new[] { top, mid, leaf }, id => Assert.False(Remote(id).Deleted));
        Assert.True(Remote(lone).Deleted); // trashed on its own before: stays in trash

        // Created and deleted between two fetches, with a child: neither shows up, and it's no reason to rebuild.
        var brief = _server.Folder(_server.Root.NodeId, "Brief");
        var briefChild = _server.File(brief, "c.txt", "z"u8.ToArray());
        _server.Delete(brief);
        Assert.False((await _fetcher.FetchAsync(Ct)).Reset);
        Assert.Null(_state.GetRemote(brief));
        Assert.Null(_state.GetRemote(briefChild));
    }

    [Fact]
    public async Task The_tree_is_rebuilt_when_the_cursor_is_too_old_or_the_feed_doesnt_fit()
    {
        var gone = _server.Folder(_server.Root.NodeId, "Gone");
        await _fetcher.FetchAsync(Ct);
        _server.Delete(gone);
        await _fetcher.FetchAsync(Ct);
        Assert.True(Remote(gone).Deleted);

        _server.ResetNext = true;
        _server.Folder(_server.Root.NodeId, "New");
        var reset = await _fetcher.FetchAsync(Ct);
        Assert.True(reset.Reset);
        Assert.Null(_state.GetRemote(gone)); // a fresh snapshot has no tombstones

        // A change under a parent this device has never heard of.
        var orphanParent = _server.Folder(_server.Root.NodeId, "Hidden", journal: false);
        var orphan = _server.File(orphanParent, "o.txt", "o"u8.ToArray());
        var rebuilt = await _fetcher.FetchAsync(Ct);
        Assert.True(rebuilt.Reset);
        Assert.Equal(orphanParent, Remote(orphan).ParentId);
    }

    [Fact]
    public async Task After_a_server_restore_the_merge_base_it_no_longer_confirms_is_forgotten_and_only_then()
    {
        // F-9.6, G2.1: a base the restored server doesn't have would make the planner delete or revert newer local work.
        var folder = _server.Folder(_server.Root.NodeId, "Docs");
        var same = _server.File(folder, "same.txt", "kept"u8.ToArray());
        var edited = _server.File(folder, "edited.txt", "v1"u8.ToArray());
        await _fetcher.FetchAsync(Ct);
        var afterBackup = Guid.CreateVersion7();   // made on this device after the backup: the server never had it
        using (var tx = _state.Begin())
        {
            foreach (var id in new[] { folder, same, edited })
            {
                var r = Remote(id);
                tx.UpsertSynced(new SyncedNode(r.NodeId, r.ParentId, r.Kind, r.Name, id == edited ? Guid.CreateVersion7() : r.VersionId, r.Size, r.ContentHash, r.ModifiedAt, null));
            }

            tx.UpsertSynced(new SyncedNode(afterBackup, folder, DataSynx.Sync.State.NodeKind.File, "new.txt", Guid.CreateVersion7(), 3, null, 0, null));
            tx.Commit();
        }

        _server.ResetNext = true; // an ordinary reset (history compacted): the base is trusted as it is
        var plain = await _fetcher.FetchAsync(Ct);
        Assert.Equal((true, false, 0), (plain.Reset, plain.Rewound, plain.BaseForgotten));
        Assert.NotNull(_state.GetSynced(afterBackup));

        _server.RewindNext = true;
        var rewound = await _fetcher.FetchAsync(Ct);
        Assert.Equal((true, true, 2), (rewound.Reset, rewound.Rewound, rewound.BaseForgotten));
        Assert.Null(_state.GetSynced(afterBackup));   // only here now: will be uploaded
        Assert.Null(_state.GetSynced(edited));        // differs from the server's: a conflicted copy, not a revert
        Assert.NotNull(_state.GetSynced(same));       // confirmed: nothing to do
        Assert.NotNull(_state.GetSynced(folder));
    }

    [Fact]
    public async Task Mounts_are_kept_with_their_name_and_share_and_what_is_below_them_is_left_to_sharing()
    {
        var mount = _server.Mount(_server.Root.NodeId);
        var below = _server.Folder(mount, "inside", wrapUnder: _server.Root.NodeId);
        await _fetcher.FetchAsync(Ct);
        var kept = _state.GetRemote(mount)!;
        Assert.Equal((DataSynx.Sync.State.NodeKind.Mount, "Shared", _server.MountShare, null), (kept.Kind, kept.Name, kept.MountShareId, kept.WrappedKey));
        Assert.Null(_state.GetRemote(below));

        // A mount must say which share it shows.
        _server.Wire(mount).MountShareId = ByteString.Empty;
        using var fresh = SyncStateDb.Open(Path.Combine(_dir, "fresh.db"), _server.AccountId);
        using var keyring = new RemoteKeyring(_server.Root);
        await Assert.ThrowsAsync<InvalidDataException>(() => new RemoteFetcher(fresh, new Lock(), _server, keyring, _server.AccountId, _server.Author.PublicKey).FetchAsync(Ct));
    }

    [Fact]
    public async Task A_result_from_a_commit_is_not_undone_by_an_older_change()
    {
        var file = _server.File(_server.Root.NodeId, "f.txt", "v1"u8.ToArray());
        await _fetcher.FetchAsync(Ct);
        var older = _server.Wire(file).Clone();
        _server.Edit(file, "v2"u8.ToArray());
        Assert.True(await _fetcher.ApplyCommittedAsync([_server.Wire(file)], Ct));
        Assert.Equal(_server.VersionOf(file), Remote(file).VersionId);
        Assert.True(await _fetcher.ApplyCommittedAsync([older], Ct));
        Assert.Equal(_server.VersionOf(file), Remote(file).VersionId);
    }

    [Fact]
    public async Task Tampering_stops_the_fetch()
    {
        var file = _server.File(_server.Root.NodeId, "f.txt", "v1"u8.ToArray());

        // A wrapped key that isn't this node's.
        var wire = _server.Wire(file);
        var key = wire.WrappedKey.ToByteArray();
        key[^1] ^= 1;
        wire.WrappedKey = ByteString.CopyFrom(key);
        await Assert.ThrowsAnyAsync<System.Security.Cryptography.CryptographicException>(() => _fetcher.FetchAsync(Ct));

        // A manifest that doesn't match its hash.
        _server.Reset(file);
        _server.Wire(file).CurrentVersion.ManifestHash = ByteString.CopyFrom(new byte[32]);
        await Assert.ThrowsAsync<InvalidDataException>(() => _fetcher.FetchAsync(Ct));

        // A stated size that isn't the manifest's.
        _server.Reset(file);
        _server.Wire(file).CurrentVersion.SizeBytes = 99;
        await Assert.ThrowsAsync<InvalidDataException>(() => _fetcher.FetchAsync(Ct));

        // A version claiming this account as author, signed by someone else.
        _server.Reset(file);
        using var stranger = Ed25519KeyPair.Generate();
        _server.Edit(file, "forged"u8.ToArray(), signer: stranger);
        await Assert.ThrowsAsync<InvalidDataException>(() => _fetcher.FetchAsync(Ct));

        // The name sealed for another node.
        _server.Edit(file, "v3"u8.ToArray());
        var other = _server.File(_server.Root.NodeId, "other.txt", "o"u8.ToArray());
        _server.Wire(other).EncName = _server.Wire(file).EncName;
        await Assert.ThrowsAnyAsync<Exception>(() => _fetcher.FetchAsync(Ct));
        Assert.Null(_state.Cursor); // nothing was recorded
    }

    [Fact]
    public async Task A_version_by_another_author_is_checked_with_the_key_the_authors_give_or_refused()
    {
        using var someone = Ed25519KeyPair.Generate();
        var them = Guid.CreateVersion7();
        var folder = _server.Folder(_server.Root.NodeId, "Team");
        var file = _server.File(folder, "shared.txt", "theirs"u8.ToArray(), author: (them, someone));

        // Without a way to check other authors, their versions are refused.
        await Assert.ThrowsAsync<Sharing.UnauthorizedVersionException>(() => _fetcher.FetchAsync(Ct));

        async Task<Exception?> FetchWith(Authors authors)
        {
            using var fresh = SyncStateDb.Open(Path.Combine(_dir, $"{Guid.NewGuid():N}.db"), _server.AccountId);
            using var keyring = new RemoteKeyring(_server.Root);
            var fetcher = new RemoteFetcher(fresh, new Lock(), _server, keyring, _server.AccountId, _server.Author.PublicKey) { Authors = authors };
            try
            {
                await fetcher.FetchAsync(Ct);
                Assert.Equal(6, fresh.GetRemote(file)!.Size);
                return null;
            }
            catch (Exception e) when (e is InvalidDataException or Sharing.UnauthorizedVersionException)
            {
                return e;
            }
        }

        // The authors are asked about this author, this node and its ancestors, at the version's time.
        var right = new Authors(someone.PublicKey);
        Assert.Null(await FetchWith(right));
        Assert.Equal((them, DateTimeOffset.FromUnixTimeSeconds(_server.Wire(file).CurrentVersion.CreatedUnixSeconds + 1).AddTicks(-1)), (right.Asked!.Value.Author, right.Asked.Value.At));
        Assert.Equal([file, folder, _server.Root.NodeId], right.Asked.Value.Path);

        // A key that didn't sign it, or no right to write it, stops the fetch.
        using var other = Ed25519KeyPair.Generate();
        Assert.IsType<InvalidDataException>(await FetchWith(new Authors(other.PublicKey)));
        Assert.IsType<Sharing.UnauthorizedVersionException>(await FetchWith(new Authors(null)));
    }

    private sealed class Authors(byte[]? key) : Sharing.IVersionAuthors
    {
        public (Guid Author, Guid[] Path, DateTimeOffset At)? Asked { get; private set; }

        public Task<byte[]?> SigningKeyAsync(Guid author, IReadOnlyList<Guid> path, DateTimeOffset at, CancellationToken cancellationToken)
        {
            Asked = (author, [.. path], at);
            return Task.FromResult(key);
        }
    }

    /// <summary>An in-memory namespace with real keys, a journal and the server's change-feed rules.</summary>
    private sealed class FakeNamespace : INamespaceApi, IDisposable
    {
        private readonly Dictionary<Guid, Node> _nodes = [];
        private readonly Dictionary<Guid, NodeKey> _keys = [];
        private readonly Dictionary<Guid, Guid?> _trashedBy = [];
        private readonly Dictionary<Guid, byte[]> _manifests = [];
        private readonly Dictionary<Guid, Node> _pristine = [];
        private int _snapshots;

        public FakeNamespace()
        {
            Root = NodeKey.Create(Guid.CreateVersion7(), KeyKind.Folder);
            _nodes[Root.NodeId] = new Node { NodeId = Id(Root.NodeId), Kind = ProtoKind.Folder, WrappedKey = ByteString.CopyFrom(new byte[61]) };
        }

        public NodeKey Root { get; }

        /// <summary>The share every mount here shows.</summary>
        public Guid MountShare { get; } = Guid.CreateVersion7();

        public Guid AccountId { get; } = Guid.CreateVersion7();

        public Ed25519KeyPair Author { get; } = Ed25519KeyPair.Generate();

        public long Seq { get; private set; }

        public int SnapshotPages { get; private set; }

        public int SnapshotsAfterFirst => Math.Max(0, _snapshots - 1);

        public int ManifestFetches { get; private set; }

        public bool ResetNext { get; set; }

        /// <summary>The next change-feed call says the server was restored from a backup (F-9.6).</summary>
        public bool RewindNext { get; set; }

        public void Dispose()
        {
            foreach (var k in _keys.Values)
            {
                k.Dispose();
            }

            Root.Dispose();
            Author.Dispose();
        }

        public Node Wire(Guid id) => _nodes[id];

        public Guid VersionOf(Guid id) => new(_nodes[id].CurrentVersion.VersionId.Span, bigEndian: true);

        /// <summary>Puts a node back as it was last written properly.</summary>
        public void Reset(Guid id) => _nodes[id] = _pristine[id].Clone();

        private NodeKey KeyOf(Guid id) => id == Root.NodeId ? Root : _keys[id];

        private long Journal(Guid id)
        {
            _nodes[id].Seq = (ulong)++Seq;
            _pristine[id] = _nodes[id].Clone();
            return Seq;
        }

        private Node Place(Guid id, Guid parent, KeyKind kind, string name, Guid? wrapUnder = null)
        {
            var (key, wrapped) = KeyOf(wrapUnder ?? parent).CreateChild(id, kind);
            _keys[id] = key;
            using var folder = KeyOf(wrapUnder ?? parent).DeriveFolderKeys();
            return new Node
            {
                NodeId = Id(id), ParentId = Id(parent), Kind = kind == KeyKind.Folder ? ProtoKind.Folder : ProtoKind.File,
                EncName = ByteString.CopyFrom(folder.SealName(id, parent, name)), NameIndex = ByteString.CopyFrom(folder.NameIndex(name)), WrappedKey = ByteString.CopyFrom(wrapped),
            };
        }

        public Guid Folder(Guid parent, string name, bool journal = true, Guid? wrapUnder = null)
        {
            var id = Guid.CreateVersion7();
            _nodes[id] = Place(id, parent, KeyKind.Folder, name, wrapUnder);
            if (journal)
            {
                Journal(id);
            }
            else
            {
                _pristine[id] = _nodes[id].Clone();
            }

            return id;
        }

        public Guid Mount(Guid parent)
        {
            var id = Guid.CreateVersion7();
            using var folder = KeyOf(parent).DeriveFolderKeys();
            _nodes[id] = new Node { NodeId = Id(id), ParentId = Id(parent), Kind = ProtoKind.Mount, MountShareId = Id(MountShare), EncName = ByteString.CopyFrom(folder.SealName(id, parent, "Shared")), NameIndex = ByteString.CopyFrom(folder.NameIndex("Shared")) };
            Journal(id);
            return id;
        }

        public Guid File(Guid parent, string name, byte[] content, DateTimeOffset? modified = null, bool inline = true, (Guid Account, Ed25519KeyPair Key)? author = null)
        {
            var id = Guid.CreateVersion7();
            _nodes[id] = Place(id, parent, KeyKind.File, name);
            SetVersion(id, content, modified ?? DateTimeOffset.UnixEpoch, inline, author?.Account ?? AccountId, author?.Key ?? Author);
            Journal(id);
            return id;
        }

        public void Edit(Guid id, byte[] content, bool inline = true, Ed25519KeyPair? signer = null)
        {
            SetVersion(id, content, DateTimeOffset.UnixEpoch, inline, AccountId, signer ?? Author);
            Journal(id);
        }

        private void SetVersion(Guid id, byte[] content, DateTimeOffset modified, bool inline, Guid author, Ed25519KeyPair signer)
        {
            using var fileKeys = _keys[id].DeriveFileKeys();
            var versionId = Guid.CreateVersion7();
            var writer = new ManifestWriter(fileKeys.ManifestKey, id, versionId, new ManifestMetadata(modified, 0), (_, _, _) => ValueTask.CompletedTask);
            writer.AddChunkAsync(Blake3Hashing.Hash(content), content.Length).AsTask().GetAwaiter().GetResult();
            var root = writer.FinishAsync(Blake3Hashing.Hash(content)).AsTask().GetAwaiter().GetResult().SealedRoot;
            var manifestHash = VersionIntegrity.ManifestHash(root);
            var previous = _nodes[id].CurrentVersion?.VersionId;
            Guid? baseVersion = previous is { Length: 16 } p ? new Guid(p.Span, bigEndian: true) : null;
            var seal = VersionIntegrity.Create(fileKeys.VersionMacKey, signer, new VersionFields(id, versionId, manifestHash, baseVersion, author));
            _manifests[versionId] = root;
            _nodes[id].CurrentVersion = new Protocol.Namespace.V1.Version
            {
                VersionId = Id(versionId), NodeId = Id(id), BaseVersionId = baseVersion is { } b ? Id(b) : ByteString.Empty, SizeBytes = (ulong)content.Length,
                ManifestHash = ByteString.CopyFrom(manifestHash.AsSpan()), ManifestRoot = inline ? ByteString.CopyFrom(root) : ByteString.Empty,
                VersionMac = ByteString.CopyFrom(seal.Mac), AuthorSig = ByteString.CopyFrom(seal.Signature), AuthorAccountId = Id(author), CreatedUnixSeconds = 1_800_000_000 + Seq,
            };
        }

        public void Move(Guid id, Guid parent, string name)
        {
            var key = _keys[id];
            using var folder = KeyOf(parent).DeriveFolderKeys();
            var n = _nodes[id];
            n.ParentId = Id(parent);
            n.EncName = ByteString.CopyFrom(folder.SealName(id, parent, name));
            n.NameIndex = ByteString.CopyFrom(folder.NameIndex(name));
            n.WrappedKey = ByteString.CopyFrom(KeyOf(parent).WrapChild(key));
            Journal(id);
        }

        public void Touch(Guid id) => Journal(id);

        public void Delete(Guid id)
        {
            var at = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            foreach (var n in Subtree(id, live: true))
            {
                _nodes[n].DeletedUnixSeconds = at;
                _trashedBy[n] = id;
            }

            Journal(id); // only the top node moves in the journal
        }

        public void Undelete(Guid id)
        {
            foreach (var n in Subtree(id, live: false).Where(n => _trashedBy.GetValueOrDefault(n) == id))
            {
                _nodes[n].DeletedUnixSeconds = 0;
                _trashedBy.Remove(n);
                Journal(n); // the subtree too, parents first
            }
        }

        private List<Guid> Subtree(Guid id, bool live)
        {
            var result = new List<Guid> { id };
            for (var i = 0; i < result.Count; i++)
            {
                result.AddRange(_nodes.Values.Where(n => n.ParentId.Length == 16 && new Guid(n.ParentId.Span, bigEndian: true) == result[i]
                    && (!live || n.DeletedUnixSeconds == 0)).Select(n => new Guid(n.NodeId.Span, bigEndian: true)));
            }

            return result;
        }

        private static ByteString Id(Guid id) => ByteString.CopyFrom(id.ToByteArray(bigEndian: true));

        public Task<GetSnapshotResponse> GetSnapshotAsync(GetSnapshotRequest request, CancellationToken cancellationToken)
        {
            if (request.PageToken.Length == 0)
            {
                _snapshots++;
            }

            SnapshotPages++;
            var live = _nodes.Values.Where(n => n.DeletedUnixSeconds == 0).OrderBy(n => new Guid(n.NodeId.Span, bigEndian: true)).ToList();
            var skip = request.PageToken.Length == 0 ? 0 : int.Parse(request.PageToken, System.Globalization.CultureInfo.InvariantCulture);
            var page = live.Skip(skip).Take((int)request.PageSize).ToList();
            var response = new GetSnapshotResponse();
            response.Nodes.AddRange(page.Select(n => n.Clone()));
            if (skip + page.Count < live.Count)
            {
                response.NextPageToken = (skip + page.Count).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            else
            {
                response.Cursor = "c" + Seq;
            }

            return Task.FromResult(response);
        }

        public Task<ListChangesResponse> ListChangesAsync(ListChangesRequest request, CancellationToken cancellationToken)
        {
            if (ResetNext || RewindNext)
            {
                var rewound = RewindNext;
                ResetNext = RewindNext = false;
                return Task.FromResult(new ListChangesResponse { ResetRequired = true, Rewound = rewound });
            }

            var after = (ulong)long.Parse(request.Cursor[1..], System.Globalization.CultureInfo.InvariantCulture);
            var changed = _nodes.Values.Where(n => n.Seq > after).OrderBy(n => n.Seq).ToList();
            var page = changed.Take((int)request.Limit).ToList();
            var response = new ListChangesResponse { HasMore = page.Count < changed.Count, Cursor = "c" + (page.Count > 0 ? page[^1].Seq : after) };
            response.Changes.AddRange(page.Select(n => n.Clone()));
            return Task.FromResult(response);
        }

        public Task<GetManifestResponse> GetManifestAsync(GetManifestRequest request, CancellationToken cancellationToken)
        {
            ManifestFetches++;
            return Task.FromResult(new GetManifestResponse { ManifestRoot = ByteString.CopyFrom(_manifests[new Guid(request.VersionId.Span, bigEndian: true)]) });
        }

        public Task<CommitResponse> CommitAsync(CommitRequest request, CancellationToken cancellationToken) => throw new NotSupportedException("Not used here.");

        public async IAsyncEnumerable<ChangeSignal> WatchChangesAsync(WatchChangesRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            yield break;
        }
    }
}
