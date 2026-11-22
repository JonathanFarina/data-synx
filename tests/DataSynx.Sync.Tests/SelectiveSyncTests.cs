using DataSynx.Sync.Planning;
using DataSynx.Sync.State;
using Microsoft.Data.Sqlite;

namespace DataSynx.Sync.Tests;

/// <summary>Selective sync (F-5.11): excluded folders stay on the server but aren't kept on this device.</summary>
public sealed class SelectiveSyncTests : IDisposable
{
    private static readonly byte[] H1 = [1], H2 = [2];
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dsx-selective-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _root = Guid.CreateVersion7();
    private readonly List<RemoteNode> _remote = [];
    private readonly List<SyncedNode> _synced = [];
    private readonly List<LocalEntry> _local = [];
    private readonly HashSet<Guid> _excluded = [];
    private byte _ino = 10;

    public SelectiveSyncTests() => _remote.Add(new RemoteNode(_root, null, NodeKind.Folder, null, 0, 0, false, null, null, null, null, [], [], []));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    /// <summary>A node in all three trees.</summary>
    private Guid Both(string path, Guid parent, NodeKind kind = NodeKind.File, byte[]? hash = null)
    {
        var id = Guid.CreateVersion7();
        var name = path[(path.LastIndexOf('/') + 1)..];
        var v = kind == NodeKind.File ? Guid.CreateVersion7() : (Guid?)null;
        hash ??= kind == NodeKind.File ? H1 : null;
        var ino = new[] { _ino++ };
        _remote.Add(new RemoteNode(id, parent, kind, name, 4, 0, false, v, hash is null ? null : 1, hash, null, [], [], []));
        _synced.Add(new SyncedNode(id, parent, kind, name, v, hash is null ? null : 1, hash, kind == NodeKind.File ? 1000 : null, ino));
        _local.Add(new LocalEntry(path, kind == NodeKind.File ? LocalKind.File : LocalKind.Folder, ino, hash is null ? null : 1, kind == NodeKind.File ? 1000 : null, hash, id));
        return id;
    }

    private static string Show(SyncPlan plan) => string.Join("; ", plan.Local.Select(o => o.ToString()).Concat(plan.Remote.Select(o => o.ToString())));

    private SyncPlan Plan() => SyncPlanner.Plan(new SyncSnapshot(_root, _remote, _synced, _local) { Excluded = _excluded }, new PlannerOptions("Mac", new DateOnly(2026, 11, 22), Guid.CreateVersion7));

    [Fact]
    public void Excluding_a_clean_folder_removes_it_here_to_the_trash_and_never_deletes_it_there()
    {
        var photos = Both("Photos", _root, NodeKind.Folder);
        var trip = Both("Photos/Trip", photos, NodeKind.Folder);
        var a = Both("Photos/Trip/a.jpg", trip);
        var keep = Both("keep.txt", _root);
        _excluded.Add(photos);

        var plan = Plan();

        Assert.Equal("Photos", Assert.IsType<TrashLocal>(Assert.Single(plan.Local)).Path); // top-most only
        Assert.Empty(plan.Remote);
        Assert.Equal(new[] { photos, trip, a }.Order(), plan.Forgotten.Order());
        Assert.DoesNotContain(keep, plan.Forgotten);
    }

    [Fact]
    public void Unsynced_changes_in_an_excluded_folder_go_up_first_and_only_clean_things_are_removed()
    {
        var docs = Both("Docs", _root, NodeKind.Folder);
        var edited = Both("Docs/edited.txt", docs);
        var clean = Both("Docs/clean.txt", docs);
        var e = _local.Single(x => x.Path == "Docs/edited.txt");
        _local[_local.IndexOf(e)] = e with { Size = 2, ModifiedAt = 2000, ContentHash = H2 };
        _local.Add(new LocalEntry("Docs/new.txt", LocalKind.File, [99], 3, 3000, H2, null));
        _excluded.Add(docs);

        var plan = Plan();

        Assert.Contains(plan.Remote, op => op is UpdateRemoteFile u && u.Node == edited);
        Assert.Contains(plan.Remote, op => op is CreateRemoteFile c && c.Name == "new.txt");
        Assert.Equal("Docs/clean.txt", Assert.IsType<TrashLocal>(Assert.Single(plan.Local)).Path); // the folder stays for now
        Assert.Equal([clean], plan.Forgotten);
        Assert.DoesNotContain(plan.Remote, op => op is DeleteRemote);
        _ = docs;
    }

    [Fact]
    public void An_excluded_folder_not_here_ignores_whatever_happens_to_it_there()
    {
        var music = Guid.CreateVersion7();
        _remote.Add(new RemoteNode(music, _root, NodeKind.Folder, "Music", 4, 0, false, null, null, null, null, [], [], []));
        _remote.Add(new RemoteNode(Guid.CreateVersion7(), music, NodeKind.File, "new.mp3", 4, 0, false, Guid.CreateVersion7(), 1, H1, null, [], [], []));
        _excluded.Add(music);

        var plan = Plan();
        Assert.True(plan.IsQuiet, Show(plan));

        // Renamed there: still nothing here.
        _remote[1] = _remote[1] with { Name = "Tunes", Seq = 5 };
        plan = Plan();
        Assert.True(plan.IsQuiet, Show(plan));

        // Included again: downloaded like anything new.
        _excluded.Clear();
        var included = Plan();
        Assert.Contains(included.Local, op => op is MakeLocalFolder m && m.Path == "Tunes");
        Assert.Contains(included.Local, op => op is DownloadFile d && d.Path == "Tunes/new.mp3");
    }

    [Fact]
    public void Something_new_here_with_an_excluded_folders_name_is_renamed_not_merged()
    {
        var music = Guid.CreateVersion7();
        _remote.Add(new RemoteNode(music, _root, NodeKind.Folder, "Music", 4, 0, false, null, null, null, null, [], [], []));
        _excluded.Add(music);
        _local.Add(new LocalEntry("Music", LocalKind.Folder, [50], null, null, null, null));

        var plan = Plan();

        var create = Assert.IsType<CreateRemoteFolder>(Assert.Single(plan.Remote));
        Assert.Equal("Music (Mac conflicted copy 2026-11-22)", create.Name);
        Assert.Equal(create.Name, plan.Local.OfType<MoveLocal>().Last().To);
    }

    [Fact]
    public void Exclusions_are_kept_in_the_state_database_and_carried_in_snapshots()
    {
        Directory.CreateDirectory(_dir);
        using var state = SyncStateDb.Open(Path.Combine(_dir, "state.db"), Guid.CreateVersion7());
        var a = Guid.CreateVersion7();
        var b = Guid.CreateVersion7();
        using (var tx = state.Begin())
        {
            tx.Exclude(a);
            tx.Exclude(b);
            tx.Exclude(a); // twice is fine
            tx.Commit();
        }

        Assert.Equal(new[] { a, b }.Order(), state.Excluded().Order());
        using (var tx = state.Begin())
        {
            tx.Include(b);
            tx.Commit();
        }

        Assert.Equal([a], state.Snapshot(_root).Excluded);
    }
}
