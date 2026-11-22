using DataSynx.Keys;
using DataSynx.Sync.State;
using KeyKind = DataSynx.Keys.NodeKind;
using StateKind = DataSynx.Sync.State.NodeKind;

namespace DataSynx.Sync.Remote;

/// <summary>
/// The node keys of the account's tree, unwrapped on demand from the root folder key down (encryption.md §2): a node's key
/// is its parent's key unwrapping the node's <c>wrapped_key</c>. Keys are cached; a move re-wraps a key without changing
/// it, so the cache stays right, and a re-key (a new generation) replaces the cached key. Keys live only in memory.
/// </summary>
public sealed class RemoteKeyring : IDisposable
{
    private readonly Dictionary<Guid, NodeKey> _keys = [];
    private readonly NodeKey _root;

    /// <summary>A keyring over <paramref name="rootFolder"/> (the account's root folder key, which the keyring doesn't own).</summary>
    public RemoteKeyring(NodeKey rootFolder)
    {
        ArgumentNullException.ThrowIfNull(rootFolder);
        _root = rootFolder;
    }

    /// <summary>The root folder's node ID.</summary>
    public Guid RootId => _root.NodeId;

    /// <summary>
    /// The key of <paramref name="nodeId"/>, unwrapping the path to it with nodes from <paramref name="lookup"/>. Null if a
    /// node on the way is unknown, deleted from the lookup, a mount (its key comes from a share grant, F-6.5) or has no
    /// wrapped key. Throws <see cref="KeyUnwrapException"/> if a wrapped key fails authentication (a tampered tree).
    /// </summary>
    public NodeKey? KeyOf(Guid nodeId, Func<Guid, RemoteNode?> lookup)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        return KeyOf(nodeId, lookup, depth: 0);
    }

    private NodeKey? KeyOf(Guid nodeId, Func<Guid, RemoteNode?> lookup, int depth)
    {
        if (nodeId == _root.NodeId)
        {
            return _root;
        }

        if (depth > 10_000 || lookup(nodeId) is not { } node || node.ParentId is not { } parentId || node.WrappedKey is not { Length: > 0 } wrapped
            || node.Kind == StateKind.Mount)
        {
            return null; // unknown, the top of somebody else's tree, a mount, or a loop in a broken tree
        }

        if (_keys.TryGetValue(nodeId, out var cached))
        {
            if (cached.Generation == node.KeyGeneration && cached.Kind == ToKeyKind(node.Kind))
            {
                return cached;
            }

            _keys.Remove(nodeId);
            cached.Dispose();
        }

        if (KeyOf(parentId, lookup, depth + 1) is not { } parent)
        {
            return null;
        }

        var key = parent.UnwrapChild(nodeId, ToKeyKind(node.Kind), checked((byte)node.KeyGeneration), wrapped);
        _keys[nodeId] = key;
        return key;
    }

    /// <summary>Drops a cached key (the node is gone).</summary>
    public void Forget(Guid nodeId)
    {
        if (_keys.Remove(nodeId, out var key))
        {
            key.Dispose();
        }
    }

    /// <summary>Adds a key this device just made (a node it's creating), so the commit and its result can use it.</summary>
    public void Add(NodeKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (_keys.Remove(key.NodeId, out var old) && !ReferenceEquals(old, key))
        {
            old.Dispose();
        }

        _keys[key.NodeId] = key;
    }

    /// <summary>The key-tree kind of a node kind.</summary>
    public static KeyKind ToKeyKind(StateKind kind) => kind switch
    {
        StateKind.Folder => KeyKind.Folder,
        StateKind.File => KeyKind.File,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Mounts have no node key of their own."),
    };

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var key in _keys.Values)
        {
            key.Dispose();
        }

        _keys.Clear();
    }
}
