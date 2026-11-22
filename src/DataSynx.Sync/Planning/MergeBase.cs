using DataSynx.Sync.State;

namespace DataSynx.Sync.Planning;

/// <summary>
/// Moves the merge base (the Synced tree) forward. A plan's agreements, and after each operation the node it touched:
/// as soon as Local and Remote agree on a node, that's its new merge base, so a later change on either side is measured
/// against what both last had (not against something older, which would look like a conflict).
/// </summary>
public static class MergeBase
{
    /// <summary>Records a plan's links, agreements and forgotten nodes (one transaction).</summary>
    public static void Apply(SyncStateDb state, SyncPlan plan)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(plan);
        using var tx = state.Begin();
        foreach (var link in plan.Links)
        {
            if (state.GetLocal(link.Path) is { } entry)
            {
                tx.UpsertLocal(entry with { NodeId = link.Node });
            }
        }

        foreach (var agreed in plan.Agreed)
        {
            tx.UpsertSynced(agreed);
        }

        foreach (var node in plan.Forgotten)
        {
            tx.DeleteSynced(node);
        }

        tx.Commit();
    }

    /// <summary>Brings one node's merge base up to date with its Local and Remote state (one transaction).</summary>
    public static void Reconcile(SyncStateDb state, Guid rootId, Guid node)
    {
        ArgumentNullException.ThrowIfNull(state);
        using var tx = state.Begin();
        var local = state.LocalByNode(node);
        Guid? parent = local?.ParentPath switch
        {
            null => null,
            "" => rootId,
            var path => state.GetLocal(path)?.NodeId,
        };
        var (agreed, forget) = SyncPlanner.Agreement(local, parent, state.GetRemote(node), state.GetSynced(node));
        if (agreed is not null)
        {
            tx.UpsertSynced(agreed);
        }
        else if (forget)
        {
            tx.DeleteSynced(node);
        }

        tx.Commit();
    }
}
