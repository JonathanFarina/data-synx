using System.Globalization;
using DataSynx.Sync.State;

namespace DataSynx.Sync.CrashHelper;

/// <summary>
/// The deterministic workload of the fault-injection test: transaction <c>i</c> touches all three trees (adds node
/// <c>i</c>, renames node <c>i/2</c> on even <c>i</c>, deletes node <c>i-10</c> on every third), so a transaction applied
/// only partly, or a committed one lost, shows up as a mismatch with <see cref="Expected"/>.
/// </summary>
public static class CrashModel
{
    /// <summary>The node ID of node <paramref name="n"/>.</summary>
    public static Guid Node(long n) => new(0, 0, 0, BitConverter.GetBytes(n));

    /// <summary>The local path of node <paramref name="n"/>.</summary>
    public static string PathOf(long n) => string.Create(CultureInfo.InvariantCulture, $"d{n % 10}/f{n}");

    /// <summary>Applies transaction <paramref name="i"/>.</summary>
    public static void Apply(SyncStateTransaction tx, long i)
    {
        ArgumentNullException.ThrowIfNull(tx);
        Write(tx, i, string.Create(CultureInfo.InvariantCulture, $"n{i}"));
        if (i % 2 == 0)
        {
            Write(tx, i / 2, string.Create(CultureInfo.InvariantCulture, $"u{i}"));
        }

        if (i % 3 == 0 && i > 10)
        {
            tx.DeleteRemote(Node(i - 10));
            tx.DeleteSynced(Node(i - 10));
            tx.DeleteLocal(PathOf(i - 10));
        }
    }

    /// <summary>The names every node should have after transactions 1 to <paramref name="last"/> (absent: deleted).</summary>
    public static Dictionary<long, string> Expected(long last)
    {
        var names = new Dictionary<long, string>();
        for (var i = 1L; i <= last; i++)
        {
            names[i] = string.Create(CultureInfo.InvariantCulture, $"n{i}");
            if (i % 2 == 0)
            {
                names[i / 2] = string.Create(CultureInfo.InvariantCulture, $"u{i}");
            }

            if (i % 3 == 0 && i > 10)
            {
                names.Remove(i - 10);
            }
        }

        return names;
    }

    private static void Write(SyncStateTransaction tx, long n, string name)
    {
        // Bulky rows, so the write-ahead log grows and checkpoints happen while the writer is being killed.
        var padding = new byte[400];
        BitConverter.TryWriteBytes(padding, n);
        tx.UpsertRemote(new RemoteNode(Node(n), Node(0), NodeKind.File, name, n, 0, false, Node(n + 1_000_000), n * 10, padding[..32], n, padding, padding, padding[..32]));
        tx.UpsertSynced(new SyncedNode(Node(n), Node(0), NodeKind.File, name, Node(n + 1_000_000), n * 10, padding[..32], n, padding[..8]));
        tx.UpsertLocal(new LocalEntry(PathOf(n), LocalKind.File, padding[..8], n * 10, n, System.Text.Encoding.UTF8.GetBytes(name), Node(n))); // the name, to check
    }
}
