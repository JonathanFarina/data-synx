using DataSynx.Sync.State;

namespace DataSynx.Sync.Planning;

/// <summary>Mass-delete guard settings (sync-and-transfer.md §1.7).</summary>
public sealed record MassDeleteOptions
{
    /// <summary>More files than this deleted at once needs the user's go-ahead.</summary>
    public int MaxFiles { get; init; } = 1000;

    /// <summary>More than this share of the namespace's files deleted at once needs it too...</summary>
    public double MaxFraction { get; init; } = 0.25;

    /// <summary>...once at least this many files would go (deleting one of two files isn't a mass delete).</summary>
    public int FractionFloor { get; init; } = 50;
}

/// <summary>What the guard found.</summary>
/// <param name="Files">Files the plan's remote deletes would take (with everything inside deleted folders).</param>
/// <param name="Total">Files in the namespace.</param>
/// <param name="NeedsConfirmation">Sync should pause and ask the user before going ahead.</param>
public sealed record MassDeleteVerdict(long Files, long Total, bool NeedsConfirmation);

/// <summary>
/// The mass-delete guard (sync-and-transfer.md §1.7): if the deletes a plan would carry to the server add up to more
/// than 1,000 files, or more than 25% of the namespace (from 50 files up), sync pauses and the user is asked. It protects
/// against an unmounted drive, an emptied folder or a script gone wrong; the server's trash would keep the files, but
/// every other device would delete its copies in the meantime.
/// </summary>
public static class MassDeleteGuard
{
    /// <summary>Weighs a plan's remote deletes against the namespace.</summary>
    public static MassDeleteVerdict Check(SyncPlan plan, SyncSnapshot snapshot, MassDeleteOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(snapshot);
        var o = options ?? new MassDeleteOptions();
        var live = snapshot.Remote.Where(r => !r.Deleted).ToList();
        var children = live.Where(r => r.ParentId is not null).GroupBy(r => r.ParentId!.Value).ToDictionary(g => g.Key, g => g.ToList());
        var byId = live.ToDictionary(r => r.NodeId);
        var total = live.LongCount(r => r.Kind == NodeKind.File);

        long files = 0;
        var counted = new HashSet<Guid>();
        foreach (var delete in plan.Remote.OfType<DeleteRemote>())
        {
            files += Count(delete.Node);
        }

        var needs = files > o.MaxFiles || (files >= o.FractionFloor && total > 0 && files > total * o.MaxFraction);
        return new MassDeleteVerdict(files, total, needs);

        long Count(Guid id)
        {
            if (!counted.Add(id) || !byId.TryGetValue(id, out var node))
            {
                return 0;
            }

            var n = node.Kind == NodeKind.File ? 1L : 0L;
            foreach (var child in children.GetValueOrDefault(id) ?? [])
            {
                n += Count(child.NodeId);
            }

            return n;
        }
    }
}
