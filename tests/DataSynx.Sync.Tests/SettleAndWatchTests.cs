using System.Diagnostics;
using System.Text;
using DataSynx.Core.Crypto;
using DataSynx.Sync.Local;
using DataSynx.Sync.State;
using Microsoft.Data.Sqlite;

namespace DataSynx.Sync.Tests;

/// <summary>Settle logic and the watcher (F-5.3).</summary>
public sealed class SettleAndWatchTests : IDisposable
{
    private static readonly DateTime Old = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dsx-settle-" + Guid.NewGuid().ToString("N"));
    private readonly SyncStateDb _state;

    public SettleAndWatchTests()
    {
        Directory.CreateDirectory(Root);
        _state = SyncStateDb.Open(Path.Combine(_dir, "state.db"), Guid.CreateVersion7());
    }

    private string Root => Path.Combine(_dir, "root");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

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

    private string Write(string relative, byte[] content, DateTime? modified = null)
    {
        var path = LocalNames.ToOsPath(Root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        if (modified is { } m)
        {
            File.SetLastWriteTimeUtc(path, m);
        }

        return path;
    }

    private static byte[] Hash(byte[] content) => Blake3Hashing.Hash(content).AsSpan().ToArray();

    private static FileSettler Settler(string root, int windowMs = 300, int maxWaitMs = 30_000) =>
        new(root, new SettleOptions { Window = TimeSpan.FromMilliseconds(windowMs), MaxWait = TimeSpan.FromMilliseconds(maxWaitMs) });

    // ---- settling ----

    [Fact]
    public async Task A_file_untouched_for_the_window_is_hashed_straight_away()
    {
        var content = new byte[3 * 1024 * 1024 + 17]; // more than one read buffer
        new Random(5).NextBytes(content);
        var path = Write("big.bin", content, Old);

        var watch = Stopwatch.StartNew();
        var result = await Settler(Root).SettleAsync("big.bin", Ct);

        Assert.Equal(SettleOutcome.Settled, result.Outcome);
        Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(250), $"Took {watch.Elapsed} for a file that was already stable.");
        var entry = result.Entry!;
        Assert.Equal(("big.bin", LocalKind.File, (long)content.Length), (entry.Path, entry.Kind, entry.Size!.Value));
        Assert.Equal(Hash(content), entry.ContentHash);
        Assert.Equal(FileIdentity.Of(path), entry.FileId);
        Assert.Equal(new DateTimeOffset(Old).ToUnixTimeMilliseconds(), entry.ModifiedAt);
    }

    [Fact]
    public async Task A_just_written_file_waits_out_the_window()
    {
        Write("fresh.txt", "new"u8.ToArray());

        var watch = Stopwatch.StartNew();
        var result = await Settler(Root, windowMs: 400).SettleAsync("fresh.txt", Ct);

        Assert.Equal(SettleOutcome.Settled, result.Outcome);
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(250), $"Read after {watch.Elapsed}, inside the settle window.");
        Assert.Equal(Hash("new"u8.ToArray()), result.Entry!.ContentHash);
    }

    [Fact]
    public async Task A_growing_file_is_only_read_once_it_stops_growing()
    {
        var path = Write("growing.log", [], null);
        var writer = Task.Run(async () =>
        {
            await using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            for (var i = 0; i < 12; i++)
            {
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"line {i}\n"), Ct);
                await stream.FlushAsync(Ct);
                await Task.Delay(60, Ct);
            }
        }, Ct);
        await Task.Delay(30, Ct);

        var result = await Settler(Root, windowMs: 250).SettleAsync("growing.log", Ct);
        await writer;

        Assert.Equal(SettleOutcome.Settled, result.Outcome);
        Assert.Equal(Hash(File.ReadAllBytes(path)), result.Entry!.ContentHash);
        Assert.Equal(new FileInfo(path).Length, result.Entry.Size);
    }

    [Fact]
    public async Task A_file_that_never_stops_changing_is_given_up_on()
    {
        var path = Write("busy.log", [1], null);
        using var stop = new CancellationTokenSource();
        var writer = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await File.AppendAllTextAsync(path, "x", CancellationToken.None);
                }
                catch (IOException)
                {
                    // the settler holds the file share-deny-write while it reads (Windows): the writer tries again
                }

                await Task.Delay(10, CancellationToken.None);
            }
        }, Ct);

        // A window well above any scheduling stall of the writer on a loaded CI runner (at 200 ms with a write every
        // 40 ms, one stall let the file look settled, run 45434282315).
        var result = await Settler(Root, windowMs: 600, maxWaitMs: 2400).SettleAsync("busy.log", Ct);
        await stop.CancelAsync();
        await writer;

        Assert.Equal(SettleOutcome.Unstable, result.Outcome);
        Assert.Null(result.Entry);
    }

    [Fact]
    public async Task A_modification_time_in_the_future_still_settles_once_the_file_holds_still()
    {
        Write("future.txt", "f"u8.ToArray(), DateTime.UtcNow.AddHours(3));

        var result = await Settler(Root, windowMs: 200, maxWaitMs: 5_000).SettleAsync("future.txt", Ct);

        Assert.Equal(SettleOutcome.Settled, result.Outcome);
    }

    [Fact]
    public async Task A_file_changed_while_being_read_is_read_again()
    {
        var path = Write("doc.txt", "first"u8.ToArray(), Old);
        var settler = Settler(Root);
        var calls = 0;
        settler.AfterRead = p =>
        {
            if (calls++ == 0)
            {
                File.WriteAllBytes(p, "second!"u8.ToArray());
                File.SetLastWriteTimeUtc(p, Old.AddMinutes(1));
            }

            return Task.CompletedTask;
        };

        var result = await settler.SettleAsync("doc.txt", Ct);

        Assert.Equal(2, calls);
        Assert.Equal(SettleOutcome.Settled, result.Outcome);
        Assert.Equal(Hash("second!"u8.ToArray()), result.Entry!.ContentHash);
        Assert.Equal(7, result.Entry.Size);
    }

    [Theory]
    [InlineData("size")]
    [InlineData("mtime")]
    [InlineData("identity")]
    public async Task Any_change_of_size_time_or_identity_during_the_read_discards_it(string what)
    {
        var path = Write("doc.txt", "12345"u8.ToArray(), Old);
        var settler = new FileSettler(Root, new SettleOptions { ReadAttempts = 3 });
        var reads = 0;
        settler.AfterRead = p =>
        {
            reads++;
            switch (what)
            {
                case "size":
                    File.AppendAllText(p, "+");
                    File.SetLastWriteTimeUtc(p, Old);
                    break;
                case "mtime":
                    File.SetLastWriteTimeUtc(p, Old.AddSeconds(reads));
                    break;
                default:
                    var temp = p + ".swap";
                    File.WriteAllBytes(temp, "12345"u8.ToArray());
                    File.SetLastWriteTimeUtc(temp, Old);
                    File.Move(temp, p, overwrite: true);
                    break;
            }

            return Task.CompletedTask;
        };

        var result = await settler.SettleAsync("doc.txt", Ct);

        Assert.Equal(SettleOutcome.Unstable, result.Outcome);
        Assert.Equal(3, reads);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task Missing_files_and_folders_are_gone()
    {
        Directory.CreateDirectory(Path.Combine(Root, "folder"));
        var settler = Settler(Root);
        Assert.Equal(SettleOutcome.Gone, (await settler.SettleAsync("nothing.txt", Ct)).Outcome);
        Assert.Equal(SettleOutcome.Gone, (await settler.SettleAsync("folder", Ct)).Outcome);
        Assert.Equal(SettleOutcome.Gone, (await settler.SettleAsync("no/such/dir.txt", Ct)).Outcome);

        var path = Write("vanishing.txt", "v"u8.ToArray(), Old);
        settler.AfterRead = p =>
        {
            File.Delete(p);
            return Task.CompletedTask;
        };
        Assert.Equal(SettleOutcome.Gone, (await settler.SettleAsync("vanishing.txt", Ct)).Outcome); // deleted mid-read
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task A_file_open_for_writing_elsewhere_is_busy_on_Windows()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Share modes are only enforced on Windows.");
        }

        var path = Write("open.docx", "x"u8.ToArray(), Old);
        await using var writer = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);

        Assert.Equal(SettleOutcome.Busy, (await Settler(Root).SettleAsync("open.docx", Ct)).Outcome);
    }

    [Fact]
    public async Task A_file_this_user_cant_read_is_inaccessible()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            Assert.Skip("Needs Unix permissions that apply to this user.");
        }

        var path = Write("secret.txt", "s"u8.ToArray(), Old);
        Chmod(path, UnixFileMode.None);
        try
        {
            Assert.Equal(SettleOutcome.Inaccessible, (await Settler(Root).SettleAsync("secret.txt", Ct)).Outcome);
        }
        finally
        {
            Chmod(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public async Task A_settled_hash_is_recorded_only_if_the_scanner_still_sees_the_same_file()
    {
        Write("a.txt", "aaa"u8.ToArray(), Old);
        Write("b.txt", "bbb"u8.ToArray(), Old);
        var scanner = new LocalScanner(_state, Root);
        scanner.ScanAll(Ct);
        var settler = Settler(Root);
        var a = await settler.SettleAsync("a.txt", Ct);
        var b = await settler.SettleAsync("b.txt", Ct);

        Assert.True(FileSettler.Record(_state, a));
        Assert.Equal(Hash("aaa"u8.ToArray()), _state.GetLocal("a.txt")!.ContentHash);

        // b changes and the scanner sees it before the hash is recorded: the hash is stale, so it's dropped.
        Write("b.txt", "bbbb"u8.ToArray(), Old);
        scanner.ScanAll(Ct);
        Assert.False(FileSettler.Record(_state, b));
        Assert.Null(_state.GetLocal("b.txt")!.ContentHash);

        // Same size and time but a different file (replaced), or no longer known at all: dropped too.
        var c = await settler.SettleAsync("a.txt", Ct);
        var temp = Write("a.swap", "aaa"u8.ToArray(), Old);
        File.Move(temp, Path.Combine(Root, "a.txt"), overwrite: true);
        scanner.ScanAll(Ct);
        Assert.False(FileSettler.Record(_state, c));
        File.Delete(Path.Combine(Root, "a.txt"));
        scanner.ScanAll(Ct);
        Assert.False(FileSettler.Record(_state, c));

        // The same file with a different modification time: dropped.
        Write("d.txt", "ddd"u8.ToArray(), Old);
        scanner.ScanAll(Ct);
        var d = await settler.SettleAsync("d.txt", Ct);
        File.SetLastWriteTimeUtc(Path.Combine(Root, "d.txt"), Old.AddSeconds(1));
        scanner.ScanAll(Ct);
        Assert.False(FileSettler.Record(_state, d));

        Assert.Throws<ArgumentException>(() => FileSettler.Record(_state, new SettleResult(SettleOutcome.Busy)));
    }

    // ---- watcher ----

    private static async Task<WatchHints> HintsAsync(LocalWatcher watcher, Func<WatchHints, bool> done, bool drain = true)
    {
        var paths = new List<string>();
        var full = false;
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(15))
        {
            try
            {
                await watcher.WaitAsync(Ct).WaitAsync(TimeSpan.FromMilliseconds(500), Ct);
            }
            catch (TimeoutException)
            {
            }

            if (!drain)
            {
                if (done(new WatchHints([], false)))
                {
                    return new WatchHints([], false);
                }

                continue;
            }

            var hints = watcher.Drain();
            paths.AddRange(hints.Paths.Where(p => !paths.Contains(p)));
            full |= hints.FullScanNeeded;
            var sofar = new WatchHints(paths, full);
            if (done(sofar))
            {
                return sofar;
            }
        }

        return new WatchHints(paths, full);
    }

    [Fact]
    public async Task The_watcher_reports_creates_changes_renames_and_deletes_as_hints()
    {
        Write("existing.txt", "e"u8.ToArray());
        Directory.CreateDirectory(Path.Combine(Root, "Docs"));
        using var watcher = new LocalWatcher(Root);
        await Task.Delay(300, Ct); // FSEvents starts asynchronously

        Write("Docs/new.txt", "n"u8.ToArray());
        File.AppendAllText(Path.Combine(Root, "existing.txt"), "more");
        File.Move(Path.Combine(Root, "Docs", "new.txt"), Path.Combine(Root, "Docs", "renamed.txt"));
        Write("doomed.txt", "d"u8.ToArray());
        File.Delete(Path.Combine(Root, "doomed.txt"));

        string[] expected = ["Docs/new.txt", "existing.txt", "Docs/renamed.txt", "doomed.txt"];
        var hints = await HintsAsync(watcher, h => expected.All(h.Paths.Contains));

        Assert.All(expected, p => Assert.Contains(p, hints.Paths));
        Assert.Equal(hints.Paths.Distinct().Count(), hints.Paths.Count);
        Assert.False(watcher.HasHints && watcher.Drain().FullScanNeeded);
    }

    [Fact]
    public async Task A_rename_hints_both_names_and_repeated_events_are_hinted_once()
    {
        Write("before.txt", "b"u8.ToArray());
        Write("busy.txt", "b"u8.ToArray());
        using var watcher = new LocalWatcher(Root);
        await Task.Delay(300, Ct);

        File.Move(Path.Combine(Root, "before.txt"), Path.Combine(Root, "after.txt"));
        for (var i = 0; i < 5; i++)
        {
            // Interleaved, since the OS merges identical back-to-back events itself.
            File.AppendAllText(Path.Combine(Root, "busy.txt"), "x");
            File.AppendAllText(Path.Combine(Root, "after.txt"), "x");
        }

        await HintsAsync(watcher, _ => watcher.HasHints, drain: false);
        await Task.Delay(500, Ct); // let the rest of the events land
        var hints = watcher.Drain();

        Assert.Contains("before.txt", hints.Paths);
        Assert.Contains("after.txt", hints.Paths);
        Assert.Single(hints.Paths, p => p == "busy.txt");
        Assert.Equal(hints.Paths.Distinct().Count(), hints.Paths.Count);
    }

    [Fact]
    public async Task The_watcher_skips_ignored_names_and_everything_inside_ignored_folders()
    {
        using var watcher = new LocalWatcher(Root, ["node_modules"]);
        await Task.Delay(300, Ct);

        Write(".DS_Store", "x"u8.ToArray());
        Write("~$Report.docx", "x"u8.ToArray());
        Write("node_modules/pkg/index.js", "x"u8.ToArray());
        Write("real.txt", "r"u8.ToArray()); // last, so once it's seen the others have been too

        var hints = await HintsAsync(watcher, h => h.Paths.Contains("real.txt"));
        await Task.Delay(300, Ct);
        var all = hints.Paths.Concat(watcher.Drain().Paths).ToList();

        Assert.Contains("real.txt", all);
        Assert.DoesNotContain(all, p => p.Contains("DS_Store", StringComparison.Ordinal) || p.Contains("~$", StringComparison.Ordinal) || p.StartsWith("node_modules", StringComparison.Ordinal));
    }

    [Fact]
    public void Watcher_paths_are_relative_NFC_and_never_outside_the_root()
    {
        using var watcher = new LocalWatcher(Root, ["*.bak"]);
        Assert.Equal("Caf\u00e9/x.txt", watcher.Relative(Path.Combine(Root, "Cafe\u0301", "x.txt")));
        Assert.Equal("a.txt", watcher.Relative(Path.Combine(Root, "a.txt")));
        Assert.Null(watcher.Relative(Root));
        Assert.Null(watcher.Relative(_dir));
        Assert.Null(watcher.Relative(Path.Combine(_dir, "state.db")));
        Assert.Null(watcher.Relative(Path.Combine(Root, "old.bak")));
        Assert.Null(watcher.Relative(Path.Combine(Root, "Thumbs.db")));
        Assert.Null(watcher.Relative(Path.Combine(Root, "x.bak", "inside.txt")));
        Assert.Equal("..hidden", watcher.Relative(Path.Combine(Root, "..hidden"))); // a name, not a parent reference
    }

    [Fact]
    public async Task Lost_events_ask_for_a_full_scan()
    {
        using var watcher = new LocalWatcher(Root);
        Assert.False(watcher.HasHints);
        var waiting = watcher.WaitAsync(Ct);
        Assert.False(waiting.IsCompleted);

        watcher.Overflow();

        await waiting.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.True(watcher.HasHints);
        var hints = watcher.Drain();
        Assert.True(hints.FullScanNeeded);
        Assert.False(watcher.HasHints);
        Assert.False(watcher.Drain().FullScanNeeded);
        Assert.True(LocalWatcher.MarkDirty(_state, hints));
        Assert.False(watcher.WaitAsync(Ct).IsCompleted); // re-armed
    }

    [Fact]
    public async Task Hints_marked_dirty_lead_the_scanner_to_the_change()
    {
        Write("A/one.txt", "1"u8.ToArray());
        var scanner = new LocalScanner(_state, Root);
        scanner.ScanAll(Ct);
        using var watcher = new LocalWatcher(Root);
        await Task.Delay(300, Ct);

        Write("A/two.txt", "2"u8.ToArray());
        File.Delete(Path.Combine(Root, "A", "one.txt"));
        var hints = await HintsAsync(watcher, h => h.Paths.Contains("A/two.txt") && h.Paths.Contains("A/one.txt"));

        Assert.False(LocalWatcher.MarkDirty(_state, hints));
        Assert.Contains("A/two.txt", _state.DirtyPaths());
        var result = scanner.ScanDirty(Ct);

        Assert.Empty(_state.DirtyPaths());
        Assert.Equal(LocalKind.File, _state.GetLocal("A/two.txt")!.Kind);
        Assert.Null(_state.GetLocal("A/one.txt"));
        Assert.Equal((1, 1), (result.Added, result.Removed));
    }

    private static void Chmod(string path, UnixFileMode mode)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, mode);
        }
    }
}
