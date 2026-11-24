extern alias agent;

using Grpc.Core;
using AgentV1 = DataSynx.Protocol.Agent.V1;

namespace DataSynx.Api.Tests;

/// <summary>Version history and the account's trash from the agent, for the app (F-8.5), against the real API.</summary>
public sealed partial class SignInTests
{
    [Fact]
    public async Task A_files_versions_are_listed_and_an_old_one_restored_in_place_or_as_a_copy()
    {
        var a = await SyncAccountAsync("versions-app@example.com");
        await using var laptop = await DeviceAsync(a, "laptop");
        await using var other = await DeviceAsync(a, "other");
        var engine = laptop.Engine;
        foreach (var text in new[] { "one", "two, longer", "three" })
        {
            laptop.Write("Docs/a.txt", text);
            await ConvergeAsync(laptop, other);
        }

        var versions = await engine.ListVersionsAsync("Docs/a.txt", Ct);
        Assert.Equal(3, versions.Count);
        Assert.Equal([true, false, false], versions.Select(v => v.Current));
        Assert.All(versions, v => Assert.True(v.ByMe));
        Assert.Equal([5UL, 11UL, 3UL], versions.Select(v => v.Size)); // newest first
        var first = new Guid(versions[^1].VersionId.Span, bigEndian: true);
        var second = new Guid(versions[1].VersionId.Span, bigEndian: true);

        // In place: the old content comes back here and, as a new version, everywhere.
        Assert.Equal("Docs/a.txt", await engine.RestoreVersionAsync("Docs/a.txt", first, asCopy: false, Ct));
        Assert.Equal("one", laptop.Read("Docs/a.txt"));
        await ConvergeAsync(laptop, other);
        Assert.Equal("one", other.Read("Docs/a.txt"));
        Assert.Equal(4, (await engine.ListVersionsAsync("Docs/a.txt", Ct)).Count);

        // Changed here and not synced yet: the restored version goes beside it, and the edit is kept.
        laptop.Write("Docs/a.txt", "an edit in progress");
        var copy = await engine.RestoreVersionAsync("Docs/a.txt", second, asCopy: false, Ct);
        Assert.Matches(@"^Docs/a \(restored \d{4}-\d\d-\d\d \d{4}\)\.txt$", copy);
        Assert.Equal("two, longer", laptop.Read(copy));
        Assert.Equal("an edit in progress", laptop.Read("Docs/a.txt"));

        // Seen here but not uploaded yet (offline): still an edit to keep, so again a copy.
        await ConvergeAsync(laptop, other);
        laptop.Write("Docs/a.txt", "an offline edit");
        laptop.Net.Offline = true;
        await Assert.ThrowsAnyAsync<Exception>(() => laptop.SyncAsync()); // scanned, then couldn't reach the server
        laptop.Net.Offline = false;
        var offlineCopy = await engine.RestoreVersionAsync("Docs/a.txt", first, asCopy: false, Ct);
        Assert.NotEqual("Docs/a.txt", offlineCopy);
        Assert.Equal("an offline edit", laptop.Read("Docs/a.txt"));
        File.Delete(laptop.Os(offlineCopy));

        // Asked for a copy: always beside it, with a new name.
        await ConvergeAsync(laptop, other);
        var asked = await engine.RestoreVersionAsync("Docs/a.txt", first, asCopy: true, Ct);
        Assert.NotEqual(copy, asked);
        Assert.Equal("one", laptop.Read(asked));
        await ConvergeAsync(laptop, other);
        Assert.Equal("one", other.Read(asked));
        Assert.Equal("an offline edit", other.Read("Docs/a.txt"));

        // Refused: an unknown version, and something that isn't a synced file.
        var unknown = await Assert.ThrowsAsync<RpcException>(() => engine.RestoreVersionAsync("Docs/a.txt", Guid.CreateVersion7(), false, Ct));
        Assert.Equal((StatusCode.NotFound, "That version isn't in the file's history (any more)."), (unknown.StatusCode, unknown.Status.Detail));
        Assert.Equal(StatusCode.FailedPrecondition, (await Assert.ThrowsAsync<RpcException>(() => engine.ListVersionsAsync("Docs", Ct))).StatusCode);
        Assert.Equal(StatusCode.FailedPrecondition, (await Assert.ThrowsAsync<RpcException>(() => engine.ListVersionsAsync("nowhere.txt", Ct))).StatusCode);
    }

    [Fact]
    public async Task The_accounts_trash_is_listed_with_paths_restored_and_emptied()
    {
        var a = await SyncAccountAsync("trash-app@example.com");
        await using var laptop = await DeviceAsync(a, "laptop");
        await using var other = await DeviceAsync(a, "other");
        laptop.Write("Docs/b.txt", "bee");
        laptop.Write("Old/Inner/c.txt", "sea");
        laptop.Write("gone.txt", "for good");
        laptop.Write("d.txt", "first d");
        await ConvergeAsync(laptop, other);
        var engine = laptop.Engine;
        Assert.Empty(await engine.ListServerTrashAsync(Ct));

        File.Delete(laptop.Os("Docs/b.txt"));
        Directory.Delete(laptop.Os("Old"), recursive: true);
        File.Delete(laptop.Os("gone.txt"));
        File.Delete(laptop.Os("d.txt"));
        await ConvergeAsync(laptop, other);
        var trash = await engine.ListServerTrashAsync(Ct);
        Assert.Equal(["Docs/b.txt", "Old", "d.txt", "gone.txt"], trash.Select(t => t.Path).Order(StringComparer.Ordinal)); // a deleted folder's contents come with it
        var b = trash.Single(t => t.Path == "Docs/b.txt");
        Assert.Equal((false, 3UL), (b.Folder, b.Size));
        Assert.True(trash.Single(t => t.Path == "Old").Folder);
        Assert.All(trash, t => Assert.True(t.DeletedUnixSeconds > 0));
        Guid Id(string path) => new(trash.Single(t => t.Path == path).NodeId.Span, bigEndian: true);

        // Restored: back here and at the other device, with what was inside.
        await engine.RestoreFromServerTrashAsync([Id("Docs/b.txt"), Id("Old")], Ct);
        await ConvergeAsync(laptop, other);
        Assert.Equal(("bee", "sea"), (laptop.Read("Docs/b.txt"), laptop.Read("Old/Inner/c.txt")));
        Assert.Equal(("bee", "sea"), (other.Read("Docs/b.txt"), other.Read("Old/Inner/c.txt")));

        // Its name is taken meanwhile: refused with the reason, nothing changes.
        laptop.Write("d.txt", "a new d");
        await ConvergeAsync(laptop, other);
        var taken = await Assert.ThrowsAsync<RpcException>(() => engine.RestoreFromServerTrashAsync([Id("d.txt")], Ct));
        Assert.Contains("with that name", taken.Status.Detail, StringComparison.Ordinal);
        Assert.Equal("a new d", laptop.Read("d.txt"));

        // Emptied for good: no longer listed or restorable.
        await engine.PurgeFromServerTrashAsync([Id("gone.txt")], Ct);
        Assert.DoesNotContain(await engine.ListServerTrashAsync(Ct), t => t.Path == "gone.txt");
        Assert.Equal(StatusCode.NotFound, (await Assert.ThrowsAsync<RpcException>(() => engine.RestoreFromServerTrashAsync([Id("gone.txt")], Ct))).StatusCode);
        Assert.Equal(StatusCode.InvalidArgument, (await Assert.ThrowsAsync<RpcException>(() => engine.PurgeFromServerTrashAsync([], Ct))).StatusCode);
    }
}
