using System.Globalization;
using DataSynx.Core.Text;
using DataSynx.Sync.State;

namespace DataSynx.Sync.Planning;

/// <summary>
/// The planner (sync-and-transfer.md §1.2): diffs Local against Synced and Remote against Synced, node by node, and
/// works out the merged tree both sides should end up with, then the operations that get each side there. It holds no
/// state of its own: after a crash or a failed commit it's simply run again on the three trees.
/// </summary>
/// <remarks>
/// <para>Per node: a change on one side only is carried to the other; the same change on both is adopted; different
/// content changes keep both versions (the remote one keeps the name, the local one becomes a conflicted copy); a delete
/// against an edit keeps the edit; when both sides moved a node, the remote placement wins (names are never lost, only
/// placements). A folder that one side deleted survives if anything inside it has to (an edit, a new file, something
/// unsynced). Moves that would make a cycle fall back to the remote placement; names that collide (case-insensitively,
/// as the server compares them) are resolved by renaming the local side to a conflicted copy.</para>
/// <para>Safety (sync-and-transfer.md §1.7): local content the server doesn't have is never deleted or overwritten. A
/// local delete or overwrite is only planned for a file whose content is the merge base's, and each local operation
/// carries what it expects to find, so a change made since the plan was made is never lost.</para>
/// </remarks>
public static class SyncPlanner
{
    /// <summary>The prefix of temporary names used while moving things around (ignored by the scanner).</summary>
    public const string TempPrefix = ".dsx-move-";

    /// <summary>Plans one round of sync.</summary>
    public static SyncPlan Plan(SyncSnapshot snapshot, PlannerOptions options)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(options);
        return new Run(snapshot, options).Plan();
    }

    /// <summary>
    /// What the merge base should say about a node, given its Local entry (with the node of its parent folder) and its
    /// Remote state: the agreed state if both sides agree, or <c>Forget</c> if it's gone from both. Used after each
    /// operation, so the merge base moves forward as soon as the two sides agree.
    /// </summary>
    public static (SyncedNode? Agreed, bool Forget) Agreement(LocalEntry? local, Guid? localParent, RemoteNode? remote, SyncedNode? synced)
    {
        if (remote is null or { Deleted: true })
        {
            return (null, local is null && synced is not null);
        }

        if (local is null || localParent is null || local.Dirty || !Compatible(local.Kind, remote.Kind)
            || localParent != remote.ParentId || local.Path[(local.Path.LastIndexOf('/') + 1)..] != remote.Name)
        {
            return (null, false);
        }

        if (remote.Kind == NodeKind.File && !SameContent(local, remote, synced))
        {
            return (null, false);
        }

        var agreed = new SyncedNode(remote.NodeId, remote.ParentId, remote.Kind, remote.Name, remote.VersionId, remote.Size, remote.ContentHash,
            remote.Kind == NodeKind.File ? local.ModifiedAt : null, local.FileId);
        return (agreed, false);
    }

    private static bool Compatible(LocalKind local, NodeKind? node) =>
        node is null || (local == LocalKind.Folder && node is NodeKind.Folder or NodeKind.Mount) || (local == LocalKind.File && node == NodeKind.File);

    private static bool SameBytes(byte[]? a, byte[]? b) => a is not null && b is not null && a.AsSpan().SequenceEqual(b);

    private static bool SameMeta(LocalEntry l, SyncedNode s) =>
        l.Size == s.Size && l.ModifiedAt == s.ModifiedAt && (l.FileId ?? []).AsSpan().SequenceEqual(s.FileId ?? []);

    /// <summary>Whether the local file holds the remote version's content.</summary>
    private static bool SameContent(LocalEntry l, RemoteNode r, SyncedNode? s) =>
        SameBytes(l.ContentHash, r.ContentHash) || (l.ContentHash is null && s is not null && SameMeta(l, s) && s.VersionId == r.VersionId);

    private static string NameOf(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static int Depth(string path) => path.Length == 0 ? 0 : path.Count(c => c == '/') + 1;

    private enum Change
    {
        Same,
        Changed,
        Unknown,
    }

    private sealed class Item(Guid id)
    {
        public Guid Id { get; } = id;
        public RemoteNode? R { get; set; }
        public SyncedNode? S { get; set; }
        public LocalEntry? L { get; set; }
        public Guid LParent { get; set; }
        public string LName { get; set; } = string.Empty;
        public NodeKind Kind { get; set; } = NodeKind.File;

        // The target: whether it exists, where, and where a file's content comes from.
        public bool Exists { get; set; }
        public Guid TParent { get; set; }
        public string TName { get; set; } = string.Empty;
        public bool ContentLocal { get; set; }
        public bool Frozen { get; set; }

        /// <summary>For a conflicted copy: the name it's a copy of.</summary>
        public string? CopyOf { get; set; }

        /// <summary>Renamed because its name clashed with another node's.</summary>
        public bool Renamed { get; set; }

        /// <summary>In a folder excluded from this device, and not (or no longer) kept here: no operations either way.</summary>
        public bool Excluded { get; set; }

        /// <summary>Absent unless something inside has to survive.</summary>
        public bool Candidate { get; set; }

        public bool IsFolder => Kind is NodeKind.Folder or NodeKind.Mount;
    }

    private sealed class Run(SyncSnapshot snapshot, PlannerOptions options)
    {
        private readonly Guid _root = snapshot.RootId;
        private readonly Dictionary<Guid, Item> _items = [];
        private readonly Dictionary<Guid, Guid> _replaced = [];
        private readonly List<LocalLink> _links = [];
        private readonly List<string> _pending = [];
        private readonly List<Guid> _keepAlive = [];
        private readonly Dictionary<Guid, string> _paths = [];

        public SyncPlan Plan()
        {
            Load();
            Exclude();
            foreach (var item in _items.Values.Where(i => !i.Excluded).OrderBy(i => i.Id).ToList())
            {
                Classify(item);
            }

            foreach (var item in _items.Values.Where(i => i.Excluded && i.L is null))
            {
                // Holds its name (a new local item with the same name is renamed), but nothing happens to it.
                Freeze(item);
            }

            KeepNeeded();
            BreakCycles();
            ResolveCollisions();
            var unmaterializable = LeaveUnmaterializable();
            var agreed = new List<SyncedNode>();
            var forgotten = new List<Guid>();
            Agreements(agreed, forgotten);
            var local = LocalOps();
            var remote = RemoteOps();
            return new SyncPlan(_links, agreed, forgotten, local, remote, _pending) { Conflicts = PlannedConflicts(), Unmaterializable = unmaterializable };
        }

        private Item Get(Guid id)
        {
            if (!_items.TryGetValue(id, out var item))
            {
                _items[id] = item = new Item(id);
            }

            return item;
        }

        private Guid Map(Guid id)
        {
            while (_replaced.TryGetValue(id, out var to))
            {
                id = to;
            }

            return id;
        }

        // ---- loading ----

        private void Load()
        {
            foreach (var r in snapshot.Remote)
            {
                if (r.NodeId != _root && !r.Deleted && r.ParentId is not null)
                {
                    var item = Get(r.NodeId);
                    item.R = r;
                    item.Kind = r.Kind;
                }
            }

            foreach (var s in snapshot.Synced)
            {
                if (s.NodeId != _root)
                {
                    var item = Get(s.NodeId);
                    item.S = s;
                    item.Kind = s.Kind;
                }
            }

            // Local entries, parents first. A file identity seen in the merge base on an unlinked entry is that node moved.
            var entries = snapshot.Local.Where(e => e.Path.Length > 0).OrderBy(e => Depth(e.Path)).ThenBy(e => e.Path, StringComparer.Ordinal).ToList();
            var linked = entries.Where(e => e.NodeId is not null).Select(e => e.NodeId!.Value).ToHashSet();
            var byFileId = snapshot.Synced.Where(s => s.FileId is { Length: > 0 } && s.NodeId != _root)
                .GroupBy(s => Convert.ToHexString(s.FileId!)).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single());
            var claimed = new HashSet<Guid>();
            var idOfPath = new Dictionary<string, Guid>(StringComparer.Ordinal) { [string.Empty] = _root };
            foreach (var e in entries)
            {
                if (!idOfPath.TryGetValue(e.ParentPath!, out var parent))
                {
                    _pending.Add(e.Path); // inside something left alone
                    continue;
                }

                if (e.Kind == LocalKind.Unsupported || e.Dirty)
                {
                    // Left alone, and so is whatever node it was, and its folder stays.
                    _pending.Add(e.Path);
                    _keepAlive.Add(parent);
                    if (e.NodeId is { } frozenNode && _items.TryGetValue(frozenNode, out var frozen))
                    {
                        frozen.Frozen = true;
                    }

                    continue;
                }

                Guid id;
                var known = e.NodeId is { } n && _items.TryGetValue(n, out var linkedItem) ? linkedItem : null;
                if (e.NodeId is { } node && !claimed.Contains(node) && Compatible(e.Kind, known?.S?.Kind ?? known?.R?.Kind))
                {
                    id = node;
                }
                else if (e.NodeId is null && e.FileId is { Length: > 0 } && byFileId.TryGetValue(Convert.ToHexString(e.FileId), out var moved)
                    && !linked.Contains(moved.NodeId) && !claimed.Contains(moved.NodeId) && Compatible(e.Kind, moved.Kind))
                {
                    id = moved.NodeId;
                    _links.Add(new LocalLink(e.Path, id));
                }
                else
                {
                    id = options.NewId();
                    _links.Add(new LocalLink(e.Path, id));
                }

                claimed.Add(id);
                idOfPath[e.Path] = id;
                var item = Get(id);
                item.L = e;
                item.LParent = parent;
                item.LName = NameOf(e.Path);
                if (item.S is null && item.R is null)
                {
                    item.Kind = e.Kind == LocalKind.Folder ? NodeKind.Folder : NodeKind.File;
                }
            }

            // Anything below a node left alone is left alone too.
            foreach (var item in _items.Values)
            {
                if (!item.Frozen && (UnderFrozen(item.S?.ParentId, s => _items.GetValueOrDefault(s)?.S?.ParentId)
                    || UnderFrozen(item.R?.ParentId, r => _items.GetValueOrDefault(r)?.R?.ParentId)))
                {
                    item.Frozen = true;
                }
            }
        }

        private bool UnderFrozen(Guid? parent, Func<Guid, Guid?> up)
        {
            for (var depth = 0; parent is { } p && p != _root && depth < 10_000; depth++)
            {
                if (_items.GetValueOrDefault(p)?.Frozen == true)
                {
                    return true;
                }

                parent = up(p);
            }

            return false;
        }

        // ---- selective sync ----

        /// <summary>
        /// Selective sync (sync-and-transfer.md §1.8): nodes in an excluded folder stay on the server but aren't kept here.
        /// Absent here, they're left alone (never downloaded, never deleted there for being absent). Present here (just
        /// excluded), they're removed to the local trash, but only what's clean: a file with changes not yet uploaded, and
        /// any folder holding one, keeps syncing until it's clean. Either way the merge base forgets them, so including
        /// the folder again is a plain download, not a "delete".
        /// </summary>
        private void Exclude()
        {
            if (snapshot.Excluded.Count == 0)
            {
                return;
            }

            var excluded = _items.Values.Where(i => i.R is not null && UnderExcluded(i.R.NodeId)).ToList();
            var localChildren = _items.Values.Where(i => i.L is not null).GroupBy(i => i.LParent).ToDictionary(g => g.Key, g => g.ToList());
            var removable = new Dictionary<Guid, bool>();
            foreach (var item in excluded)
            {
                if (item.L is null)
                {
                    item.Excluded = true; // nothing here: nothing to do
                }
                else if (Removable(item))
                {
                    item.Excluded = true; // trashed by LocalOps (top-most only), forgotten by Agreements
                }
            }

            bool Removable(Item item)
            {
                if (removable.TryGetValue(item.Id, out var known))
                {
                    return known;
                }

                var clean = !item.Frozen && (item.IsFolder || (item.S is not null && LocalChange(item) == Change.Same))
                    && (localChildren.GetValueOrDefault(item.Id) ?? []).All(c => c.R is not null && UnderExcluded(c.R.NodeId) && Removable(c));
                removable[item.Id] = clean;
                return clean;
            }
        }

        private bool UnderExcluded(Guid node)
        {
            for (Guid? at = node; at is { } id && id != _root;)
            {
                if (snapshot.Excluded.Contains(id))
                {
                    return true;
                }

                at = _items.TryGetValue(id, out var i) ? i.R?.ParentId : null;
            }

            return false;
        }

        // ---- per node ----

        private static Change LocalChange(Item item)
        {
            var l = item.L!;
            if (item.IsFolder)
            {
                return Change.Same;
            }

            if (item.S is { } s && SameMeta(l, s))
            {
                return Change.Same;
            }

            if (l.ContentHash is null)
            {
                return Change.Unknown;
            }

            return item.S is { } synced && SameBytes(l.ContentHash, synced.ContentHash) ? Change.Same : Change.Changed;
        }

        private static Change RemoteChange(Item item)
        {
            var (r, s) = (item.R!, item.S!);
            return item.Kind != NodeKind.File || r.VersionId == s.VersionId || SameBytes(r.ContentHash, s.ContentHash) ? Change.Same : Change.Changed;
        }

        private void Classify(Item item)
        {
            if (item.Frozen)
            {
                Freeze(item);
                return;
            }

            var (s, r, l) = (item.S, item.R, item.L);
            if (l is not null && LocalChange(item) == Change.Unknown)
            {
                _pending.Add(l.Path); // not hashed yet: next time
                Freeze(item);
                return;
            }

            if (s is null)
            {
                if (r is not null && l is not null)
                {
                    // New on both sides as the same node (e.g. a download whose merge base wasn't recorded).
                    if (item.Kind == NodeKind.File && !SameBytes(l.ContentHash, r.ContentHash))
                    {
                        PlaceRemote(item);
                        Conflict(item);
                        return;
                    }

                    PlaceRemote(item);
                    return;
                }

                if (r is not null)
                {
                    PlaceRemote(item);
                    return;
                }

                if (l is not null)
                {
                    PlaceLocal(item, contentLocal: item.Kind == NodeKind.File);
                }

                return;
            }

            if (l is null && r is null)
            {
                return; // gone from both
            }

            if (l is null)
            {
                // Deleted here. An edit there wins (resurrect); otherwise the delete is carried over.
                if (item.Kind == NodeKind.File && RemoteChange(item) == Change.Changed)
                {
                    PlaceRemote(item);
                }
                else
                {
                    item.Candidate = true;
                }

                return;
            }

            if (r is null)
            {
                // Deleted there. An edit here wins: re-uploaded as a new node (the old one stays in the server's trash).
                if (item.Kind == NodeKind.File && LocalChange(item) == Change.Changed)
                {
                    Replace(item);
                }
                else
                {
                    item.Candidate = true;
                }

                return;
            }

            // On both sides: placement, then content.
            var remoteMoved = r.ParentId != s.ParentId || r.Name != s.Name;
            var localMoved = item.LParent != s.ParentId || item.LName != s.Name;
            if (!remoteMoved && localMoved)
            {
                PlaceLocal(item, contentLocal: false);
            }
            else
            {
                PlaceRemote(item);
            }

            if (item.Kind == NodeKind.File)
            {
                var (lc, rc) = (LocalChange(item), RemoteChange(item));
                if (lc == Change.Changed && rc == Change.Changed && !SameBytes(l.ContentHash, r.ContentHash))
                {
                    Conflict(item);
                    return;
                }

                item.ContentLocal = lc == Change.Changed && rc == Change.Same;
            }
        }

        private static void PlaceRemote(Item item)
        {
            item.Exists = true;
            item.TParent = item.R!.ParentId!.Value;
            item.TName = item.R.Name!;
            item.ContentLocal = false;
        }

        private static void PlaceLocal(Item item, bool contentLocal)
        {
            item.Exists = true;
            item.TParent = item.LParent;
            item.TName = item.LName;
            item.ContentLocal = contentLocal;
        }

        private static void Freeze(Item item)
        {
            item.Frozen = true;
            item.Exists = true;
            if (item.L is not null)
            {
                item.TParent = item.LParent;
                item.TName = item.LName;
            }
            else if (item.R is not null)
            {
                item.TParent = item.R.ParentId!.Value;
                item.TName = item.R.Name!;
            }
            else
            {
                item.Exists = false;
            }
        }

        /// <summary>The local file becomes a conflicted copy (a new node); the node itself takes the remote content.</summary>
        private void Conflict(Item item)
        {
            var copy = Get(options.NewId());
            copy.L = item.L;
            copy.LParent = item.LParent;
            copy.LName = item.LName;
            copy.Kind = NodeKind.File;
            copy.Exists = true;
            copy.TParent = item.LParent;
            copy.TName = ConflictName(item.LName, 1);
            copy.CopyOf = item.LName;
            copy.ContentLocal = true;
            item.L = null;
            item.ContentLocal = false;
        }

        /// <summary>The local entry carries on as a new node (the old one is gone from the server).</summary>
        private Item Replace(Item item)
        {
            var fresh = Get(options.NewId());
            fresh.L = item.L;
            fresh.LParent = item.LParent;
            fresh.LName = item.LName;
            fresh.Kind = item.Kind;
            PlaceLocal(fresh, contentLocal: item.Kind == NodeKind.File);
            _links.Add(new LocalLink(item.L!.Path, fresh.Id));
            _replaced[item.Id] = fresh.Id;
            item.L = null;
            item.Exists = false;
            item.Candidate = false;
            return fresh;
        }

        // ---- whole tree ----

        /// <summary>Folders something has to survive in survive too.</summary>
        private void KeepNeeded()
        {
            foreach (var item in _items.Values.Where(i => i.Exists).ToList())
            {
                Need(item.TParent);
            }

            foreach (var parent in _keepAlive)
            {
                Need(parent);
            }
        }

        private void Need(Guid parent)
        {
            for (var depth = 0; depth < 10_000; depth++)
            {
                parent = Map(parent);
                if (parent == _root || !_items.TryGetValue(parent, out var item) || item.Exists)
                {
                    return;
                }

                if (!item.Candidate)
                {
                    return; // gone from both sides: can't be (a child placed there exists on one of them)
                }

                item.Candidate = false;
                if (item.R is not null)
                {
                    PlaceRemote(item); // deleted here: restored from there
                    parent = item.TParent;
                }
                else
                {
                    parent = Replace(item).TParent; // deleted there: re-created from here
                }
            }
        }

        private void BreakCycles()
        {
            for (var round = 0; round < 100; round++)
            {
                var cycle = _items.Values.Where(i => i.Exists).OrderBy(i => i.Id).Select(Cycle).FirstOrDefault(c => c is not null);
                if (cycle is null)
                {
                    return;
                }

                // A local move made the cycle (the remote tree has none): those nodes go where the server has them.
                var fixable = cycle.Where(i => i.R is not null && (i.TParent != i.R.ParentId || i.TName != i.R.Name)).ToList();
                foreach (var item in fixable.Count > 0 ? fixable : cycle)
                {
                    if (fixable.Count > 0)
                    {
                        PlaceRemote(item);
                        Need(item.TParent);
                    }
                    else
                    {
                        Freeze(item);
                        item.Exists = false;
                    }
                }
            }
        }

        private List<Item>? Cycle(Item start)
        {
            var seen = new List<Item>();
            var current = start;
            while (true)
            {
                var parent = Map(current.TParent);
                if (parent == _root || !_items.TryGetValue(parent, out var next) || !next.Exists)
                {
                    return null;
                }

                if (next == start)
                {
                    seen.Add(current);
                    return seen;
                }

                if (seen.Contains(next))
                {
                    return null; // a cycle further up: found from one of its own members
                }

                seen.Add(current);
                current = next;
            }
        }

        private void ResolveCollisions()
        {
            var live = _items.Values.Where(i => i.Exists).ToList();
            foreach (var group in live.GroupBy(i => (Map(i.TParent), NodeNames.IndexForm(i.TName))).Where(g => g.Count() > 1).ToList())
            {
                var parent = group.Key.Item1;
                var taken = live.Where(i => Map(i.TParent) == parent).Select(i => NodeNames.IndexForm(i.TName)).ToHashSet(StringComparer.Ordinal);
                var ranked = group.OrderBy(Rank).ThenBy(i => i.Id).ToList();
                foreach (var loser in ranked.Skip(1))
                {
                    if (loser.Frozen)
                    {
                        continue;
                    }

                    if (Rank(loser) == 1)
                    {
                        // Where the server has it, but something left alone here holds the name: wait.
                        Freeze(loser);
                        if (loser.L is not null)
                        {
                            _pending.Add(loser.L.Path);
                        }

                        continue;
                    }

                    var baseName = loser.CopyOf ?? loser.TName;
                    for (var n = loser.CopyOf is null ? 1 : 2; ; n++)
                    {
                        var candidate = ConflictName(baseName, n);
                        if (taken.Add(NodeNames.IndexForm(candidate)))
                        {
                            loser.TName = candidate;
                            loser.Renamed = true;
                            break;
                        }
                    }
                }
            }

            int Rank(Item i) =>
                i.Frozen ? 0
                : i.R is not null && Map(i.R.ParentId!.Value) == Map(i.TParent) && i.R.Name == i.TName ? 1
                : i.L is not null && Map(i.LParent) == Map(i.TParent) && i.LName == i.TName ? 2
                : 3;
        }

        private string ConflictName(string name, int n)
        {
            var dot = name.LastIndexOf('.');
            var (stem, ext) = dot > 0 ? (name[..dot], name[dot..]) : (name, string.Empty);
            var date = options.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var suffix = n == 1 ? string.Empty : " " + n.ToString(CultureInfo.InvariantCulture);
            return $"{stem} ({options.DeviceName} conflicted copy {date}{suffix}){ext}";
        }

        private void Agreements(List<SyncedNode> agreed, List<Guid> forgotten)
        {
            foreach (var item in _items.Values.OrderBy(i => i.Id))
            {
                if (item.Excluded)
                {
                    if (item.S is not null)
                    {
                        forgotten.Add(item.Id); // not kept here: including it again is a fresh download
                    }

                    continue;
                }

                if (item.S is not null && item.R is null && (item.L is null || _replaced.ContainsKey(item.Id)) && !item.Frozen)
                {
                    forgotten.Add(item.Id);
                    continue;
                }

                if (item.L is null || item.R is null)
                {
                    continue;
                }

                var (state, _) = Agreement(item.L, item.LParent, item.R, item.S);
                if (state is not null && state != item.S && !SameSynced(state, item.S))
                {
                    agreed.Add(state);
                }
            }
        }

        private static bool SameSynced(SyncedNode a, SyncedNode? b) =>
            b is not null && a.ParentId == b.ParentId && a.Name == b.Name && a.VersionId == b.VersionId && a.ModifiedAt == b.ModifiedAt && a.Kind == b.Kind
            && (a.FileId ?? []).AsSpan().SequenceEqual(b.FileId ?? []);

        /// <summary>
        /// Nodes whose names this device can't hold (on Windows, say, <c>a:b.txt</c> or <c>CON</c>) are left alone on both
        /// sides, with everything inside them: never materialised here, and never deleted there for not being here.
        /// Returns their paths for the UI (top-most only).
        /// </summary>
        private List<string> LeaveUnmaterializable()
        {
            var top = _items.Values.Where(i => i.Exists && !i.Frozen && !options.CanMaterialize(i.TName)).ToList();
            if (top.Count == 0)
            {
                return [];
            }

            var paths = top.Select(i => TargetPath(i.Id)).Order(StringComparer.Ordinal).ToList();
            var frozen = top.Select(i => i.Id).ToHashSet();
            bool grew;
            do
            {
                grew = false;
                foreach (var item in _items.Values.Where(i => i.Exists && !frozen.Contains(i.Id) && frozen.Contains(Map(i.TParent))))
                {
                    frozen.Add(item.Id);
                    grew = true;
                }
            }
            while (grew);

            foreach (var id in frozen)
            {
                var item = _items[id];
                item.Frozen = true;
                if (item.L is not null)
                {
                    _pending.Add(item.L.Path); // here locally (it was renamed there): kept as it is
                }
            }

            _paths.Clear(); // target paths are computed afresh for the operations
            return paths;
        }

        /// <summary>Conflicts: every local version that ends up under another name than it has now, because of a clash.</summary>
        private List<PlannedConflict> PlannedConflicts() =>
            [.. _items.Values
                .Where(i => i.Exists && !i.Frozen && i.L is not null && (i.CopyOf is not null || i.Renamed))
                .OrderBy(i => i.L!.Path, StringComparer.Ordinal)
                .Select(i => new PlannedConflict(i.CopyOf is not null ? ConflictKind.Content : ConflictKind.Name, i.L!.Path, TargetPath(i.Id), i.Id))];

        // ---- operations ----

        private string TargetPath(Guid id)
        {
            id = Map(id);
            if (id == _root)
            {
                return string.Empty;
            }

            if (!_paths.TryGetValue(id, out var path))
            {
                var item = _items[id];
                var parent = TargetPath(item.TParent);
                _paths[id] = path = parent.Length == 0 ? item.TName : parent + "/" + item.TName;
            }

            return path;
        }

        private bool Moves(Item i) => i.L is not null && (Map(i.LParent) != Map(i.TParent) || i.LName != i.TName);

        private List<LocalOp> LocalOps()
        {
            var ops = new List<LocalOp>();
            var live = _items.Values.Where(i => i.Exists && !i.Frozen).ToList();

            // Moves go through temporary names at the top, deepest first, so swaps and nested moves can't collide.
            var movers = live.Where(Moves).OrderByDescending(i => Depth(i.L!.Path)).ThenBy(i => i.L!.Path, StringComparer.Ordinal).ToList();
            foreach (var item in movers)
            {
                ops.Add(new MoveLocal(item.L!.Path, TempPrefix + item.Id.ToString("N"), item.L, item.Id));
            }

            // Deletes next (only unchanged content gets here), top-most only (a folder takes what's left inside it), so
            // the names they hold are free. Where they are now: under the nearest moved folder's temporary name, if any.
            var tempOf = movers.ToDictionary(i => i.L!.Path, i => TempPrefix + i.Id.ToString("N"), StringComparer.Ordinal);
            foreach (var item in _items.Values.Where(i => !i.Exists && !i.Frozen && i.L is not null).OrderBy(i => i.L!.Path, StringComparer.Ordinal))
            {
                var parent = Map(item.LParent);
                if (parent != _root && !(_items.TryGetValue(parent, out var p) && p.Exists))
                {
                    continue;
                }

                var path = CurrentPath(item.L!.Path, tempOf);
                ops.Add(new TrashLocal(path, item.L! with { Path = path }));
            }

            var moving = movers.ToHashSet();
            foreach (var item in live.OrderBy(i => Depth(TargetPath(i.Id))).ThenBy(i => TargetPath(i.Id), StringComparer.Ordinal))
            {
                var path = TargetPath(item.Id);
                if (moving.Contains(item))
                {
                    var temp = TempPrefix + item.Id.ToString("N");
                    ops.Add(new MoveLocal(temp, path, item.L! with { Path = temp }, item.Id));
                }
                else if (item.IsFolder && item.L is null)
                {
                    ops.Add(new MakeLocalFolder(path, item.Id));
                }
            }

            foreach (var item in live.Where(i => i.Kind == NodeKind.File && !i.ContentLocal && i.R is not null).OrderBy(i => TargetPath(i.Id), StringComparer.Ordinal))
            {
                if (item.L is null || !SameContent(item.L, item.R!, item.S))
                {
                    var path = TargetPath(item.Id);
                    ops.Add(new DownloadFile(path, item.Id, item.R!.VersionId!.Value, item.R.ContentHash!, item.L is null ? null : item.L with { Path = path }));
                }
            }

            return ops;
        }

        /// <summary>Where a path is once the movers have gone to their temporary names.</summary>
        private static string CurrentPath(string path, Dictionary<string, string> tempOf)
        {
            for (var cut = path.Length; cut > 0; cut = path.LastIndexOf('/', cut - 1))
            {
                if (tempOf.TryGetValue(path[..cut], out var temp))
                {
                    return temp + path[cut..];
                }

                if (cut == 0 || path.LastIndexOf('/', cut - 1) < 0)
                {
                    break;
                }
            }

            return path;
        }

        private List<RemoteOp> RemoteOps()
        {
            var ops = new List<RemoteOp>();
            var touched = new HashSet<Guid>();

            // The server's tree as the commit's operations will leave it.
            var where = new Dictionary<Guid, (Guid Parent, string Name)>();
            var at = new Dictionary<(Guid, string), Guid>();
            foreach (var item in _items.Values.Where(i => i.R is not null))
            {
                where[item.Id] = (item.R!.ParentId!.Value, item.R.Name!);
                at[(item.R.ParentId.Value, NodeNames.IndexForm(item.R.Name!))] = item.Id;
            }

            // Deletes first (top-most only), so the names they free can be used; never over something that still has to
            // exist (its move may have to wait).
            var doomed = _items.Values.Where(i => !i.Exists && !i.Frozen && !i.Excluded && i.R is not null).Select(i => i.Id).ToHashSet();
            var children = where.GroupBy(kv => kv.Value.Parent).ToDictionary(g => g.Key, g => g.Select(kv => kv.Key).ToList());
            foreach (var id in doomed.OrderBy(i => i))
            {
                if (!where.TryGetValue(id, out var w) || doomed.Contains(w.Parent) || Keeps(id, children))
                {
                    continue;
                }

                ops.Add(new DeleteRemote(id, _items[id].R!.Seq));
                touched.Add(id);
                Drop(id);
            }

            void Drop(Guid id)
            {
                var (parent, name) = where[id];
                where.Remove(id);
                at.Remove((parent, NodeNames.IndexForm(name)));
                foreach (var kid in children.GetValueOrDefault(id) ?? [])
                {
                    Drop(kid);
                }
            }

            var wanted = _items.Values.Where(i => i.Exists && !i.Frozen && (i.R is null || Map(i.TParent) != i.R.ParentId || i.TName != i.R.Name))
                .OrderBy(i => Depth(TargetPath(i.Id))).ThenBy(i => TargetPath(i.Id), StringComparer.Ordinal).ToList();
            while (wanted.Count > 0)
            {
                var progress = false;
                foreach (var item in wanted.ToList())
                {
                    var parent = Map(item.TParent);
                    var key = (parent, NodeNames.IndexForm(item.TName));
                    var parentReady = parent == _root || where.ContainsKey(parent);
                    var free = !at.TryGetValue(key, out var occupant) || occupant == item.Id;
                    if (!parentReady || !free || Inside(parent, item.Id, where))
                    {
                        continue;
                    }

                    if (item.R is null)
                    {
                        ops.Add(item.IsFolder
                            ? new CreateRemoteFolder(item.Id, parent, item.TName)
                            : new CreateRemoteFile(item.Id, parent, item.TName, TargetPath(item.Id), item.L!.ContentHash!));
                    }
                    else
                    {
                        ops.Add(new MoveRemote(item.Id, item.R.Seq, parent, item.TName));
                        var old = where[item.Id];
                        at.Remove((old.Parent, NodeNames.IndexForm(old.Name)));
                    }

                    where[item.Id] = (parent, item.TName);
                    at[key] = item.Id;
                    touched.Add(item.Id);
                    wanted.Remove(item);
                    progress = true;
                }

                if (progress)
                {
                    continue;
                }

                // Deadlocked (names swapped, say): move one blocker out of the way under a temporary name; its own move
                // waits for the next commit (one operation per node per commit).
                var broke = false;
                foreach (var item in wanted)
                {
                    if (at.TryGetValue((Map(item.TParent), NodeNames.IndexForm(item.TName)), out var blocker) && blocker != item.Id && !touched.Contains(blocker)
                        && _items.TryGetValue(blocker, out var b) && b.R is not null)
                    {
                        var old = where[blocker];
                        var temp = TempPrefix + blocker.ToString("N");
                        ops.Add(new MoveRemote(blocker, b.R.Seq, old.Parent, temp));
                        at.Remove((old.Parent, NodeNames.IndexForm(old.Name)));
                        where[blocker] = (old.Parent, temp);
                        at[(old.Parent, NodeNames.IndexForm(temp))] = blocker;
                        touched.Add(blocker);
                        wanted.Remove(b);
                        broke = true;
                        break;
                    }
                }

                if (!broke)
                {
                    break; // the rest waits for the next round
                }
            }

            // Content.
            foreach (var item in _items.Values.Where(i => i.Exists && !i.Frozen && i.ContentLocal && i.R is not null && !touched.Contains(i.Id)).OrderBy(i => i.Id))
            {
                if (!SameBytes(item.L!.ContentHash, item.R!.ContentHash))
                {
                    ops.Add(new UpdateRemoteFile(item.Id, item.R.Seq, TargetPath(item.Id), item.L.ContentHash!));
                    touched.Add(item.Id);
                }
            }

            return ops;
        }

        /// <summary>Whether <paramref name="folder"/> is <paramref name="node"/> or inside it, in the planned server tree.</summary>
        private bool Inside(Guid folder, Guid node, Dictionary<Guid, (Guid Parent, string Name)> where)
        {
            for (var depth = 0; folder != _root && depth < 10_000; depth++)
            {
                if (folder == node)
                {
                    return true;
                }

                if (!where.TryGetValue(folder, out var w))
                {
                    return false;
                }

                folder = w.Parent;
            }

            return false;
        }

        private bool Keeps(Guid id, Dictionary<Guid, List<Guid>> children)
        {
            if (!children.TryGetValue(id, out var kids))
            {
                return false;
            }

            return kids.Any(k => (_items.TryGetValue(k, out var c) && (c.Exists || c.Frozen)) || Keeps(k, children));
        }
    }
}
