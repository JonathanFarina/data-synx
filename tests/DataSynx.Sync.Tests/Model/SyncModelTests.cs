using System.Globalization;

namespace DataSynx.Sync.Tests.Model;

/// <summary>
/// The F-5.4 criterion: random operation sequences on two replicas, interleaved with sync rounds (and with users acting
/// mid-round), always converge, with no data loss. Converged means both sync roots match the server's live tree exactly.
/// No data loss means every content a user wrote is still in the server's live tree unless a user deleted or overwrote
/// it having seen it (on any device) — a sync decision alone never removes it.
/// </summary>
public sealed class SyncModelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dsx-model-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    public static TheoryData<int> Seeds()
    {
        var count = int.TryParse(Environment.GetEnvironmentVariable("DSX_MODEL_SEEDS"), CultureInfo.InvariantCulture, out var n) ? n : 12;
        var data = new TheoryData<int>();
        for (var i = 1; i <= count; i++)
        {
            data.Add(i * 7919);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task Random_operations_on_two_replicas_converge_without_losing_data(int seed)
    {
        var dir = Path.Combine(_dir, seed.ToString(CultureInfo.InvariantCulture));
        var server = new FakeServer();
        using var a = new Replica(dir, "A", server);
        using var b = new Replica(dir, "B", server);
        var world = new World(new Random(seed));
        Replica[] replicas = [a, b];

        for (var step = 0; step < 150; step++)
        {
            var r = replicas[world.Random.Next(2)];
            var roll = world.Random.Next(100);
            if (roll < 55)
            {
                world.Act(r);
            }
            else if (roll < 70)
            {
                var other = r == a ? b : a;
                await r.SyncAsync(() => world.Act(other)); // the other device acts while this one is mid-round
            }
            else
            {
                await r.SyncAsync(world.Random.Next(4) == 0 ? () => world.Act(r) : null);
            }
        }

        // Quiet: sync until neither side has anything left to do.
        var quietRounds = 0;
        for (var round = 0; round < 40 && quietRounds < 2; round++)
        {
            var busyA = await a.SyncAsync();
            var busyB = await b.SyncAsync();
            quietRounds = busyA || busyB ? 0 : quietRounds + 1;
        }

        var log = string.Join('\n', a.Log.Concat(b.Log).TakeLast(40).Concat(["--- users:"]).Concat(world.Log.TakeLast(40)));
        Assert.True(quietRounds >= 2, $"Still busy after 40 rounds (seed {seed}).\n{log}");

        var expected = server.Tree();
        Assert.True(Same(expected, a.Tree()), $"A doesn't match the server (seed {seed}).\nserver: {Show(expected)}\nA: {Show(a.Tree())}\n{log}");
        Assert.True(Same(expected, b.Tree()), $"B doesn't match the server (seed {seed}).\nserver: {Show(expected)}\nB: {Show(b.Tree())}\n{log}");

        // Every conflict recorded names a conflicted copy (or a renamed clash) made by the device that recorded it.
        foreach (var r in replicas)
        {
            Assert.All(r.State.Conflicts(), c => Assert.Contains($"({r.Name} conflicted copy", c.CopyPath, StringComparison.Ordinal));
        }

        var live = expected.Values.Where(v => v is not null).ToHashSet();
        var lost = world.Written.Except(world.Superseded).Where(c => !live.Contains(c)).ToList();
        Assert.True(lost.Count == 0, $"Lost {string.Join(", ", lost)} (seed {seed}).\nserver: {Show(expected)}\n{log}");
    }

    private static bool Same(SortedDictionary<string, string?> x, SortedDictionary<string, string?> y) =>
        x.Count == y.Count && x.All(kv => y.TryGetValue(kv.Key, out var v) && v == kv.Value);

    private static string Show(SortedDictionary<string, string?> tree) => string.Join(", ", tree.Select(kv => kv.Value is null ? kv.Key + "/" : $"{kv.Key}={kv.Value}"));

    /// <summary>The users: random file operations, and what they wrote and saw go.</summary>
    private sealed class World(Random random)
    {
        private static readonly string[] FileNames = ["a.txt", "b.txt", "A.txt", "notes.md", "c"];
        private static readonly string[] FolderNames = ["F", "G", "f", "Docs"];
        private int _counter;
        private long _clock = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();

        public Random Random { get; } = random;

        public HashSet<string> Written { get; } = [];

        public HashSet<string> Superseded { get; } = [];

        public List<string> Log { get; } = [];

        public void Act(Replica r)
        {
            var trash = Path.Combine(r.Root, DataSynx.Sync.Local.LocalTrash.FolderName);
            var folders = new List<string> { r.Root };
            folders.AddRange(Directory.EnumerateDirectories(r.Root, "*", SearchOption.AllDirectories).Where(d => !d.StartsWith(trash, StringComparison.Ordinal)));
            var files = Directory.EnumerateFiles(r.Root, "*", SearchOption.AllDirectories).Where(f => !f.StartsWith(trash, StringComparison.Ordinal)).ToList();
            switch (Random.Next(10))
            {
                case 0 or 1 or 2:
                {
                    var path = Path.Combine(Pick(folders), Pick(FileNames));
                    if (Directory.Exists(path))
                    {
                        return;
                    }

                    if (File.Exists(path))
                    {
                        Superseded.Add(File.ReadAllText(path));
                    }

                    Write(r, path);
                    break;
                }

                case 3 or 4 when files.Count > 0:
                {
                    var path = Pick(files);
                    Superseded.Add(File.ReadAllText(path));
                    Write(r, path);
                    break;
                }

                case 5 when files.Count > 0:
                {
                    var path = Pick(files);
                    Superseded.Add(File.ReadAllText(path));
                    File.Delete(path);
                    Log.Add($"{r.Name}: delete {Rel(r, path)}");
                    break;
                }

                case 6:
                {
                    var path = Path.Combine(Pick(folders), Pick(FolderNames));
                    if (!File.Exists(path))
                    {
                        Directory.CreateDirectory(path);
                        Log.Add($"{r.Name}: mkdir {Rel(r, path)}");
                    }

                    break;
                }

                case 7 when folders.Count > 1:
                {
                    var path = Pick(folders.Skip(1).ToList());
                    foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                    {
                        Superseded.Add(File.ReadAllText(f));
                    }

                    Directory.Delete(path, recursive: true);
                    Log.Add($"{r.Name}: rmdir {Rel(r, path)}");
                    break;
                }

                case 8 or 9:
                {
                    var all = files.Concat(folders.Skip(1)).ToList();
                    if (all.Count == 0)
                    {
                        return;
                    }

                    var from = Pick(all);
                    var isFolder = Directory.Exists(from);
                    var into = Pick(folders);
                    if (isFolder && (into + Path.DirectorySeparatorChar).StartsWith(from + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    {
                        return; // not into itself
                    }

                    var to = Path.Combine(into, isFolder ? Pick(FolderNames) : Pick(FileNames));
                    if (File.Exists(to) || Directory.Exists(to))
                    {
                        return;
                    }

                    if (isFolder)
                    {
                        Directory.Move(from, to);
                    }
                    else
                    {
                        File.Move(from, to);
                    }

                    Log.Add($"{r.Name}: move {Rel(r, from)} -> {Rel(r, to)}");
                    break;
                }
            }
        }

        private void Write(Replica r, string path)
        {
            var content = $"{r.Name}{++_counter}";
            File.WriteAllText(path, content); // UTF-8 without a BOM
            File.SetLastWriteTimeUtc(path, DateTimeOffset.FromUnixTimeSeconds(++_clock).UtcDateTime); // every edit is visible to the scanner
            Written.Add(content);
            Log.Add($"{r.Name}: write {Rel(r, path)}={content}");
        }

        private T Pick<T>(IReadOnlyList<T> items) => items[Random.Next(items.Count)];

        private static string Rel(Replica r, string path) => Path.GetRelativePath(r.Root, path).Replace(Path.DirectorySeparatorChar, '/');
    }
}
