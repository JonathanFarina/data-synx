using DataSynx.Sync.Local;
using DataSynx.Sync.Planning;
using DataSynx.Sync.State;
using Microsoft.Data.Sqlite;

namespace DataSynx.Sync.Tests;

/// <summary>Conflicts and safety rails (F-5.9): the conflict log, the local trash, the mass-delete guard and a missing root.</summary>
public sealed class SafetyRailsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dsx-safety-" + Guid.NewGuid().ToString("N"));

    public SafetyRailsTests() => Directory.CreateDirectory(Root);

    private string Root => Path.Combine(_dir, "root");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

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

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    // ---- conflict log ----

    [Fact]
    public void Conflicts_are_recorded_once_listed_newest_first_and_can_be_seen_and_dismissed()
    {
        using var state = SyncStateDb.Open(Path.Combine(_dir, "state.db"), Guid.CreateVersion7());
        var first = new PlannedConflict(ConflictKind.Content, "Report.docx", "Report (Mac conflicted copy 2026-11-22).docx", Guid.CreateVersion7());
        var second = new PlannedConflict(ConflictKind.Name, "notes.txt", "notes (Mac conflicted copy 2026-11-22).txt", Guid.CreateVersion7());
        var t0 = new DateTimeOffset(2026, 11, 22, 10, 0, 0, TimeSpan.Zero);
        using (var tx = state.Begin())
        {
            tx.RecordConflict(first, t0);
            tx.RecordConflict(second, t0.AddMinutes(1));
            tx.RecordConflict(first, t0.AddMinutes(2)); // the same copy again: no second row
            tx.Commit();
        }

        var conflicts = state.Conflicts();
        Assert.Equal(["notes.txt", "Report.docx"], conflicts.Select(c => c.Path));
        Assert.Equal((ConflictKind.Name, second.CopyPath, second.CopyNode, false), (conflicts[0].Kind, conflicts[0].CopyPath, conflicts[0].CopyNode, conflicts[0].Seen));
        Assert.Equal(t0, conflicts[1].DetectedAt);

        using (var tx = state.Begin())
        {
            tx.MarkConflictSeen(conflicts[1].Id);
            tx.ForgetConflict(conflicts[0].Id);
            tx.Commit();
        }

        var left = Assert.Single(state.Conflicts());
        Assert.True(left.Seen);
        Assert.Equal("Report.docx", left.Path);
    }

    [Fact]
    public void A_version_1_state_database_is_upgraded_with_the_conflict_log()
    {
        var path = Path.Combine(_dir, "old.db");
        var account = Guid.CreateVersion7();
        using (SyncStateDb.Open(path, account))
        {
        }

        using (var c = new SqliteConnection($"Data Source={path};Pooling=false"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "DROP TABLE conflicts; DROP TABLE excluded; DROP TABLE identity_pins; ALTER TABLE remote DROP COLUMN mount_share_id; PRAGMA user_version = 1;"; // as a version-1 database was
            cmd.ExecuteNonQuery();
        }

        using var state = SyncStateDb.Open(path, account);
        Assert.Empty(state.Conflicts());
        using var tx = state.Begin();
        tx.RecordConflict(new PlannedConflict(ConflictKind.Content, "a", "b", Guid.CreateVersion7()), DateTimeOffset.UnixEpoch);
        tx.Commit();
        Assert.Single(state.Conflicts());
    }

    [Fact]
    public void The_planner_reports_the_conflicts_it_resolves_and_they_are_recorded_when_the_move_is_done()
    {
        var root = Guid.CreateVersion7();
        var file = Guid.CreateVersion7();
        var version = Guid.CreateVersion7();
        RemoteNode[] remote =
        [
            new(root, null, NodeKind.Folder, null, 0, 0, false, null, null, null, null, [], [], []),
            new(file, root, NodeKind.File, "a.txt", 5, 0, false, Guid.CreateVersion7(), 1, [3], null, [], [], []), // edited there
            new(Guid.CreateVersion7(), root, NodeKind.File, "B.txt", 6, 0, false, Guid.CreateVersion7(), 1, [4], null, [], [], []), // new there
        ];
        SyncedNode[] synced = [new(file, root, NodeKind.File, "a.txt", version, 1, [1], 1000, [7])];
        LocalEntry[] local =
        [
            new("a.txt", LocalKind.File, [7], 2, 2000, [2], file),   // edited here
            new("b.txt", LocalKind.File, [8], 2, 2000, [5], null),   // new here, same name case-insensitively
        ];
        var plan = SyncPlanner.Plan(new SyncSnapshot(root, remote, synced, local), new PlannerOptions("Mac", new DateOnly(2026, 11, 22), Guid.CreateVersion7));

        Assert.Equal(2, plan.Conflicts.Count);
        var content = Assert.Single(plan.Conflicts, c => c.Kind == ConflictKind.Content);
        Assert.Equal(("a.txt", "a (Mac conflicted copy 2026-11-22).txt"), (content.Path, content.CopyPath));
        var name = Assert.Single(plan.Conflicts, c => c.Kind == ConflictKind.Name);
        Assert.Equal(("b.txt", "b (Mac conflicted copy 2026-11-22).txt"), (name.Path, name.CopyPath));

        // Recorded only by the move that puts the copy in place.
        using var state = SyncStateDb.Open(Path.Combine(_dir, "plan.db"), Guid.CreateVersion7());
        var moves = plan.Local.OfType<MoveLocal>().ToList();
        Assert.False(MergeBase.RecordConflict(state, plan, moves.First(m => m.To.StartsWith(SyncPlanner.TempPrefix, StringComparison.Ordinal)), DateTimeOffset.UnixEpoch));
        Assert.Empty(state.Conflicts());
        foreach (var move in moves.Where(m => !m.To.StartsWith(SyncPlanner.TempPrefix, StringComparison.Ordinal)))
        {
            Assert.True(MergeBase.RecordConflict(state, plan, move, DateTimeOffset.UnixEpoch));
        }

        Assert.Equal(2, state.Conflicts().Count);
    }

    // ---- local trash ----

    [Fact]
    public void Removed_files_and_folders_go_to_the_local_trash_and_can_come_back()
    {
        var clock = new Clock(new DateTimeOffset(2026, 11, 22, 9, 0, 0, TimeSpan.Zero));
        var trash = new LocalTrash(Root, clock);
        Directory.CreateDirectory(Path.Combine(Root, "Docs", "Old"));
        File.WriteAllText(Path.Combine(Root, "Docs", "Old", "x.txt"), "x");
        File.WriteAllText(Path.Combine(Root, "Docs", "a.txt"), "a");

        var file = trash.Trash(Path.Combine(Root, "Docs", "a.txt"), "Docs/a.txt");
        clock.Now = clock.Now.AddMinutes(1);
        var folder = trash.Trash(Path.Combine(Root, "Docs", "Old"), "Docs/Old");

        Assert.False(File.Exists(Path.Combine(Root, "Docs", "a.txt")));
        Assert.False(Directory.Exists(Path.Combine(Root, "Docs", "Old")));
        Assert.Equal([folder, file], trash.List());
        Assert.True(folder.IsFolder);
        Assert.False(file.IsFolder);

        // The scanner never sees the trash.
        using var state = SyncStateDb.Open(Path.Combine(_dir, "trash.db"), Guid.CreateVersion7());
        new LocalScanner(state, Root).ScanAll(Ct);
        Assert.Null(state.GetLocal(LocalTrash.FolderName));

        // Back where it was; not over something new.
        Assert.True(trash.Restore(folder.Id));
        Assert.Equal("x", File.ReadAllText(Path.Combine(Root, "Docs", "Old", "x.txt")));
        File.WriteAllText(Path.Combine(Root, "Docs", "a.txt"), "new");
        Assert.False(trash.Restore(file.Id));
        Assert.Equal("new", File.ReadAllText(Path.Combine(Root, "Docs", "a.txt")));
        Assert.False(trash.Restore("no-such-item"));
        Assert.Equal([file], trash.List());
    }

    [Fact]
    public void The_local_trash_keeps_things_for_seven_days()
    {
        var clock = new Clock(new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero));
        var trash = new LocalTrash(Root, clock);
        File.WriteAllText(Path.Combine(Root, "old.txt"), "o");
        trash.Trash(Path.Combine(Root, "old.txt"), "old.txt");
        clock.Now = clock.Now.AddDays(2);
        File.WriteAllText(Path.Combine(Root, "ro.txt"), "r");
        File.SetAttributes(Path.Combine(Root, "ro.txt"), FileAttributes.ReadOnly);
        trash.Trash(Path.Combine(Root, "ro.txt"), "ro.txt");

        clock.Now = new DateTimeOffset(2026, 11, 8, 11, 59, 0, TimeSpan.Zero);
        Assert.Equal(0, trash.Purge()); // not quite seven days
        clock.Now = new DateTimeOffset(2026, 11, 8, 12, 0, 1, TimeSpan.Zero);
        Assert.Equal(1, trash.Purge());
        Assert.Equal(["ro.txt"], trash.List().Select(i => i.OriginalPath));
        clock.Now = clock.Now.AddDays(3);
        Assert.Equal(1, trash.Purge()); // read-only doesn't stop it
        Assert.Empty(trash.List());
    }

    // ---- mass-delete guard ----

    private static (SyncSnapshot Snapshot, List<Guid> Folders, List<Guid> Files) Namespace(int folders, int filesPerFolder)
    {
        var root = Guid.CreateVersion7();
        var remote = new List<RemoteNode> { new(root, null, NodeKind.Folder, null, 0, 0, false, null, null, null, null, [], [], []) };
        var folderIds = new List<Guid>();
        var fileIds = new List<Guid>();
        for (var f = 0; f < folders; f++)
        {
            var folder = Guid.CreateVersion7();
            folderIds.Add(folder);
            remote.Add(new RemoteNode(folder, root, NodeKind.Folder, $"F{f}", 1, 0, false, null, null, null, null, [], [], []));
            for (var i = 0; i < filesPerFolder; i++)
            {
                var file = Guid.CreateVersion7();
                fileIds.Add(file);
                remote.Add(new RemoteNode(file, folder, NodeKind.File, $"{i}.txt", 1, 0, false, Guid.CreateVersion7(), 1, [1], null, [], [], []));
            }
        }

        remote.Add(new RemoteNode(Guid.CreateVersion7(), root, NodeKind.File, "gone.txt", 1, 0, true, Guid.CreateVersion7(), 1, [1], null, [], [], [])); // in trash: not counted
        return (new SyncSnapshot(root, remote, [], []), folderIds, fileIds);
    }

    private static SyncPlan Deleting(IEnumerable<Guid> nodes) => new([], [], [], [], [.. nodes.Select(n => (RemoteOp)new DeleteRemote(n, 1))], []);

    [Fact]
    public void Deleting_more_than_a_thousand_files_needs_confirmation()
    {
        var (snapshot, folders, _) = Namespace(folders: 20, filesPerFolder: 100); // 2,000 files
        var countOnly = new MassDeleteOptions { MaxFraction = 1.0 }; // the share rule out of the way
        var verdict = MassDeleteGuard.Check(Deleting(folders.Take(10)), snapshot, countOnly);
        Assert.Equal((1000L, 2000L, false), (verdict.Files, verdict.Total, verdict.NeedsConfirmation)); // exactly 1,000: allowed
        verdict = MassDeleteGuard.Check(Deleting([.. folders.Take(10), folders[10]]), snapshot, countOnly);
        Assert.Equal((1100L, true), (verdict.Files, verdict.NeedsConfirmation)); // 1,100 files
        Assert.True(MassDeleteGuard.Check(Deleting(folders.Take(10)), snapshot).NeedsConfirmation); // with the defaults, 50% trips the share rule too
    }

    [Fact]
    public void Deleting_more_than_a_quarter_of_the_namespace_needs_confirmation_from_fifty_files_up()
    {
        var (snapshot, folders, files) = Namespace(folders: 4, filesPerFolder: 50); // 200 files
        Assert.False(MassDeleteGuard.Check(Deleting(folders.Take(1)), snapshot).NeedsConfirmation);              // 50 = 25%
        Assert.True(MassDeleteGuard.Check(Deleting([.. folders.Take(1), files[^1]]), snapshot).NeedsConfirmation); // 51 > 25%

        var (small, smallFolders, smallFiles) = Namespace(folders: 1, filesPerFolder: 4);
        var verdict = MassDeleteGuard.Check(Deleting(smallFolders), small);
        Assert.Equal((4L, false), (verdict.Files, verdict.NeedsConfirmation)); // all of a tiny namespace: not a mass delete
        Assert.Equal(1L, MassDeleteGuard.Check(Deleting([smallFiles[0], smallFiles[0]]), small).Files); // counted once
        Assert.False(MassDeleteGuard.Check(new SyncPlan([], [], [], [], [], []), snapshot).NeedsConfirmation);
    }

    [Fact]
    public void Deletes_carried_recently_count_towards_the_limits()
    {
        var (snapshot, _, files) = Namespace(folders: 2, filesPerFolder: 50); // 100 files left after 45 recent deletes
        Assert.False(MassDeleteGuard.Check(Deleting(files.Take(10)), snapshot).NeedsConfirmation); // 10 of 100 on its own
        var verdict = MassDeleteGuard.Check(Deleting(files.Take(10)), snapshot, recentlyDeleted: 45);
        Assert.Equal((55L, 145L, true), (verdict.Files, verdict.Total, verdict.NeedsConfirmation)); // 55 of 145 > 25%, from 50 up
        Assert.False(MassDeleteGuard.Check(Deleting(files.Take(10)), snapshot, recentlyDeleted: 30).NeedsConfirmation); // 40: under 50
        Assert.False(MassDeleteGuard.Check(new SyncPlan([], [], [], [], [], []), snapshot, recentlyDeleted: 900).NeedsConfirmation); // nothing to delete now
    }

    // ---- missing root ----

    [Fact]
    public void A_missing_sync_folder_stops_the_scan_instead_of_deleting_everything()
    {
        File.WriteAllText(Path.Combine(Root, "a.txt"), "a");
        using var state = SyncStateDb.Open(Path.Combine(_dir, "root.db"), Guid.CreateVersion7());
        var scanner = new LocalScanner(state, Root);
        scanner.ScanAll(Ct);
        Directory.Delete(Root, recursive: true); // unmounted, say

        Assert.Throws<SyncRootMissingException>(() => scanner.ScanAll(Ct));
        Assert.Throws<SyncRootMissingException>(() => scanner.Scan("a.txt", Ct));
        Assert.NotNull(state.GetLocal("a.txt")); // nothing recorded as gone
    }
}
