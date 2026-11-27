using DataSynx.Agent.Daemon;
using DataSynx.Agent.Ipc;
using DataSynx.Protocol.Agent.V1;
using DataSynx.Sync.Local;
using DataSynx.Sync.State;
using DataSynx.Transfer.Scheduling;

namespace DataSynx.Agent.Tests;

/// <summary>Finder's badges file (F-8.9, D-64), which the macOS extension reads.</summary>
public sealed class FinderBadgesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dsx-badges-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static string Repo()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            if (File.Exists(Path.Combine(d.FullName, "DataSynx.slnx")))
            {
                return d.FullName;
            }
        }

        throw new InvalidOperationException("No repository above " + AppContext.BaseDirectory);
    }

    private static AgentStatus Status(SyncState state, params MountStatus[] mounts)
    {
        var s = new AgentStatus { State = state, SyncRoot = "/Users/jon/DataSynx" };
        s.Mounts.AddRange(mounts);
        return s;
    }

    [Fact]
    public void The_file_is_exactly_what_the_extensions_tests_read()
    {
        // The Swift side checks its rules against this same fixture (native/macos/FinderSync/Tests).
        var snapshot = FinderBadges.From(
            Status(SyncState.Syncing, new MountStatus { Path = "Shared with me/Ana", State = "syncing" }, new MountStatus { Path = "Shared with me/Bo", State = "up to date" }),
            ["Photos/2026/beach.jpg"],
            ["Docs/what?.txt", "Docs/report (conflicted copy).pdf"]);
        var fixture = File.ReadAllText(Path.Combine(Repo(), "native", "macos", "FinderSync", "Tests", "badges.json")).Trim();
        Assert.Equal(fixture, FinderBadges.Serialize(snapshot));
    }

    [Theory]
    [InlineData(SyncState.UpToDate, "ok")]
    [InlineData(SyncState.Syncing, "syncing")]
    [InlineData(SyncState.Paused, "paused")]
    [InlineData(SyncState.Offline, "offline")]
    [InlineData(SyncState.Error, "attention")]
    [InlineData(SyncState.WaitingForConfirmation, "attention")]
    [InlineData(SyncState.SignedOut, "stopped")]
    [InlineData(SyncState.Unspecified, "stopped")]
    public void The_agents_state_becomes_the_files(SyncState state, string written) =>
        Assert.Equal(written, FinderBadges.From(Status(state), [], []).State);

    [Fact]
    public void Lists_are_sorted_without_duplicates_and_cut_when_too_long_and_a_stuck_share_is_a_problem()
    {
        var s = FinderBadges.From(Status(SyncState.Syncing, new MountStatus { Path = "Shared with me/Cy", State = "paused while the owner's keys are checked" }),
            ["b.txt", "a.txt", "b.txt", "/c.txt/", "dir\\d.txt", ""], []);
        Assert.Equal(["a.txt", "b.txt", "c.txt", "dir/d.txt"], s.Syncing);
        Assert.Equal(["Shared with me/Cy"], s.Problems);
        Assert.False(s.Truncated);

        var many = FinderBadges.From(Status(SyncState.Syncing), [.. Enumerable.Range(0, FinderBadges.MaxPaths + 5).Select(i => $"f{i:D6}")], []);
        Assert.Equal(FinderBadges.MaxPaths, many.Syncing.Count);
        Assert.True(many.Truncated);
    }

    [Fact]
    public void The_file_is_written_only_when_it_changes_and_only_this_user_can_read_it()
    {
        var badges = new FinderBadges(Path.Combine(_dir, "group"));
        var snapshot = FinderBadges.From(Status(SyncState.UpToDate), [], []);
        Assert.True(badges.Write(snapshot));
        Assert.False(badges.Write(snapshot with { }));
        Assert.True(badges.Write(snapshot with { State = "paused" }));
        Assert.Contains("\"state\":\"paused\"", File.ReadAllText(badges.FilePath), StringComparison.Ordinal);
        Assert.Single(Directory.GetFiles(Path.Combine(_dir, "group"))); // no temporary files left
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(badges.FilePath));
        }
    }

    [Fact]
    public void On_macOS_the_badges_live_in_their_own_folder_beside_the_agents_data()
    {
        var data = Path.Combine(_dir, "data");
        if (OperatingSystem.IsMacOS())
        {
            // The extension's sandbox exception names this folder (D-67); keep the two in step.
            Assert.Equal(Path.Combine(data, "Finder"), FinderBadges.FolderFor(data));
            var entitlements = File.ReadAllText(Path.Combine(Repo(), "native", "macos", "FinderSync", "DataSynxFinder.entitlements"));
            Assert.Contains("<string>/Library/Application Support/DataSynx/Finder/</string>", entitlements, StringComparison.Ordinal);
        }
        else
        {
            Assert.Null(FinderBadges.FolderFor(data));
        }
    }

    [Fact]
    public async Task A_session_keeps_the_file_current_and_marks_it_stopped_when_it_ends()
    {
        Directory.CreateDirectory(_dir);
        using var state = SyncStateDb.Open(Path.Combine(_dir, "state.db"), Guid.CreateVersion7());
        using var scheduler = new TransferScheduler();
        var control = new AgentControl(state, new Lock(), scheduler, new LocalTrash(_dir), new BandwidthLimiter(0), new BandwidthLimiter(0), Guid.CreateVersion7());
        control.Publish(new AgentStatus { State = SyncState.Syncing, SyncRoot = "/Users/jon/DataSynx" });
        var badges = new FinderBadges(Path.Combine(_dir, "group"));
        using var stop = new CancellationTokenSource();
        var follow = badges.FollowAsync(control, TimeSpan.FromMilliseconds(10), stop.Token);

        control.SetPending(["Photos/a.jpg"]);
        control.SetUnsyncable([new Unsyncable { Path = "bad:name.txt", Reason = UnsyncableReason.Name }]);
        await Until(() => Read(badges).Contains("\"problems\":[\"bad:name.txt\"]", StringComparison.Ordinal) && Read(badges).Contains("Photos/a.jpg", StringComparison.Ordinal));
        control.SetPending([]);
        control.Publish(new AgentStatus { State = SyncState.UpToDate, SyncRoot = "/Users/jon/DataSynx" });
        await Until(() => Read(badges).Contains("\"state\":\"ok\",\"syncing\":[]", StringComparison.Ordinal));

        await stop.CancelAsync();
        await follow;
        Assert.Equal("{\"root\":\"/Users/jon/DataSynx\",\"state\":\"stopped\",\"syncing\":[],\"problems\":[],\"truncated\":false,\"version\":1}", Read(badges));
    }

    private static string Read(FinderBadges b) => File.Exists(b.FilePath) ? File.ReadAllText(b.FilePath) : string.Empty;

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; !condition(); i++)
        {
            Assert.True(i < 500, "The badges file never caught up.");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }
}
