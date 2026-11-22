using DataSynx.Sync.Planning;
using DataSynx.Sync.State;
using Microsoft.Data.Sqlite;

namespace DataSynx.Sync.Tests;

/// <summary>Moving the merge base forward (F-5.4).</summary>
public sealed class MergeBaseTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dsx-merge-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _root = Guid.CreateVersion7();
    private readonly SyncStateDb _state;

    public MergeBaseTests() => _state = SyncStateDb.Open(Path.Combine(_dir, "state.db"), Guid.CreateVersion7());

    public void Dispose()
    {
        _state.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    [Fact]
    public void Reconcile_records_agreement_forgets_what_both_lost_and_leaves_disagreement_alone()
    {
        var folder = Guid.CreateVersion7();
        var file = Guid.CreateVersion7();
        var version = Guid.CreateVersion7();
        using (var tx = _state.Begin())
        {
            tx.UpsertRemote(new RemoteNode(folder, _root, NodeKind.Folder, "F", 1, 0, false, null, null, null, null, [], [], []));
            tx.UpsertRemote(new RemoteNode(file, folder, NodeKind.File, "a.txt", 2, 0, false, version, 1, [7], null, [], [], []));
            tx.UpsertLocal(new LocalEntry("F", LocalKind.Folder, [1], null, null, null, folder));
            tx.UpsertLocal(new LocalEntry("F/a.txt", LocalKind.File, [2], 1, 500, [7], file));
            tx.Commit();
        }

        MergeBase.Reconcile(_state, _root, file);
        var synced = _state.GetSynced(file)!;
        Assert.Equal((folder, "a.txt", version, 500L), (synced.ParentId!.Value, synced.Name, synced.VersionId!.Value, synced.ModifiedAt!.Value));

        // Disagreement (different content here) leaves the merge base as it was.
        using (var tx = _state.Begin())
        {
            tx.UpsertLocal(new LocalEntry("F/a.txt", LocalKind.File, [2], 2, 600, [8], file));
            tx.Commit();
        }

        MergeBase.Reconcile(_state, _root, file);
        Assert.Equal(500L, _state.GetSynced(file)!.ModifiedAt);

        // Gone from both: forgotten.
        using (var tx = _state.Begin())
        {
            tx.DeleteLocal("F/a.txt");
            tx.DeleteRemote(file);
            tx.Commit();
        }

        MergeBase.Reconcile(_state, _root, file);
        Assert.Null(_state.GetSynced(file));
    }

    [Fact]
    public void Apply_records_links_agreements_and_forgotten_nodes()
    {
        var kept = Guid.CreateVersion7();
        var gone = Guid.CreateVersion7();
        var linked = Guid.CreateVersion7();
        using (var tx = _state.Begin())
        {
            tx.UpsertLocal(new LocalEntry("new.txt", LocalKind.File, [3], 1, 1, [1], null));
            tx.UpsertSynced(new SyncedNode(gone, _root, NodeKind.File, "g", null, null, null, null, null));
            tx.Commit();
        }

        var agreed = new SyncedNode(kept, _root, NodeKind.Folder, "K", null, null, null, null, [4]);
        MergeBase.Apply(_state, new SyncPlan([new LocalLink("new.txt", linked), new LocalLink("vanished.txt", Guid.CreateVersion7())], [agreed], [gone], [], [], []));

        Assert.Equal(linked, _state.GetLocal("new.txt")!.NodeId);
        Assert.Null(_state.GetLocal("vanished.txt"));
        Assert.Equal("K", _state.GetSynced(kept)!.Name);
        Assert.Null(_state.GetSynced(gone));
    }
}
