using DataSynx.Sync.Planning;
using DataSynx.Sync.State;

namespace DataSynx.Sync.Tests;

/// <summary>The planner's decisions, case by case (F-5.4; the model test proves they add up).</summary>
public sealed class SyncPlannerTests
{
    private static readonly Guid Root = Guid.CreateVersion7();
    private static readonly byte[] H1 = [1], H2 = [2], H3 = [3];

    /// <summary>Builds the three trees.</summary>
    private sealed class Trees
    {
        private int _ino = 100;

        public List<RemoteNode> Remote { get; } = [new(Root, null, NodeKind.Folder, null, 0, 0, false, null, null, null, null, [], [], [])];

        public List<SyncedNode> Synced { get; } = [];

        public List<LocalEntry> Local { get; } = [];

        public List<Guid> Ids { get; } = [];

        /// <summary>A node all three trees agree on.</summary>
        public Guid Both(string path, NodeKind kind = NodeKind.File, byte[]? hash = null, long seq = 5)
        {
            var id = Guid.CreateVersion7();
            var (parent, name) = Split(path);
            var version = kind == NodeKind.File ? Guid.CreateVersion7() : (Guid?)null;
            hash ??= kind == NodeKind.File ? H1 : null;
            var ino = new byte[] { (byte)_ino++ };
            Remote.Add(new RemoteNode(id, parent, kind, name, seq, 0, false, version, hash is null ? null : 1, hash, null, [], [], []));
            Synced.Add(new SyncedNode(id, parent, kind, name, version, hash is null ? null : 1, hash, kind == NodeKind.File ? 1000 : null, ino));
            Local.Add(new LocalEntry(path, kind == NodeKind.File ? LocalKind.File : LocalKind.Folder, ino, hash is null ? null : 1, kind == NodeKind.File ? 1000 : null, hash, id));
            return id;
        }

        public Guid NodeOf(string path) => Local.Single(e => e.Path == path).NodeId!.Value;

        private (Guid Parent, string Name) Split(string path)
        {
            var i = path.LastIndexOf('/');
            return i < 0 ? (Root, path) : (NodeOf(path[..i]), path[(i + 1)..]);
        }

        public void LocalEdit(string path, byte[]? hash)
        {
            var e = Local.Single(x => x.Path == path);
            Local[Local.IndexOf(e)] = e with { Size = 2, ModifiedAt = 2000, ContentHash = hash };
        }

        public void LocalDelete(string path) => Local.RemoveAll(e => e.Path == path || e.Path.StartsWith(path + "/", StringComparison.Ordinal));

        public void LocalMove(string from, string to)
        {
            for (var i = 0; i < Local.Count; i++)
            {
                var e = Local[i];
                if (e.Path == from || e.Path.StartsWith(from + "/", StringComparison.Ordinal))
                {
                    Local[i] = e with { Path = to + e.Path[from.Length..] };
                }
            }
        }

        public void LocalNew(string path, byte[]? hash, LocalKind kind = LocalKind.File) =>
            Local.Add(new LocalEntry(path, kind, [(byte)_ino++], kind == LocalKind.File ? 3 : null, kind == LocalKind.File ? 3000 : null, hash, null));

        public void RemoteEdit(Guid id, byte[] hash) => Change(id, r => r with { VersionId = Guid.CreateVersion7(), ContentHash = hash, Seq = r.Seq + 1 });

        public void RemoteMove(Guid id, Guid parent, string name) => Change(id, r => r with { ParentId = parent, Name = name, Seq = r.Seq + 1 });

        public void RemoteDelete(Guid id)
        {
            var doomed = new HashSet<Guid> { id };
            foreach (var r in Remote.ToList())
            {
                if (r.ParentId is { } p && doomed.Contains(p))
                {
                    doomed.Add(r.NodeId);
                }
            }

            Remote.RemoveAll(r => doomed.Contains(r.NodeId));
        }

        public Guid RemoteNew(Guid parent, string name, NodeKind kind = NodeKind.File, byte[]? hash = null)
        {
            var id = Guid.CreateVersion7();
            Remote.Add(new RemoteNode(id, parent, kind, name, 9, 0, false, kind == NodeKind.File ? Guid.CreateVersion7() : null, 1, kind == NodeKind.File ? hash ?? H3 : null, null, [], [], []));
            return id;
        }

        private void Change(Guid id, Func<RemoteNode, RemoteNode> f)
        {
            var r = Remote.Single(x => x.NodeId == id);
            Remote[Remote.IndexOf(r)] = f(r);
        }

        public SyncPlan Plan() => SyncPlanner.Plan(new SyncSnapshot(Root, Remote, Synced, Local), new PlannerOptions("Jon's Mac", new DateOnly(2026, 11, 4), () =>
        {
            var id = Guid.CreateVersion7();
            Ids.Add(id);
            return id;
        }));
    }

    private static T Single<T>(IEnumerable<object> ops) => Assert.Single(ops.OfType<T>());

    [Fact]
    public void Nothing_changed_means_nothing_to_do()
    {
        var t = new Trees();
        t.Both("Docs", NodeKind.Folder);
        t.Both("Docs/a.txt");
        var plan = t.Plan();
        Assert.True(plan.IsQuiet);
        Assert.Empty(plan.Agreed);
        Assert.Empty(plan.Forgotten);
        Assert.Empty(plan.Links);
        Assert.Empty(plan.Pending);
    }

    [Fact]
    public void New_local_folders_and_files_are_created_parents_first()
    {
        var t = new Trees();
        t.LocalNew("New", null, LocalKind.Folder);
        t.LocalNew("New/x.txt", H2);
        var plan = t.Plan();

        Assert.Empty(plan.Local);
        Assert.Equal(2, plan.Remote.Count);
        var folder = Assert.IsType<CreateRemoteFolder>(plan.Remote[0]);
        var file = Assert.IsType<CreateRemoteFile>(plan.Remote[1]);
        Assert.Equal((Root, "New"), (folder.Parent, folder.Name));
        Assert.Equal((folder.Node, "x.txt", "New/x.txt"), (file.Parent, file.Name, file.LocalPath));
        Assert.Equal(H2, file.ContentHash);
        Assert.Equal([new LocalLink("New", folder.Node), new LocalLink("New/x.txt", file.Node)], plan.Links);
    }

    [Fact]
    public void A_local_entry_already_linked_to_an_unknown_node_is_created_with_that_ID()
    {
        // A crash after choosing the ID but before (or after) the commit: the same ID either way, so it's idempotent.
        var t = new Trees();
        var id = Guid.CreateVersion7();
        t.Local.Add(new LocalEntry("x.txt", LocalKind.File, [9], 3, 3000, H2, id));
        var create = Single<CreateRemoteFile>(t.Plan().Remote);
        Assert.Equal(id, create.Node);
        Assert.Empty(t.Plan().Links);
    }

    [Fact]
    public void New_remote_folders_and_files_are_made_locally()
    {
        var t = new Trees();
        var folder = t.RemoteNew(Root, "Shared", NodeKind.Folder);
        var file = t.RemoteNew(folder, "r.txt", hash: H3);
        var plan = t.Plan();

        Assert.Empty(plan.Remote);
        Assert.Equal(new MakeLocalFolder("Shared", folder), plan.Local[0]);
        var download = Assert.IsType<DownloadFile>(plan.Local[1]);
        Assert.Equal(("Shared/r.txt", file, (LocalEntry?)null), (download.Path, download.Node, download.Replaces));
        Assert.Equal(H3, download.ContentHash);
    }

    [Fact]
    public void A_local_edit_is_uploaded_against_the_version_it_was_based_on()
    {
        var t = new Trees();
        var id = t.Both("a.txt", seq: 41);
        t.LocalEdit("a.txt", H2);
        var plan = t.Plan();
        Assert.Equal(new UpdateRemoteFile(id, 41, "a.txt", H2), Assert.Single(plan.Remote));
        Assert.Empty(plan.Local);
    }

    [Fact]
    public void A_touched_file_with_the_same_content_is_only_re_recorded()
    {
        var t = new Trees();
        var id = t.Both("a.txt");
        t.LocalEdit("a.txt", H1); // new mtime, same content
        var plan = t.Plan();
        Assert.True(plan.IsQuiet);
        Assert.Equal(2000, Assert.Single(plan.Agreed, s => s.NodeId == id).ModifiedAt);
    }

    [Fact]
    public void A_remote_edit_is_downloaded_over_the_unchanged_local_copy()
    {
        var t = new Trees();
        var id = t.Both("a.txt");
        t.RemoteEdit(id, H2);
        var download = Assert.IsType<DownloadFile>(Assert.Single(t.Plan().Local));
        Assert.Equal(("a.txt", id, H2), (download.Path, download.Node, download.ContentHash));
        Assert.Equal(1000, download.Replaces!.ModifiedAt); // what it may overwrite
    }

    [Fact]
    public void The_same_edit_on_both_sides_is_adopted_without_a_transfer()
    {
        var t = new Trees();
        var id = t.Both("a.txt");
        t.LocalEdit("a.txt", H2);
        t.RemoteEdit(id, H2);
        var plan = t.Plan();
        Assert.True(plan.IsQuiet);
        Assert.Equal(H2, Assert.Single(plan.Agreed).ContentHash);
    }

    [Fact]
    public void Different_edits_keep_both_with_the_local_one_as_a_conflicted_copy()
    {
        var t = new Trees();
        var id = t.Both("Report.docx");
        t.LocalEdit("Report.docx", H2);
        t.RemoteEdit(id, H3);
        var plan = t.Plan();

        var copy = Single<CreateRemoteFile>(plan.Remote);
        Assert.Equal("Report (Jon's Mac conflicted copy 2026-11-04).docx", copy.Name);
        Assert.Equal((Root, H2, "Report (Jon's Mac conflicted copy 2026-11-04).docx"), (copy.Parent, copy.ContentHash, copy.LocalPath));
        Assert.NotEqual(id, copy.Node);

        // Locally: the edited file moves aside (via a temporary name), then the remote version is downloaded in its place.
        var moves = plan.Local.OfType<MoveLocal>().ToList();
        Assert.Equal(2, moves.Count);
        Assert.Equal(("Report.docx", copy.Node), (moves[0].From, moves[0].Node));
        Assert.StartsWith(SyncPlanner.TempPrefix, moves[0].To, StringComparison.Ordinal);
        Assert.Equal((moves[0].To, copy.Name), (moves[1].From, moves[1].To));
        var download = Single<DownloadFile>(plan.Local);
        Assert.Equal(("Report.docx", id, H3, (LocalEntry?)null), (download.Path, download.Node, download.ContentHash, download.Replaces));
        Assert.True(plan.Local.ToList().IndexOf(download) > plan.Local.ToList().IndexOf(moves[1]));
    }

    [Fact]
    public void A_local_delete_is_carried_over_and_a_remote_delete_goes_to_the_local_trash()
    {
        var t = new Trees();
        var gone = t.Both("gone.txt", seq: 7);
        t.Both("trashed.txt");
        t.LocalDelete("gone.txt");
        t.RemoteDelete(t.NodeOf("trashed.txt"));
        var plan = t.Plan();

        Assert.Equal(new DeleteRemote(gone, 7), Assert.Single(plan.Remote));
        var trash = Assert.IsType<TrashLocal>(Assert.Single(plan.Local));
        Assert.Equal("trashed.txt", trash.Path);
        Assert.Equal(1000, trash.Expected.ModifiedAt);
    }

    [Fact]
    public void A_delete_against_an_edit_keeps_the_edit()
    {
        var t = new Trees();
        var editedThere = t.Both("there.txt");
        var editedHere = t.Both("here.txt");
        t.LocalDelete("there.txt");
        t.RemoteEdit(editedThere, H2);
        t.RemoteDelete(editedHere);
        t.LocalEdit("here.txt", H3);
        var plan = t.Plan();

        // Deleted here, edited there: downloaded again.
        Assert.Equal(("there.txt", editedThere), (Single<DownloadFile>(plan.Local).Path, Single<DownloadFile>(plan.Local).Node));

        // Edited here, deleted there: uploaded again as a new node.
        var create = Single<CreateRemoteFile>(plan.Remote);
        Assert.Equal(("here.txt", H3), (create.Name, create.ContentHash));
        Assert.NotEqual(editedHere, create.Node);
        Assert.Contains(new LocalLink("here.txt", create.Node), plan.Links);
        Assert.Contains(editedHere, plan.Forgotten);
        Assert.DoesNotContain(plan.Local, op => op is TrashLocal);
    }

    [Fact]
    public void Deleted_on_both_sides_is_forgotten()
    {
        var t = new Trees();
        var id = t.Both("x.txt");
        t.LocalDelete("x.txt");
        t.RemoteDelete(id);
        var plan = t.Plan();
        Assert.True(plan.IsQuiet);
        Assert.Equal([id], plan.Forgotten);
    }

    [Fact]
    public void A_folder_deleted_here_survives_if_something_new_arrived_in_it_there()
    {
        var t = new Trees();
        var folder = t.Both("F", NodeKind.Folder);
        var old = t.Both("F/old.txt", seq: 3);
        var sibling = t.Both("Other", NodeKind.Folder, seq: 4);
        t.LocalDelete("F");
        t.LocalDelete("Other");
        var arrived = t.RemoteNew(folder, "new.txt");
        var plan = t.Plan();

        Assert.Equal(new MakeLocalFolder("F", folder), plan.Local[0]);
        Assert.Equal(("F/new.txt", arrived), (Single<DownloadFile>(plan.Local).Path, Single<DownloadFile>(plan.Local).Node));
        Assert.Equal([new DeleteRemote(old, 3), new DeleteRemote(sibling, 4)], plan.Remote.OrderBy(o => o.Node == sibling).ToList());
    }

    [Fact]
    public void A_folder_deleted_there_is_re_created_if_something_new_here_is_in_it()
    {
        var t = new Trees();
        var folder = t.Both("F", NodeKind.Folder);
        t.Both("F/old.txt");
        t.LocalNew("F/mine.txt", H2);
        t.RemoteDelete(folder);
        var plan = t.Plan();

        var recreated = Assert.IsType<CreateRemoteFolder>(plan.Remote[0]);
        Assert.Equal((Root, "F"), (recreated.Parent, recreated.Name));
        Assert.NotEqual(folder, recreated.Node);
        var mine = Assert.IsType<CreateRemoteFile>(plan.Remote[1]);
        Assert.Equal((recreated.Node, "mine.txt"), (mine.Parent, mine.Name));
        Assert.Equal("F/old.txt", Single<TrashLocal>(plan.Local).Path); // unchanged: goes with the delete
        Assert.Contains(new LocalLink("F", recreated.Node), plan.Links);
    }

    [Fact]
    public void Things_left_alone_keep_their_folder()
    {
        var t = new Trees();
        var folder = t.Both("F", NodeKind.Folder);
        t.Local.Add(new LocalEntry("F/link", LocalKind.Unsupported, [77], null, null, null, null));
        t.RemoteDelete(folder);
        var plan = t.Plan();
        Assert.DoesNotContain(plan.Local, op => op is TrashLocal);
        Assert.IsType<CreateRemoteFolder>(Assert.Single(plan.Remote));
        Assert.Contains("F/link", plan.Pending);
    }

    [Fact]
    public void Unhashed_and_unconfirmed_entries_wait_and_nothing_under_them_is_deleted()
    {
        var t = new Trees();
        var edited = t.Both("edited.txt");
        t.LocalEdit("edited.txt", null);   // changed, not hashed yet
        t.LocalNew("new.txt", null);       // new, not hashed yet
        var folder = t.Both("F", NodeKind.Folder);
        t.Both("F/inside.txt");
        var e = t.Local.Single(x => x.Path == "F");
        t.Local[t.Local.IndexOf(e)] = e with { Dirty = true };
        t.LocalDelete("F/inside.txt");     // under an unconfirmed folder: not a delete yet
        t.RemoteEdit(edited, H3);
        var plan = t.Plan();

        Assert.True(plan.IsQuiet);
        Assert.Contains("edited.txt", plan.Pending);
        Assert.Contains("new.txt", plan.Pending);
        Assert.Contains("F", plan.Pending);
        Assert.DoesNotContain(folder, plan.Forgotten);
    }

    [Fact]
    public void A_local_rename_is_a_remote_move_and_a_remote_rename_a_local_move()
    {
        var t = new Trees();
        var mine = t.Both("mine.txt", seq: 11);
        var theirs = t.Both("theirs.txt");
        t.LocalMove("mine.txt", "renamed.txt");
        t.RemoteMove(theirs, Root, "moved.txt");
        var plan = t.Plan();

        Assert.Equal(new MoveRemote(mine, 11, Root, "renamed.txt"), Assert.Single(plan.Remote));
        var moves = plan.Local.OfType<MoveLocal>().ToList();
        Assert.Equal(("theirs.txt", "moved.txt"), (moves[0].From, moves[1].To));
        Assert.DoesNotContain(plan.Local, op => op is DownloadFile);
    }

    [Fact]
    public void A_moved_file_is_recognised_by_its_identity_not_re_uploaded()
    {
        var t = new Trees();
        var folder = t.Both("F", NodeKind.Folder);
        var id = t.Both("a.txt", seq: 6);
        var e = t.Local.Single(x => x.Path == "a.txt");
        t.Local.Remove(e);
        t.Local.Add(e with { Path = "F/b.txt", NodeId = null }); // what the scanner records after a move
        var plan = t.Plan();

        Assert.Equal([new LocalLink("F/b.txt", id)], plan.Links);
        Assert.Equal(new MoveRemote(id, 6, folder, "b.txt"), Assert.Single(plan.Remote));
    }

    [Fact]
    public void When_both_sides_move_a_node_the_remote_placement_wins()
    {
        var t = new Trees();
        var id = t.Both("a.txt");
        t.LocalMove("a.txt", "local.txt");
        t.RemoteMove(id, Root, "remote.txt");
        var plan = t.Plan();
        Assert.Empty(plan.Remote);
        Assert.Equal("remote.txt", plan.Local.OfType<MoveLocal>().Last().To);
    }

    [Fact]
    public void Crossed_folder_moves_fall_back_to_the_remote_placement_instead_of_a_cycle()
    {
        var t = new Trees();
        var a = t.Both("A", NodeKind.Folder);
        var b = t.Both("B", NodeKind.Folder);
        t.LocalMove("A", "B/A");   // here: A into B
        t.RemoteMove(b, a, "B");   // there: B into A
        var plan = t.Plan();

        Assert.Empty(plan.Remote);
        var moves = plan.Local.OfType<MoveLocal>().ToList();
        Assert.Equal(["A", "A/B"], moves.Skip(moves.Count / 2).Select(m => m.To));
        _ = b;
    }

    [Fact]
    public void Names_that_collide_case_insensitively_rename_the_local_side()
    {
        var t = new Trees();
        var theirs = t.RemoteNew(Root, "Notes.txt", hash: H3);
        t.LocalNew("notes.txt", H2);
        var plan = t.Plan();

        var create = Single<CreateRemoteFile>(plan.Remote);
        Assert.Equal("notes (Jon's Mac conflicted copy 2026-11-04).txt", create.Name);
        Assert.Equal(create.Name, plan.Local.OfType<MoveLocal>().Last().To);
        Assert.Equal(("Notes.txt", theirs), (Single<DownloadFile>(plan.Local).Path, Single<DownloadFile>(plan.Local).Node));
    }

    [Fact]
    public void New_files_with_the_same_content_on_both_sides_and_the_same_node_are_adopted()
    {
        var t = new Trees();
        var id = t.RemoteNew(Root, "same.txt", hash: H2);
        t.Local.Add(new LocalEntry("same.txt", LocalKind.File, [5], 3, 3000, H2, id));
        var plan = t.Plan();
        Assert.True(plan.IsQuiet);
        Assert.Equal(id, Assert.Single(plan.Agreed).NodeId);
    }

    [Fact]
    public void Repeated_conflicted_copies_are_numbered()
    {
        var t = new Trees();
        var id = t.Both("a.txt");
        t.Both("a (Jon's Mac conflicted copy 2026-11-04).txt", hash: H3);
        t.LocalEdit("a.txt", H2);
        t.RemoteEdit(id, H3);
        var copy = Single<CreateRemoteFile>(t.Plan().Remote);
        Assert.Equal("a (Jon's Mac conflicted copy 2026-11-04 2).txt", copy.Name);
    }

    [Fact]
    public void Swapped_names_take_two_commits_through_a_temporary_name()
    {
        var t = new Trees();
        var a = t.Both("a.txt", seq: 1);
        var b = t.Both("b.txt", seq: 2);
        t.LocalMove("a.txt", "tmp");
        t.LocalMove("b.txt", "a.txt");
        t.LocalMove("tmp", "b.txt");
        var plan = t.Plan();

        // One operation per node per commit: one of them steps aside now, the rest follows next round.
        Assert.All(plan.Remote, op => Assert.IsType<MoveRemote>(op));
        Assert.Equal(plan.Remote.Count, plan.Remote.Select(o => o.Node).Distinct().Count());
        var moves = plan.Remote.Cast<MoveRemote>().ToList();
        Assert.Equal(2, moves.Count); // one steps aside, which frees its name for the other in the same commit
        Assert.StartsWith(SyncPlanner.TempPrefix, moves[0].Name, StringComparison.Ordinal);
        var (aside, final) = (moves[0], moves[1]);
        Assert.Equal(aside.Node == a ? (b, "a.txt") : (a, "b.txt"), (final.Node, final.Name));
    }

    [Fact]
    public void A_folder_isnt_deleted_on_the_server_while_something_in_it_still_has_to_move_out()
    {
        var t = new Trees();
        var f = t.Both("F", NodeKind.Folder, seq: 1);
        var x = t.Both("F/x.txt", seq: 2);
        t.Both("y.txt", seq: 3);
        t.LocalMove("F/x.txt", "x.txt");
        t.LocalDelete("F");
        var plan = t.Plan();
        Assert.Equal(new MoveRemote(x, 2, Root, "x.txt"), plan.Remote[0]);
        Assert.DoesNotContain(plan.Remote, op => op is DeleteRemote d && d.Node == f);

        // Next round, with x out: the folder goes.
        t.RemoteMove(x, Root, "x.txt");
        var s = t.Synced.Single(n => n.NodeId == x);
        t.Synced[t.Synced.IndexOf(s)] = s with { ParentId = Root, Name = "x.txt" };
        Assert.Equal(new DeleteRemote(f, 1), Assert.Single(t.Plan().Remote));
    }

    [Fact]
    public void The_same_node_new_on_both_sides_with_different_content_is_a_conflict()
    {
        var t = new Trees();
        var id = t.RemoteNew(Root, "x.txt", hash: H3);
        t.Local.Add(new LocalEntry("x.txt", LocalKind.File, [5], 3, 3000, H2, id));
        var plan = t.Plan();
        Assert.Equal(H2, Single<CreateRemoteFile>(plan.Remote).ContentHash);
        Assert.Equal(id, Single<DownloadFile>(plan.Local).Node);
    }

    [Fact]
    public void A_file_replaced_with_the_same_size_and_time_is_still_a_change()
    {
        var t = new Trees();
        var id = t.Both("a.txt", seq: 8);
        var e = t.Local.Single(x => x.Path == "a.txt");
        t.Local[t.Local.IndexOf(e)] = e with { FileId = [200], ContentHash = H2 }; // saved by write-and-rename: new identity
        Assert.Equal(new UpdateRemoteFile(id, 8, "a.txt", H2), Assert.Single(t.Plan().Remote));
    }

    [Fact]
    public void A_file_only_touched_here_takes_an_edit_from_there_without_a_conflict()
    {
        var t = new Trees();
        var id = t.Both("a.txt");
        t.LocalEdit("a.txt", H1); // new time, same content
        t.RemoteEdit(id, H2);
        var plan = t.Plan();
        Assert.Empty(plan.Remote);
        Assert.Equal(id, Single<DownloadFile>(plan.Local).Node);
    }

    [Fact]
    public void A_new_remote_version_with_the_same_content_doesnt_count_as_an_edit()
    {
        var t = new Trees();
        var id = t.Both("a.txt", seq: 3);
        t.RemoteEdit(id, H1); // e.g. restored: new version, same content
        t.LocalEdit("a.txt", H2);
        Assert.Equal(new UpdateRemoteFile(id, 4, "a.txt", H2), Assert.Single(t.Plan().Remote));
    }

    [Fact]
    public void Something_trashed_inside_a_moving_folder_is_trashed_where_the_folder_is_at_that_point()
    {
        var t = new Trees();
        var f = t.Both("F", NodeKind.Folder);
        var x = t.Both("F/x.txt");
        t.RemoteMove(f, Root, "G");
        t.RemoteDelete(x);
        var plan = t.Plan();
        var temp = Assert.IsType<MoveLocal>(plan.Local[0]);
        Assert.Equal(("F", SyncPlanner.TempPrefix + f.ToString("N")), (temp.From, temp.To));
        var trash = Assert.IsType<TrashLocal>(plan.Local[1]);
        Assert.Equal(temp.To + "/x.txt", trash.Path);
        Assert.Equal("G", Assert.IsType<MoveLocal>(plan.Local[2]).To);
    }

    [Fact]
    public void Agreement_records_what_both_sides_have_and_forgets_what_neither_has()
    {
        var id = Guid.CreateVersion7();
        var version = Guid.CreateVersion7();
        var remote = new RemoteNode(id, Root, NodeKind.File, "a.txt", 4, 0, false, version, 1, H1, null, [], [], []);
        var local = new LocalEntry("a.txt", LocalKind.File, [9], 1, 1234, H1, id);

        var (agreed, forget) = SyncPlanner.Agreement(local, Root, remote, null);
        Assert.False(forget);
        Assert.Equal(new SyncedNode(id, Root, NodeKind.File, "a.txt", version, 1, H1, 1234, local.FileId), agreed! with { FileId = local.FileId });

        Assert.Null(SyncPlanner.Agreement(local with { ContentHash = H2 }, Root, remote, null).Agreed);   // different content
        Assert.Null(SyncPlanner.Agreement(local with { Path = "b.txt" }, Root, remote, null).Agreed);     // different name
        Assert.Null(SyncPlanner.Agreement(local, Guid.CreateVersion7(), remote, null).Agreed);            // different folder
        Assert.Null(SyncPlanner.Agreement(local with { Dirty = true }, Root, remote, null).Agreed);       // unconfirmed
        Assert.Null(SyncPlanner.Agreement(local with { Kind = LocalKind.Folder }, Root, remote, null).Agreed);

        // Unhashed but untouched since the merge base, which had this version: agreed.
        var synced = new SyncedNode(id, Root, NodeKind.File, "a.txt", version, 1, H1, 1234, [9]);
        Assert.NotNull(SyncPlanner.Agreement(local with { ContentHash = null }, Root, remote, synced).Agreed);
        Assert.Null(SyncPlanner.Agreement(local with { ContentHash = null }, Root, remote with { VersionId = Guid.CreateVersion7() }, synced).Agreed);

        Assert.Equal((null, true), SyncPlanner.Agreement(null, null, null, synced));
        Assert.Equal((null, false), SyncPlanner.Agreement(null, null, null, null));
        Assert.Equal((null, false), SyncPlanner.Agreement(local, Root, null, synced)); // still here
        Assert.Equal((null, true), SyncPlanner.Agreement(null, null, remote with { Deleted = true }, synced));
    }
}
