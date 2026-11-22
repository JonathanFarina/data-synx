using DataSynx.Sync.Local;
using DataSynx.Sync.State;
using Microsoft.Data.Sqlite;

namespace DataSynx.Sync.Tests;

/// <summary>File identity, local names and the scanner (F-5.3).</summary>
public sealed class LocalScannerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dsx-local-" + Guid.NewGuid().ToString("N"));
    private readonly SyncStateDb _state;

    public LocalScannerTests()
    {
        Directory.CreateDirectory(Root);
        _state = SyncStateDb.Open(Path.Combine(_dir, "state.db"), Guid.CreateVersion7());
    }

    private string Root => Path.Combine(_dir, "root");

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

    private string Write(string relative, string content, DateTime? modified = null)
    {
        var path = LocalNames.ToOsPath(Root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, modified ?? new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        return path;
    }

    private void SetHash(string path, byte[] hash, Guid? node = null)
    {
        using var tx = _state.Begin();
        tx.UpsertLocal(_state.GetLocal(path)! with { ContentHash = hash, NodeId = node });
        tx.Commit();
    }

    // ---- file identity ----

    [Fact]
    public void A_file_keeps_its_identity_across_renames_and_moves_and_different_files_differ()
    {
        var a = Write("a.txt", "a");
        var b = Write("b.txt", "b");
        var id = FileIdentity.Of(a)!;
        Assert.Equal(OperatingSystem.IsWindows() ? 24 : 16, id.Length);
        Assert.NotEqual(id, FileIdentity.Of(b));
        Assert.Equal(id, FileIdentity.Of(a)); // stable

        Directory.CreateDirectory(Path.Combine(Root, "sub"));
        var moved = Path.Combine(Root, "sub", "renamed.txt");
        File.Move(a, moved);
        Assert.Equal(id, FileIdentity.Of(moved));
        Assert.Null(FileIdentity.Of(a));

        // Folders have identities too; a missing parent is just "nothing there".
        Assert.NotNull(FileIdentity.Of(Path.Combine(Root, "sub")));
        Assert.Null(FileIdentity.Of(Path.Combine(Root, "nope", "x")));
        Assert.Null(FileIdentity.Of(Path.Combine(b, "x"))); // a file where a folder should be

        // The first 8 bytes are the volume (device or serial number), so the same file number on two volumes differs.
        Assert.Contains(id.Take(8), x => x != 0);
    }

    [Fact]
    public void A_replaced_file_has_a_new_identity()
    {
        var a = Write("a.txt", "one");
        var before = FileIdentity.Of(a)!;
        var temp = Write("a.txt.new", "two");
        File.Move(temp, a, overwrite: true); // how editors save: write elsewhere, rename over
        Assert.NotEqual(before, FileIdentity.Of(a));
    }

    [Fact]
    public void Links_are_identified_as_themselves_not_their_targets()
    {
        var target = Write("target.txt", "t");
        var link = Path.Combine(Root, "link.txt");
        try
        {
            File.CreateSymbolicLink(link, target);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            Assert.Skip("Creating symbolic links isn't allowed here: " + e.Message);
        }

        Assert.NotEqual(FileIdentity.Of(target), FileIdentity.Of(link));
    }

    // ---- names ----

    [Fact]
    public void Names_are_normalised_to_NFC_and_mapped_to_paths()
    {
        var nfd = "Cafe\u0301.txt";
        Assert.Equal("Caf\u00e9.txt", LocalNames.Normalize(nfd));
        Assert.Equal("a", LocalNames.Child(string.Empty, "a"));
        Assert.Equal("a/b", LocalNames.Child("a", "b"));
        Assert.Equal(Root, LocalNames.ToOsPath(Root, string.Empty));
        Assert.Equal(Path.Combine(Root, "a", "b"), LocalNames.ToOsPath(Root, "a/b"));
    }

    [Theory]
    [InlineData(".DS_Store", true)]
    [InlineData(".ds_store", true)]
    [InlineData("Thumbs.db", true)]
    [InlineData("desktop.ini", true)]
    [InlineData("Icon\r", true)]
    [InlineData("Icon", false)]
    [InlineData("~$Report.docx", true)]
    [InlineData("~Report.docx", false)]
    [InlineData(".~lock.Sheet.ods#", true)]
    [InlineData(".dsx-download-1234", true)]
    [InlineData("dsx-notes.txt", false)]
    [InlineData("scratch.tmp", true)]
    [InlineData("scratch.TMP", true)]
    [InlineData("scratch.tmpl", false)]
    [InlineData("Report.docx", false)]
    public void The_default_ignore_list(string name, bool ignored) => Assert.Equal(ignored, LocalNames.IsIgnored(name));

    [Fact]
    public void Extra_ignore_patterns_match_whole_names_with_wildcards()
    {
        string[] extra = ["*.bak", "node_modules", "build-?"];
        Assert.True(LocalNames.IsIgnored("old.bak", extra));
        Assert.True(LocalNames.IsIgnored("OLD.BAK", extra));
        Assert.False(LocalNames.IsIgnored("old.bak2", extra));
        Assert.True(LocalNames.IsIgnored("node_modules", extra));
        Assert.False(LocalNames.IsIgnored("my_node_modules", extra));
        Assert.True(LocalNames.IsIgnored("build-?", extra)); // only '*' is a wildcard
        Assert.False(LocalNames.IsIgnored("build-1", extra));
    }

    // ---- scanner ----

    [Fact]
    public void A_full_scan_records_the_tree_with_kinds_sizes_times_and_identities()
    {
        Write("Report.docx", "hello");
        Write("Photos/2026/beach.jpg", "jpeg!!");
        Directory.CreateDirectory(Path.Combine(Root, "Empty"));
        Write(".DS_Store", "x");
        Write("Photos/Thumbs.db", "x");

        var result = new LocalScanner(_state, Root).ScanAll(TestContext.Current.CancellationToken);

        Assert.Equal(new ScanResult(4, 6, 0, 0), result); // root, Photos, Photos/2026, Empty; 6 entries incl. the root
        var report = _state.GetLocal("Report.docx")!;
        Assert.Equal((LocalKind.File, 5L, new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero).ToUnixTimeMilliseconds()), (report.Kind, report.Size!.Value, report.ModifiedAt!.Value));
        Assert.Equal(FileIdentity.Of(Path.Combine(Root, "Report.docx")), report.FileId);
        Assert.Null(report.ContentHash);
        Assert.Equal(LocalKind.Folder, _state.GetLocal("Photos/2026")!.Kind);
        Assert.Null(_state.GetLocal("Photos/2026")!.Size);
        Assert.Equal(["Photos/2026/beach.jpg"], _state.LocalChildren("Photos/2026").Select(e => e.Path));
        Assert.Equal(["Empty", "Photos", "Report.docx"], _state.LocalChildren(string.Empty).Select(e => e.Path));
        Assert.Null(_state.GetLocal(".DS_Store"));
        Assert.Null(_state.GetLocal("Photos/Thumbs.db"));
    }

    [Fact]
    public void Rescanning_keeps_hashes_of_unchanged_files_and_clears_those_of_changed_ones()
    {
        Write("same.txt", "same");
        Write("edited.txt", "v1");
        Write("touched.txt", "t");
        Write("replaced.txt", "r1");
        var scanner = new LocalScanner(_state, Root);
        scanner.ScanAll(TestContext.Current.CancellationToken);
        var node = Guid.CreateVersion7();
        foreach (var p in new[] { "same.txt", "edited.txt", "touched.txt", "replaced.txt" })
        {
            SetHash(p, [1, 2, 3], node);
        }

        Write("edited.txt", "v2 longer");                                                          // size
        File.SetLastWriteTimeUtc(Path.Combine(Root, "touched.txt"), new DateTime(2026, 5, 5, 0, 0, 0, DateTimeKind.Utc)); // mtime
        var temp = Write("replaced.tmp2", "r2");                                                   // identity only
        File.Move(temp, Path.Combine(Root, "replaced.txt"), overwrite: true);
        File.SetLastWriteTimeUtc(Path.Combine(Root, "replaced.txt"), new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));

        var result = scanner.ScanAll(TestContext.Current.CancellationToken);

        Assert.Equal((0, 3, 0), (result.Added, result.Changed, result.Removed));
        Assert.Equal(new byte[] { 1, 2, 3 }, _state.GetLocal("same.txt")!.ContentHash);
        foreach (var p in new[] { "edited.txt", "touched.txt", "replaced.txt" })
        {
            var e = _state.GetLocal(p)!;
            Assert.Null(e.ContentHash);
            Assert.Equal(node, e.NodeId); // the planner decides what the change means
        }

        Assert.Equal(9L, _state.GetLocal("edited.txt")!.Size);
        Assert.Equal(FileIdentity.Of(Path.Combine(Root, "replaced.txt")), _state.GetLocal("replaced.txt")!.FileId);
    }

    [Fact]
    public void A_file_replaced_by_a_folder_is_a_change_of_kind()
    {
        Write("thing", "file");
        var scanner = new LocalScanner(_state, Root);
        scanner.ScanAll(TestContext.Current.CancellationToken);
        File.Delete(Path.Combine(Root, "thing"));
        Write("thing/inside.txt", "x");

        var result = scanner.ScanAll(TestContext.Current.CancellationToken);

        Assert.Equal((1, 1), (result.Added, result.Changed));
        Assert.Equal(LocalKind.Folder, _state.GetLocal("thing")!.Kind);
        Assert.NotNull(_state.GetLocal("thing/inside.txt"));
    }

    [Fact]
    public void A_change_of_kind_alone_is_a_change()
    {
        // A folder replaced by a link that reused its file number: no size or time either way, only the kind differs.
        Directory.CreateDirectory(Path.Combine(Root, "thing"));
        var scanner = new LocalScanner(_state, Root);
        scanner.ScanAll(TestContext.Current.CancellationToken);
        using (var tx = _state.Begin())
        {
            tx.UpsertLocal(_state.GetLocal("thing")! with { Kind = LocalKind.Unsupported });
            tx.Commit();
        }

        var result = scanner.ScanAll(TestContext.Current.CancellationToken);

        Assert.Equal(1, result.Changed);
        Assert.Equal(LocalKind.Folder, _state.GetLocal("thing")!.Kind);
    }

    [Fact]
    public void Removed_entries_go_with_everything_below_them()
    {
        Write("keep.txt", "k");
        Write("Old/a.txt", "a");
        Write("Old/Deep/b.txt", "b");
        Write("Older.txt", "o"); // sorts right after "Old/": must survive the subtree delete
        var scanner = new LocalScanner(_state, Root);
        scanner.ScanAll(TestContext.Current.CancellationToken);
        Directory.Delete(Path.Combine(Root, "Old"), recursive: true);

        var result = scanner.ScanAll(TestContext.Current.CancellationToken);

        Assert.Equal(1, result.Removed);
        Assert.Null(_state.GetLocal("Old"));
        Assert.Null(_state.GetLocal("Old/Deep/b.txt"));
        Assert.NotNull(_state.GetLocal("Older.txt"));
        Assert.NotNull(_state.GetLocal("keep.txt"));
    }

    [Fact]
    public void Scanning_a_subtree_touches_only_that_subtree()
    {
        Write("A/one.txt", "1");
        Write("B/two.txt", "2");
        var scanner = new LocalScanner(_state, Root);
        scanner.ScanAll(TestContext.Current.CancellationToken);
        Write("A/new.txt", "n");
        Write("B/also-new.txt", "n");
        File.Delete(Path.Combine(Root, "A", "one.txt"));

        var result = scanner.Scan("A", TestContext.Current.CancellationToken);

        Assert.Equal(new ScanResult(1, 1, 0, 1), result);
        Assert.NotNull(_state.GetLocal("A/new.txt"));
        Assert.Null(_state.GetLocal("A/one.txt"));
        Assert.Null(_state.GetLocal("B/also-new.txt")); // not scanned yet

        // A single file, and a path that's gone.
        Assert.Equal(new ScanResult(0, 1, 0, 0), scanner.Scan("B/also-new.txt", TestContext.Current.CancellationToken));
        Directory.Delete(Path.Combine(Root, "B"), recursive: true);
        Assert.Equal(new ScanResult(0, 0, 0, 1), scanner.Scan("B", TestContext.Current.CancellationToken));
        Assert.Null(_state.GetLocal("B/two.txt"));
        Assert.Equal(new ScanResult(0, 0, 0, 0), scanner.Scan("B", TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Symbolic_links_are_recorded_as_unsupported_and_never_followed()
    {
        Write("Real/inside.txt", "x");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(Root, "LinkToReal"), Path.Combine(Root, "Real"));
            File.CreateSymbolicLink(Path.Combine(Root, "link.txt"), Path.Combine(Root, "Real", "inside.txt"));
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            Assert.Skip("Creating symbolic links isn't allowed here: " + e.Message);
        }

        new LocalScanner(_state, Root).ScanAll(TestContext.Current.CancellationToken);

        Assert.Equal(LocalKind.Unsupported, _state.GetLocal("LinkToReal")!.Kind);
        Assert.Equal(LocalKind.Unsupported, _state.GetLocal("link.txt")!.Kind);
        Assert.Empty(_state.LocalChildren("LinkToReal"));
        Assert.Null(_state.GetLocal("link.txt")!.Size);
    }

    [Fact]
    public void Names_from_disk_are_recorded_in_NFC()
    {
        // APFS hands names back as they were created; a name created in NFD must still be recorded in NFC.
        Write("Cafe\u0301/Re\u0301sume\u0301.txt", "x");

        new LocalScanner(_state, Root).ScanAll(TestContext.Current.CancellationToken);

        Assert.NotNull(_state.GetLocal("Caf\u00e9/R\u00e9sum\u00e9.txt"));
        Assert.Null(_state.GetLocal("Cafe\u0301"));
    }

    [Fact]
    public async Task NFC_paths_find_entries_spelled_in_NFD_on_disk()
    {
        var onDisk = Write("Cafe\u0301/Re\u0301sume\u0301.txt", "x");
        // The path that opens it (on APFS, which doesn't distinguish the two forms, the NFC spelling already does).
        var resolved = LocalNames.Resolve(Root, "Caf\u00e9/R\u00e9sum\u00e9.txt");
        Assert.True(File.Exists(resolved));
        Assert.Equal(onDisk.Normalize(), resolved.Normalize());
        Assert.Equal(LocalNames.ToOsPath(Root, "Caf\u00e9/missing.txt"), LocalNames.Resolve(Root, "Caf\u00e9/missing.txt"));
        Assert.Equal(LocalNames.ToOsPath(Root, "plain.txt"), LocalNames.Resolve(Root, "plain.txt"));

        // A dirty-subtree scan and a settle both start from the NFC path.
        var scanner = new LocalScanner(_state, Root);
        Assert.Equal(new ScanResult(1, 2, 0, 0), scanner.Scan("Caf\u00e9", TestContext.Current.CancellationToken));
        var settled = await new FileSettler(Root).SettleAsync("Caf\u00e9/R\u00e9sum\u00e9.txt", TestContext.Current.CancellationToken);
        Assert.Equal(SettleOutcome.Settled, settled.Outcome);
    }

    [Fact]
    public void Extra_ignore_patterns_keep_whole_subtrees_out()
    {
        Write("app/node_modules/pkg/index.js", "x");
        Write("app/main.js", "x");
        Write("notes.bak", "x");

        new LocalScanner(_state, Root, ["node_modules", "*.bak"]).ScanAll(TestContext.Current.CancellationToken);

        Assert.Equal(["app/main.js"], _state.LocalChildren("app").Select(e => e.Path));
        Assert.Null(_state.GetLocal("notes.bak"));
        Assert.Equal(new ScanResult(0, 0, 0, 0), new LocalScanner(_state, Root, ["node_modules"]).Scan("app/node_modules", TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Scans_clear_dirty_marks_and_replace_watcher_placeholders()
    {
        Write("A/one.txt", "1");
        var scanner = new LocalScanner(_state, Root);
        scanner.ScanAll(TestContext.Current.CancellationToken);
        Write("A/two.txt", "2");
        using (var tx = _state.Begin())
        {
            tx.MarkDirty("A/two.txt");     // placeholder for a new file
            tx.MarkDirty("A/one.txt");     // known, unchanged
            tx.MarkDirty("A/ghost.txt");   // came and went
            tx.Commit();
        }

        var result = scanner.Scan("A", TestContext.Current.CancellationToken);

        Assert.Empty(_state.DirtyPaths());
        Assert.Equal(LocalKind.File, _state.GetLocal("A/two.txt")!.Kind);
        Assert.Null(_state.GetLocal("A/ghost.txt"));
        Assert.Equal((1, 0, 1), (result.Added, result.Changed, result.Removed));
    }

    [Fact]
    public void Scanning_dirty_paths_covers_each_subtree_once_and_finds_new_folders_whose_events_were_lost()
    {
        Write("A/one.txt", "1");
        Write("B/two.txt", "2");
        Write("C/three.txt", "3");
        var scanner = new LocalScanner(_state, Root);
        scanner.ScanAll(TestContext.Current.CancellationToken);

        Write("A/new.txt", "n");                 // dirty
        Write("A/Sub/deeper.txt", "d");          // dirty: under A, covered by it
        Write("New/Folder/file.txt", "f");       // only the file's event arrived
        File.Delete(Path.Combine(Root, "B", "two.txt"));
        Write("C/unnoticed.txt", "u");           // no event: stays unseen until the next full scan
        using (var tx = _state.Begin())
        {
            tx.MarkDirty("A");
            tx.MarkDirty("A/Sub/deeper.txt");
            tx.MarkDirty("New/Folder/file.txt");
            tx.MarkDirty("B/two.txt");
            tx.Commit();
        }

        var result = scanner.ScanDirty(TestContext.Current.CancellationToken);

        Assert.Empty(_state.DirtyPaths());
        Assert.NotNull(_state.GetLocal("A/Sub/deeper.txt"));
        Assert.Equal(LocalKind.Folder, _state.GetLocal("New")!.Kind);
        Assert.Equal(LocalKind.Folder, _state.GetLocal("New/Folder")!.Kind);
        Assert.Equal(LocalKind.File, _state.GetLocal("New/Folder/file.txt")!.Kind);
        Assert.Null(_state.GetLocal("B/two.txt"));
        Assert.Null(_state.GetLocal("C/unnoticed.txt"));
        Assert.Equal(new ScanResult(4, 6, 0, 1), result); // A, A/Sub, New, New/Folder; A/new, A/Sub, A/Sub/deeper, New, New/Folder, file
    }

    [Fact]
    public void Files_this_user_cant_read_are_still_recorded()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            Assert.Skip("Needs Unix permissions that apply to this user.");
        }

        var path = Write("secret.txt", "s");
        Chmod(path, UnixFileMode.None);
        try
        {
            new LocalScanner(_state, Root).ScanAll(TestContext.Current.CancellationToken);
            Assert.Equal(LocalKind.File, _state.GetLocal("secret.txt")!.Kind);
        }
        finally
        {
            Chmod(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public void Scanning_stops_when_cancelled()
    {
        Write("A/one.txt", "1");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => new LocalScanner(_state, Root).ScanAll(cts.Token));
    }

    private static void Chmod(string path, UnixFileMode mode)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, mode);
        }
    }
}
