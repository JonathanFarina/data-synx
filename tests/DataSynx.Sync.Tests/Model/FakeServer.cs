using DataSynx.Core.Crypto;
using DataSynx.Core.Text;
using DataSynx.Sync.Planning;
using DataSynx.Sync.State;

namespace DataSynx.Sync.Tests.Model;

/// <summary>
/// An in-memory namespace with the server's commit rules (NamespaceCommitter): operations applied in order, all or
/// nothing; each operation gets its own journal position, so a node's <c>base_seq</c> must match exactly; live names are
/// unique per folder by their index form; no cycles; deletes take the subtree to trash.
/// </summary>
internal sealed class FakeServer
{
    private sealed record Node(Guid Id, Guid? Parent, NodeKind Kind, string? Name, long Seq, bool Deleted, Guid? Version, byte[]? Hash, long? Size);

    private Dictionary<Guid, Node> _nodes = [];
    private readonly Dictionary<Guid, byte[]> _contents = [];
    private long _seq;

    public FakeServer()
    {
        RootId = Guid.CreateVersion7();
        _nodes[RootId] = new Node(RootId, null, NodeKind.Folder, null, 0, false, null, null, null);
    }

    public Guid RootId { get; }

    public long Head => _seq;

    /// <summary>One operation as committed, with the content of a new version.</summary>
    public sealed record Op(RemoteOp Plan, byte[]? Content);

    /// <summary>Applies a commit. Returns the touched nodes, or null (with the reason) if any operation conflicts.</summary>
    public (IReadOnlyList<RemoteNode>? Touched, string? Conflict) Commit(IReadOnlyList<Op> ops)
    {
        var work = new Dictionary<Guid, Node>(_nodes);
        var seq = _seq;
        var touched = new List<Guid>();
        var contents = new Dictionary<Guid, byte[]>();
        foreach (var (plan, content) in ops)
        {
            seq++;
            var reason = plan switch
            {
                CreateRemoteFolder c => Create(c.Node, c.Parent, c.Name, NodeKind.Folder, null),
                CreateRemoteFile c => Create(c.Node, c.Parent, c.Name, NodeKind.File, content),
                UpdateRemoteFile u => Update(u, content),
                MoveRemote m => Move(m),
                DeleteRemote d => Delete(d),
                _ => "unknown op",
            };
            if (reason is not null)
            {
                return (null, $"{plan.GetType().Name} {plan.Node}: {reason}");
            }

            touched.Add(plan.Node);
        }

        _nodes = work;
        _seq = seq;
        foreach (var (k, v) in contents)
        {
            _contents[k] = v;
        }

        return (touched.Distinct().Select(id => ToRemote(_nodes[id])).ToList(), null);

        string? Create(Guid id, Guid parent, string name, NodeKind kind, byte[]? data)
        {
            if (work.ContainsKey(id))
            {
                return "already exists";
            }

            if ((ParentProblem(parent) ?? NameProblem(parent, name, id)) is { } p)
            {
                return p;
            }

            var version = kind == NodeKind.File ? Guid.CreateVersion7() : (Guid?)null;
            if (data is not null)
            {
                contents[version!.Value] = data;
            }

            work[id] = new Node(id, parent, kind, name, seq, false, version, data is null ? null : Hash(data), data?.LongLength);
            return null;
        }

        string? Update(UpdateRemoteFile u, byte[]? data)
        {
            if (!work.TryGetValue(u.Node, out var n) || n.Deleted || n.Kind != NodeKind.File)
            {
                return "node missing";
            }

            if (n.Seq != u.BaseSeq)
            {
                return "changed";
            }

            var version = Guid.CreateVersion7();
            contents[version] = data!;
            work[u.Node] = n with { Seq = seq, Version = version, Hash = Hash(data!), Size = data!.LongLength };
            return null;
        }

        string? Move(MoveRemote m)
        {
            if (!work.TryGetValue(m.Node, out var n) || n.Deleted || n.Parent is null)
            {
                return "node missing";
            }

            if (n.Seq != m.BaseSeq)
            {
                return "changed";
            }

            if ((ParentProblem(m.Parent) ?? NameProblem(m.Parent, m.Name, m.Node)) is { } p)
            {
                return p;
            }

            for (Guid? up = m.Parent; up is { } u; up = work[u].Parent)
            {
                if (u == m.Node)
                {
                    return "cycle";
                }
            }

            work[m.Node] = n with { Parent = m.Parent, Name = m.Name, Seq = seq };
            return null;
        }

        string? Delete(DeleteRemote d)
        {
            if (!work.TryGetValue(d.Node, out var n) || n.Deleted || n.Parent is null)
            {
                return "node missing";
            }

            if (n.Seq != d.BaseSeq)
            {
                return "changed";
            }

            var doomed = new HashSet<Guid> { d.Node };
            bool grew;
            do
            {
                grew = false;
                foreach (var x in work.Values)
                {
                    if (!x.Deleted && x.Parent is { } p && doomed.Contains(p) && doomed.Add(x.Id))
                    {
                        grew = true;
                    }
                }
            }
            while (grew);

            foreach (var id in doomed)
            {
                work[id] = work[id] with { Deleted = true, Seq = id == d.Node ? seq : work[id].Seq };
            }

            return null;
        }

        string? ParentProblem(Guid parent) =>
            work.TryGetValue(parent, out var p) && !p.Deleted && p.Kind == NodeKind.Folder ? null : "parent missing";

        string? NameProblem(Guid parent, string name, Guid self)
        {
            var key = NodeNames.IndexForm(name);
            return work.Values.Any(x => !x.Deleted && x.Parent == parent && x.Id != self && NodeNames.IndexForm(x.Name!) == key) ? "name taken" : null;
        }
    }

    /// <summary>Every live node (the root included), as the change feed would give them.</summary>
    public IReadOnlyList<RemoteNode> Live() => [.. _nodes.Values.Where(n => !n.Deleted).Select(ToRemote)];

    public byte[] Content(Guid version) => _contents[version];

    /// <summary>The live tree as paths: folders map to null, files to their content.</summary>
    public SortedDictionary<string, string?> Tree()
    {
        var tree = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        foreach (var n in _nodes.Values.Where(n => !n.Deleted && n.Parent is not null))
        {
            tree[PathOf(n)] = n.Kind == NodeKind.File ? System.Text.Encoding.UTF8.GetString(_contents[n.Version!.Value]) : null;
        }

        return tree;

        string PathOf(Node n) => n.Parent == RootId ? n.Name! : PathOf(_nodes[n.Parent!.Value]) + "/" + n.Name;
    }

    private static byte[] Hash(byte[] data) => Blake3Hashing.Hash(data).AsSpan().ToArray();

    private static RemoteNode ToRemote(Node n) =>
        new(n.Id, n.Parent, n.Kind, n.Name, n.Seq, 0, n.Deleted, n.Version, n.Size, n.Hash, null, [], [], []);
}
