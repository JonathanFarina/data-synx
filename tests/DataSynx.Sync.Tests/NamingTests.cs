using DataSynx.Sync.Local;
using DataSynx.Sync.Planning;
using DataSynx.Sync.State;
using Microsoft.Data.Sqlite;

namespace DataSynx.Sync.Tests;

/// <summary>Cross-platform naming, long paths and the symlink policy (F-5.10).</summary>
public sealed class NamingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dsx-names-" + Guid.NewGuid().ToString("N"));

    public NamingTests() => Directory.CreateDirectory(_dir);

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

    [Theory]
    [InlineData("Report.docx", null)]
    [InlineData("a:b.txt", "contains ':'")]
    [InlineData("what?.txt", "contains '?'")]
    [InlineData("star*", "contains '*'")]
    [InlineData("pipe|", "contains '|'")]
    [InlineData("quote\".txt", "contains '\"'")]
    [InlineData("<tag>", "contains '<'")]
    [InlineData("back\\slash", "contains '\\'")]
    [InlineData("tab\there", "contains a control character")]
    [InlineData("trailing.", "ends with a dot or a space")]
    [InlineData("trailing ", "ends with a dot or a space")]
    [InlineData("CON", "'CON' is a reserved device name")]
    [InlineData("con.txt", "'con' is a reserved device name")]
    [InlineData("Lpt9.log", "'Lpt9' is a reserved device name")]
    [InlineData("COM10", null)]
    [InlineData("CONSOLE.txt", null)]
    [InlineData("nul .txt", "'nul' is a reserved device name")]
    [InlineData(".hidden", null)]
    public void Windows_name_rules(string name, string? why) => Assert.Equal(why, NameRules.WhyNotOn(name, NamePlatform.Windows));

    [Theory]
    [InlineData(NamePlatform.MacOS)]
    [InlineData(NamePlatform.Linux)]
    public void Elsewhere_only_slashes_NULs_and_dot_names_are_impossible(NamePlatform platform)
    {
        foreach (var fine in new[] { "a:b.txt", "CON", "trailing.", "what?", "<tag>" })
        {
            Assert.Null(NameRules.WhyNotOn(fine, platform));
        }

        Assert.NotNull(NameRules.WhyNotOn("a/b", platform));
        Assert.NotNull(NameRules.WhyNotOn("nul\0", platform));
        Assert.NotNull(NameRules.WhyNotOn("..", platform));
        Assert.NotNull(NameRules.WhyNotOn(string.Empty, platform));
        Assert.Equal(NameRules.WhyNotOn("a:b", NameRules.Current) is null, NameRules.CanMaterialize("a:b"));
    }

    [Fact]
    public void Nodes_this_device_cant_hold_are_left_alone_on_both_sides_and_listed()
    {
        var root = Guid.CreateVersion7();
        var device = Guid.CreateVersion7();
        var inside = Guid.CreateVersion7();
        var colon = Guid.CreateVersion7();
        var renamed = Guid.CreateVersion7();
        var fine = Guid.CreateVersion7();
        var v = Guid.CreateVersion7();
        RemoteNode R(Guid id, Guid parent, string name, NodeKind kind = NodeKind.File) =>
            new(id, parent, kind, name, 3, 0, false, kind == NodeKind.File ? v : null, 1, kind == NodeKind.File ? [1] : null, null, [], [], []);
        RemoteNode[] remote =
        [
            new(root, null, NodeKind.Folder, null, 0, 0, false, null, null, null, null, [], [], []),
            R(device, root, "CON", NodeKind.Folder),        // new there, with something inside
            R(inside, device, "inside.txt"),
            R(colon, root, "a:b.txt"),                      // new there
            R(renamed, root, "was fine?.txt"),              // renamed there to something impossible here
            R(fine, root, "fine.txt"),
        ];
        SyncedNode[] synced = [new(renamed, root, NodeKind.File, "was fine.txt", v, 1, [1], 1000, [9])];
        LocalEntry[] local = [new("was fine.txt", LocalKind.File, [9], 1, 1000, [1], renamed)];
        var options = new PlannerOptions("PC", new DateOnly(2026, 11, 22), Guid.CreateVersion7) { CanMaterialize = n => NameRules.WhyNotOn(n, NamePlatform.Windows) is null };

        var plan = SyncPlanner.Plan(new SyncSnapshot(root, remote, synced, local), options);

        Assert.Equal(["CON", "a:b.txt", "was fine?.txt"], plan.Unmaterializable);
        Assert.Empty(plan.Remote); // nothing deleted or renamed there because it isn't here
        var download = Assert.Single(plan.Local);
        Assert.Equal(("fine.txt", fine), (Assert.IsType<DownloadFile>(download).Path, ((DownloadFile)download).Node));
        Assert.Contains("was fine.txt", plan.Pending); // kept here as it was

        // On a device that can hold them, they're all synced.
        var anywhere = SyncPlanner.Plan(new SyncSnapshot(root, remote, synced, local), options with { CanMaterialize = _ => true });
        Assert.Empty(anywhere.Unmaterializable);
        Assert.Contains(anywhere.Local, op => op is DownloadFile d && d.Path == "CON/inside.txt");
        Assert.Contains(anywhere.Local, op => op is MoveLocal m && m.To == "was fine?.txt");
    }

    [Fact]
    public async Task Paths_past_260_characters_scan_identify_and_settle()
    {
        var root = Path.Combine(_dir, "root");
        var relative = string.Join('/', Enumerable.Range(0, 12).Select(i => $"folder-number-{i:D2}-with-a-long-name")) + "/file.txt";
        var os = LocalNames.ToOsPath(root, relative);
        Assert.True(os.Length > 300);
        Directory.CreateDirectory(Path.GetDirectoryName(os)!);
        await File.WriteAllTextAsync(os, "deep", Ct);
        File.SetLastWriteTimeUtc(os, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.NotNull(FileIdentity.Of(os));
        using var state = SyncStateDb.Open(Path.Combine(_dir, "long.db"), Guid.CreateVersion7());
        new LocalScanner(state, root).ScanAll(Ct);
        Assert.Equal(FileIdentity.Of(os), state.GetLocal(relative)!.FileId);
        var settled = await new FileSettler(root).SettleAsync(relative, Ct);
        Assert.Equal(SettleOutcome.Settled, settled.Outcome);
        Assert.True(FileSettler.Record(state, settled));
    }

    [Fact]
    public void Long_Windows_paths_get_the_extended_prefix_for_direct_calls()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Win32 paths.");
        }

        var shortPath = Path.Combine(_dir, "a.txt");
        Assert.Equal(Path.GetFullPath(shortPath), FileIdentity.Win32Path(shortPath));
        var longPath = Path.Combine(_dir, new string('x', 300));
        Assert.StartsWith(@"\\?\", FileIdentity.Win32Path(longPath), StringComparison.Ordinal);
        Assert.Equal(@"\\?\UNC\server\share\" + new string('y', 300), FileIdentity.Win32Path(@"\\server\share\" + new string('y', 300)));
    }
}
