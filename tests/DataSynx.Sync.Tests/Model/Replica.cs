using DataSynx.Core.Crypto;
using DataSynx.Sync.Local;
using DataSynx.Sync.Planning;
using DataSynx.Sync.State;
using Microsoft.Data.Sqlite;

namespace DataSynx.Sync.Tests.Model;

/// <summary>
/// One device in the model: a real sync root on disk with its state database, the real scanner, settler and planner, and
/// a small executor standing in for the transfer pipelines (F-5.5/F-5.6). Every local operation checks the disk still
/// holds what the plan expected before touching it, as the real pipelines must.
/// </summary>
internal sealed class Replica : IDisposable
{
    private readonly FakeServer _server;
    private readonly LocalScanner _scanner;
    private readonly FileSettler _settler;
    private readonly PlannerOptions _options;

    public Replica(string dir, string name, FakeServer server)
    {
        Name = name;
        Root = Path.Combine(dir, name, "root");
        Trash = Path.Combine(dir, name, "trash");
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Trash);
        _server = server;
        State = SyncStateDb.Open(Path.Combine(dir, name, "state.db"), Guid.CreateVersion7());
        _scanner = new LocalScanner(State, Root);
        _settler = new FileSettler(Root, new SettleOptions { Window = TimeSpan.Zero });
        _options = new PlannerOptions(name, new DateOnly(2026, 11, 22), Guid.CreateVersion7);
    }

    public string Name { get; }

    public string Root { get; }

    public string Trash { get; }

    public SyncStateDb State { get; }

    public List<string> Log { get; } = [];

    public void Dispose()
    {
        State.Dispose();
        SqliteConnection.ClearAllPools();
    }

    /// <summary>
    /// One sync round: scan and hash, fetch, plan, local operations, plan again, commit. <paramref name="between"/> runs
    /// between the local operations and the commit (a user acting mid-round). Returns whether anything was planned.
    /// </summary>
    public async Task<bool> SyncAsync(Action? between = null)
    {
        await ScanAsync();
        Fetch();
        var plan = Plan();
        MergeBase.Apply(State, plan);
        plan = Plan(); // with links applied, so the operations' expectations hold
        var busy = !plan.IsQuiet;
        foreach (var op in plan.Local)
        {
            Execute(op);
        }

        between?.Invoke();
        await ScanAsync();
        plan = Plan();
        MergeBase.Apply(State, plan);
        plan = Plan();
        if (plan.Remote.Count > 0)
        {
            busy = true;
            Commit(plan.Remote);
        }

        await ScanAsync();
        Fetch();
        MergeBase.Apply(State, Plan());
        return busy;
    }

    public SyncPlan Plan() => SyncPlanner.Plan(State.Snapshot(_server.RootId), _options);

    private async Task ScanAsync()
    {
        _scanner.ScanAll();
        foreach (var path in Files(string.Empty))
        {
            if (State.GetLocal(path) is { Kind: LocalKind.File, ContentHash: null })
            {
                var settled = await _settler.SettleAsync(path);
                if (settled.Outcome == SettleOutcome.Settled)
                {
                    FileSettler.Record(State, settled);
                }
            }
        }
    }

    private IEnumerable<string> Files(string folder)
    {
        foreach (var e in State.LocalChildren(folder))
        {
            if (e.Kind == LocalKind.File)
            {
                yield return e.Path;
            }
            else if (e.Kind == LocalKind.Folder)
            {
                foreach (var f in Files(e.Path))
                {
                    yield return f;
                }
            }
        }
    }

    private void Fetch()
    {
        using var tx = State.Begin();
        tx.ClearRemote();
        foreach (var node in _server.Live())
        {
            tx.UpsertRemote(node);
        }

        tx.SetCursor(_server.Head.ToString(System.Globalization.CultureInfo.InvariantCulture));
        tx.Commit();
    }

    // ---- local operations ----

    private string Os(string path) => LocalNames.ToOsPath(Root, path);

    /// <summary>Whether the disk still holds exactly what the plan saw at <paramref name="path"/>.</summary>
    private bool Matches(string path, LocalEntry expected)
    {
        var os = Os(path);
        if (expected.Kind == LocalKind.Folder)
        {
            return Directory.Exists(os) && !File.Exists(os) && (FileIdentity.Of(os) ?? []).AsSpan().SequenceEqual(expected.FileId ?? []);
        }

        var info = new FileInfo(os);
        return info.Exists && info.Length == expected.Size && LocalScanner.UnixMillis(info.LastWriteTimeUtc) == expected.ModifiedAt
            && (FileIdentity.Of(os) ?? []).AsSpan().SequenceEqual(expected.FileId ?? []);
    }

    private void Execute(LocalOp op)
    {
        switch (op)
        {
            case MoveLocal m:
                if (!Matches(m.From, m.Expected) || Exists(m.To))
                {
                    Skip(op);
                    return;
                }

                if (m.Expected.Kind == LocalKind.Folder)
                {
                    Directory.Move(Os(m.From), Os(m.To));
                }
                else
                {
                    File.Move(Os(m.From), Os(m.To));
                }

                Relocate(m.From, m.To, m.Node);
                MergeBase.Reconcile(State, _server.RootId, m.Node);
                break;

            case MakeLocalFolder f:
                if (Exists(f.Path) || !ParentExists(f.Path))
                {
                    Skip(op);
                    return;
                }

                Directory.CreateDirectory(Os(f.Path));
                _scanner.Scan(f.Path);
                Link(f.Path, f.Node, null);
                MergeBase.Reconcile(State, _server.RootId, f.Node);
                break;

            case DownloadFile d:
                if ((d.Replaces is null ? Exists(d.Path) : !Matches(d.Path, d.Replaces)) || !ParentExists(d.Path))
                {
                    Skip(op);
                    return;
                }

                var temp = Os(LocalNames.Child(ParentOf(d.Path), ".dsx-download-" + Guid.NewGuid().ToString("N")));
                var content = _server.Content(d.VersionId);
                Assert.Equal(d.ContentHash, Blake3Hashing.Hash(content).AsSpan().ToArray());
                File.WriteAllBytes(temp, content);
                File.Move(temp, Os(d.Path), overwrite: true);
                _scanner.Scan(d.Path);
                Link(d.Path, d.Node, d.ContentHash);
                MergeBase.Reconcile(State, _server.RootId, d.Node);
                break;

            case TrashLocal t:
                if (!Matches(t.Path, t.Expected))
                {
                    Skip(op);
                    return;
                }

                var node = State.GetLocal(t.Path)?.NodeId;
                var into = Path.Combine(Trash, Guid.NewGuid().ToString("N"));
                if (t.Expected.Kind == LocalKind.Folder)
                {
                    Directory.Move(Os(t.Path), into);
                }
                else
                {
                    File.Move(Os(t.Path), into);
                }

                using (var tx = State.Begin())
                {
                    tx.DeleteLocal(t.Path, withDescendants: true);
                    tx.Commit();
                }

                if (node is { } n)
                {
                    MergeBase.Reconcile(State, _server.RootId, n);
                }

                break;
        }
    }

    private void Skip(LocalOp op) => Log.Add($"{Name}: skipped {op}");

    private bool Exists(string path) => File.Exists(Os(path)) || Directory.Exists(Os(path));

    private static string ParentOf(string path) => path.LastIndexOf('/') is var i and >= 0 ? path[..i] : string.Empty;

    private bool ParentExists(string path) => Directory.Exists(Os(ParentOf(path)));

    private void Link(string path, Guid node, byte[]? hash)
    {
        using var tx = State.Begin();
        if (State.GetLocal(path) is { } e)
        {
            tx.UpsertLocal(e with { NodeId = node, ContentHash = hash ?? e.ContentHash });
        }

        tx.Commit();
    }

    /// <summary>Moves a Local entry and everything below it to a new path (what the executor did itself).</summary>
    private void Relocate(string from, string to, Guid node)
    {
        var moved = new List<LocalEntry>();
        Collect(from, moved);
        using var tx = State.Begin();
        tx.DeleteLocal(from, withDescendants: true);
        foreach (var e in moved)
        {
            var path = to + e.Path[from.Length..];
            tx.UpsertLocal(e with { Path = path, NodeId = e.Path == from ? node : e.NodeId });
        }

        tx.Commit();

        void Collect(string path, List<LocalEntry> into)
        {
            if (State.GetLocal(path) is { } e)
            {
                into.Add(e);
                foreach (var child in State.LocalChildren(path))
                {
                    Collect(child.Path, into);
                }
            }
        }
    }

    // ---- remote operations ----

    private void Commit(IReadOnlyList<RemoteOp> plan)
    {
        var ops = new List<FakeServer.Op>();
        foreach (var op in plan)
        {
            byte[]? content = null;
            if (op is CreateRemoteFile { LocalPath: var p1, ContentHash: var h1 })
            {
                content = Upload(p1, h1);
            }
            else if (op is UpdateRemoteFile { LocalPath: var p2, ContentHash: var h2 })
            {
                content = Upload(p2, h2);
            }

            if (op is CreateRemoteFile or UpdateRemoteFile && content is null)
            {
                Log.Add($"{Name}: upload source changed, commit abandoned");
                return;
            }

            ops.Add(new FakeServer.Op(op, content));
        }

        var (touched, conflict) = _server.Commit(ops);
        if (touched is null)
        {
            Log.Add($"{Name}: commit conflicted: {conflict}");
            return;
        }

        using (var tx = State.Begin())
        {
            foreach (var node in touched)
            {
                tx.UpsertRemote(node);
            }

            tx.Commit();
        }

        foreach (var node in touched)
        {
            MergeBase.Reconcile(State, _server.RootId, node.NodeId);
        }
    }

    private byte[]? Upload(string path, byte[] hash)
    {
        try
        {
            var data = File.ReadAllBytes(Os(path));
            return Blake3Hashing.Hash(data).AsSpan().SequenceEqual(hash) ? data : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>The sync root as paths: folders map to null, files to their content.</summary>
    public SortedDictionary<string, string?> Tree()
    {
        var tree = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        foreach (var e in new DirectoryInfo(Root).EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
        {
            var path = Path.GetRelativePath(Root, e.FullName).Replace(Path.DirectorySeparatorChar, '/');
            tree[path] = e is FileInfo f ? File.ReadAllText(f.FullName) : null;
        }

        return tree;
    }
}
