extern alias agent;

using DataSynx.Protocol.Agent.V1;

namespace DataSynx.Api.Tests;

/// <summary>The recent-activity list the app's tray shows (F-8.3): what synced, each way, with its full path here.</summary>
public sealed partial class SignInTests
{
    [Fact]
    public async Task The_agent_keeps_a_list_of_what_synced_newest_first()
    {
        var a = await SyncAccountAsync("activity@example.com");
        await using var laptop = await DeviceAsync(a, "laptop", withControl: true);
        await using var desktop = await DeviceAsync(a, "desktop");
        (string, ActivityKind)[] Recent(int n) =>
            [.. laptop.Control!.RecentActivity(n).Select(x => (Path.GetRelativePath(laptop.Root, x.Path).Replace('\\', '/'), x.Kind))];

        // Up: a new file and an edit.
        laptop.Write("Docs/plan.md", "v1");
        await ConvergeAsync(laptop, desktop);
        Assert.Equal([("Docs/plan.md", ActivityKind.Uploaded)], Recent(0));
        laptop.Write("Docs/plan.md", "v2, longer");
        await ConvergeAsync(laptop, desktop);
        Assert.Equal(("Docs/plan.md", ActivityKind.Uploaded), Recent(1).Single());
        Assert.Equal(2, Recent(0).Length);

        // Down: from the other device.
        desktop.Write("from-desktop.txt", "hi");
        await ConvergeAsync(desktop, laptop);
        Assert.Equal(("from-desktop.txt", ActivityKind.Downloaded), Recent(1).Single());

        // A move here, a delete here, and a delete elsewhere (into this device's local trash).
        Directory.CreateDirectory(laptop.Os("Archive"));
        await ConvergeAsync(laptop, desktop);
        File.Move(laptop.Os("Docs/plan.md"), laptop.Os("Archive/plan-final.md"));
        await ConvergeAsync(laptop, desktop);
        Assert.Equal(("Archive/plan-final.md", ActivityKind.Moved), Recent(1).Single());
        File.Delete(laptop.Os("Archive/plan-final.md"));
        await ConvergeAsync(laptop, desktop);
        Assert.Equal(("Archive/plan-final.md", ActivityKind.Deleted), Recent(1).Single());
        File.Delete(desktop.Os("from-desktop.txt"));
        await ConvergeAsync(desktop, laptop);
        Assert.Equal(("from-desktop.txt", ActivityKind.Removed), Recent(1).Single());

        var all = laptop.Control!.RecentActivity(0);
        Assert.True(all.Zip(all.Skip(1)).All(p => p.First.UnixMs >= p.Second.UnixMs), "newest first");
        Assert.All(all, x => Assert.True(Path.IsPathFullyQualified(x.Path)));
    }

    [Fact]
    public async Task The_status_says_how_much_is_left_to_transfer_each_way()
    {
        var a = await SyncAccountAsync("bytes-pending@example.com");
        await using var laptop = await DeviceAsync(a, "laptop", withControl: true);
        await using var desktop = await DeviceAsync(a, "desktop");
        var control = laptop.Control!;

        // Paused, a round plans and then waits: the status shows what's left. Up: 1000 + 2000 + 4000 bytes.
        laptop.Write("a.txt", new string('a', 1000));
        laptop.Write("b.txt", new string('b', 2000));
        laptop.Write("Sub/c.txt", new string('c', 4000));
        control.Pause();
        var round = laptop.SyncAsync();
        await Until(() => control.Status.FilesPending == 3, "the plan with 3 files to upload");
        Assert.Equal(7000UL, control.Status.BytesPending);
        control.Resume();
        await round;
        await ConvergeAsync(laptop, desktop);
        Assert.Equal(0UL, control.Status.BytesPending);

        // Down: 300 + 500 bytes from the other device.
        desktop.Write("d.txt", new string('d', 300));
        desktop.Write("e.txt", new string('e', 500));
        await ConvergeAsync(desktop);
        control.Pause();
        round = laptop.SyncAsync();
        await Until(() => control.Status.FilesPending == 2, "the plan with 2 files to download");
        Assert.Equal(800UL, control.Status.BytesPending);
        control.Resume();
        await round;
        await ConvergeAsync(laptop, desktop);
        Assert.Equal("ddd", laptop.Read("d.txt")[..3]);
    }
}
