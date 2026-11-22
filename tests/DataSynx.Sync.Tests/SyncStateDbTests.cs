using DataSynx.Sync.State;
using Microsoft.Data.Sqlite;

namespace DataSynx.Sync.Tests;

/// <summary>The agent's local state database (F-5.1).</summary>
public sealed class SyncStateDbTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dsx-state-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _account = Guid.CreateVersion7();

    private string DbPath => Path.Combine(_dir, "state.db");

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

    private static RemoteNode Remote(Guid id, Guid? parent, string? name, NodeKind kind = NodeKind.File, bool deleted = false, long seq = 1) =>
        new(id, parent, kind, name, seq, 0, deleted, kind == NodeKind.File ? Guid.CreateVersion7() : null, kind == NodeKind.File ? 10 : null, null, null, [1, 2], [3, 4], [5, 6]);

    [Fact]
    public void State_and_cursor_survive_reopening()
    {
        var root = Guid.CreateVersion7();
        var file = Guid.CreateVersion7();
        using (var db = SyncStateDb.Open(DbPath, _account))
        {
            Assert.Null(db.Cursor);
            using var tx = db.Begin();
            tx.UpsertRemote(Remote(root, null, null, NodeKind.Folder));
            tx.UpsertRemote(Remote(file, root, "Report.docx", seq: 7));
            tx.UpsertSynced(new SyncedNode(file, root, NodeKind.File, "Report.docx", Guid.CreateVersion7(), 10, [9], 1000, [1, 1]));
            tx.UpsertLocal(new LocalEntry("Report.docx", LocalKind.File, [1, 1], 10, 1000, [9], file));
            tx.SetCursor("c1.7");
            tx.Commit();
        }

        using (var db = SyncStateDb.Open(DbPath, _account))
        {
            Assert.Equal("c1.7", db.Cursor);
            Assert.Equal(_account, db.AccountId);
            var remote = db.GetRemote(file)!;
            Assert.Equal((root, "Report.docx", 7L, NodeKind.File), (remote.ParentId!.Value, remote.Name, remote.Seq, remote.Kind));
            Assert.Equal(new byte[] { 3, 4 }, remote.EncName);
            Assert.Equal("Report.docx", db.GetSynced(file)!.Name);
            Assert.Equal(file, db.GetLocal("Report.docx")!.NodeId);
            Assert.Equal(2, db.RemoteCount());
        }

        // It's in write-ahead-log mode with full syncs.
        using var check = new SqliteConnection($"Data Source={DbPath};Pooling=false");
        check.Open();
        using var cmd = check.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode";
        Assert.Equal("wal", cmd.ExecuteScalar());
    }

    [Fact]
    public void Only_one_agent_can_have_it_open_and_it_belongs_to_one_account()
    {
        using (SyncStateDb.Open(DbPath, _account))
        {
            Assert.Throws<SyncStateLockedException>(() => SyncStateDb.Open(DbPath, _account));
        }

        using (SyncStateDb.Open(DbPath, _account))
        {
        }

        Assert.Throws<SyncStateCorruptException>(() => SyncStateDb.Open(DbPath, Guid.CreateVersion7()));
    }

    [Fact]
    public void Damaged_or_newer_databases_are_refused()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(DbPath, "this is not a database, just text that happens to be long enough to fill a page header or two");
        Assert.Throws<SyncStateCorruptException>(() => SyncStateDb.Open(DbPath, _account));
        File.Delete(DbPath);

        using (SyncStateDb.Open(DbPath, _account))
        {
        }

        using (var c = new SqliteConnection($"Data Source={DbPath};Pooling=false"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "PRAGMA user_version = 99";
            cmd.ExecuteNonQuery();
        }

        var e = Assert.Throws<SyncStateCorruptException>(() => SyncStateDb.Open(DbPath, _account));
        Assert.Contains("newer", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_transaction_lands_whole_or_not_at_all_and_reads_inside_it_see_its_changes()
    {
        using var db = SyncStateDb.Open(DbPath, _account);
        var id = Guid.CreateVersion7();
        using (var tx = db.Begin())
        {
            tx.UpsertRemote(Remote(id, null, "a"));
            tx.SetCursor("c1.1");
            Assert.NotNull(db.GetRemote(id)); // visible inside
            Assert.Throws<InvalidOperationException>(() => db.Begin()); // one at a time
        }

        Assert.Null(db.GetRemote(id)); // disposed without committing: rolled back
        Assert.Null(db.Cursor);

        using (var tx = db.Begin())
        {
            tx.UpsertRemote(Remote(id, null, "a"));
            tx.Commit();
            Assert.Throws<ObjectDisposedException>(() => tx.UpsertRemote(Remote(id, null, "b")));
        }

        Assert.Equal("a", db.GetRemote(id)!.Name);
        using (var tx = db.Begin())
        {
            tx.ClearRemote();
            tx.Commit();
        }

        Assert.Equal(0, db.RemoteCount());
    }

    [Fact]
    public void Remote_children_are_found_case_insensitively_by_the_servers_name_folding()
    {
        using var db = SyncStateDb.Open(DbPath, _account);
        var folder = Guid.CreateVersion7();
        var report = Guid.CreateVersion7();
        var street = Guid.CreateVersion7();
        var gone = Guid.CreateVersion7();
        using (var tx = db.Begin())
        {
            tx.UpsertRemote(Remote(folder, null, null, NodeKind.Folder));
            tx.UpsertRemote(Remote(report, folder, "Report.DOCX"));
            tx.UpsertRemote(Remote(street, folder, "Straße"));
            tx.UpsertRemote(Remote(gone, folder, "Old.txt", deleted: true));
            tx.Commit();
        }

        Assert.Equal(report, db.RemoteChild(folder, "report.docx")!.NodeId);
        Assert.Equal(street, db.RemoteChild(folder, "STRASSE")!.NodeId); // full case folding: ß = ss
        Assert.Null(db.RemoteChild(folder, "old.txt")); // in trash: not a live child
        Assert.Equal(3, db.RemoteChildren(folder).Count);
        Assert.Null(db.RemoteChild(Guid.CreateVersion7(), "report.docx"));
    }

    [Fact]
    public void Local_entries_are_found_by_folder_file_identity_and_node_and_whole_subtrees_can_go()
    {
        using var db = SyncStateDb.Open(DbPath, _account);
        var node = Guid.CreateVersion7();
        using (var tx = db.Begin())
        {
            tx.UpsertLocal(new LocalEntry("", LocalKind.Folder, null, null, null, null, null));
            tx.UpsertLocal(new LocalEntry("a", LocalKind.Folder, [1], null, 1, null, null));
            tx.UpsertLocal(new LocalEntry("a/b", LocalKind.Folder, [2], null, 1, null, null));
            tx.UpsertLocal(new LocalEntry("a/b/c.txt", LocalKind.File, [3], 5, 1, null, node));
            tx.UpsertLocal(new LocalEntry("a/b/d/e.txt", LocalKind.File, [4], 5, 1, null, null));
            tx.UpsertLocal(new LocalEntry("a/b0", LocalKind.File, [5], 5, 1, null, null));      // shares a prefix, not a child
            tx.UpsertLocal(new LocalEntry("a/b.txt", LocalKind.File, [6], 5, 1, null, null));   // likewise
            tx.UpsertLocal(new LocalEntry("link", LocalKind.Unsupported, [7], null, 1, null, null));
            tx.Commit();
        }

        Assert.Null(db.GetLocal("")!.ParentPath);
        Assert.Equal("a/b", db.GetLocal("a/b/c.txt")!.ParentPath);
        Assert.Equal(["a", "link"], db.LocalChildren("").Select(e => e.Path));
        Assert.Equal(["a/b", "a/b.txt", "a/b0"], db.LocalChildren("a").Select(e => e.Path));
        Assert.Equal("a/b/c.txt", db.LocalByFileId([3])!.Path);
        Assert.Equal("a/b/c.txt", db.LocalByNode(node)!.Path);
        Assert.Equal(LocalKind.Unsupported, db.GetLocal("link")!.Kind);

        using (var tx = db.Begin())
        {
            tx.DeleteLocal("a/b", withDescendants: true);
            tx.Commit();
        }

        Assert.Null(db.GetLocal("a/b"));
        Assert.Null(db.GetLocal("a/b/c.txt"));
        Assert.Null(db.GetLocal("a/b/d/e.txt"));
        Assert.NotNull(db.GetLocal("a/b0"));
        Assert.NotNull(db.GetLocal("a/b.txt"));
        Assert.NotNull(db.GetLocal("a"));

        using (var tx = db.Begin())
        {
            tx.DeleteLocal("", withDescendants: true);
            tx.Commit();
        }

        Assert.Empty(db.LocalChildren(""));
        Assert.Null(db.GetLocal("a"));
    }

    [Fact]
    public void Watchers_mark_paths_dirty_until_a_scan_confirms_them()
    {
        using var db = SyncStateDb.Open(DbPath, _account);
        using (var tx = db.Begin())
        {
            tx.UpsertLocal(new LocalEntry("known.txt", LocalKind.File, [1], 5, 1, [7], null));
            tx.MarkDirty("known.txt");
            tx.MarkDirty("new/file.txt"); // not seen before: a placeholder until scanned
            tx.Commit();
        }

        Assert.Equal(["known.txt", "new/file.txt"], db.DirtyPaths());
        var known = db.GetLocal("known.txt")!;
        Assert.Equal((LocalKind.File, 5L, true), (known.Kind, known.Size!.Value, known.Dirty)); // what was known is kept
        Assert.Equal(("new", LocalKind.Unsupported), (db.GetLocal("new/file.txt")!.ParentPath, db.GetLocal("new/file.txt")!.Kind));

        using (var tx = db.Begin())
        {
            tx.ClearDirty("known.txt");
            tx.Commit();
        }

        Assert.Equal(["new/file.txt"], db.DirtyPaths());
    }
}
