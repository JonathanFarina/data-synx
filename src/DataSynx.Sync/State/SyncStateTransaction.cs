using Microsoft.Data.Sqlite;

namespace DataSynx.Sync.State;

/// <summary>
/// One atomic change to the sync state: everything done through it lands together on <see cref="Commit"/>, or not at
/// all (disposing without committing, or a crash, rolls it back). Typical units: a change-feed batch and the cursor
/// after it; a completed upload's Synced and Local updates; a scan's findings for one folder.
/// </summary>
public sealed class SyncStateTransaction : IDisposable
{
    private readonly SyncStateDb _db;
    private readonly SqliteConnection _connection;
    private readonly SqliteTransaction _tx;
    private bool _done;

    internal SyncStateTransaction(SyncStateDb db, SqliteConnection connection, SqliteTransaction tx)
    {
        _db = db;
        _connection = connection;
        _tx = tx;
    }

    /// <summary>Records the change-feed cursor the Remote tree is now current as of.</summary>
    public void SetCursor(string cursor)
    {
        ArgumentException.ThrowIfNullOrEmpty(cursor);
        SetMeta("cursor", cursor);
    }

    /// <summary>Clears the cursor (the next sync starts from a fresh snapshot).</summary>
    public void ClearCursor() => Exec("DELETE FROM meta WHERE key = 'cursor'");

    /// <summary>Adds or replaces a node in the Remote tree.</summary>
    public void UpsertRemote(RemoteNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        Exec(
            """
            INSERT INTO remote (node_id, parent_id, kind, name, name_key, seq, key_generation, deleted, version_id, size, content_hash, modified_at, wrapped_key, enc_name, name_index, mount_share_id)
            VALUES ($id, $parent, $kind, $name, $key, $seq, $gen, $deleted, $version, $size, $hash, $mtime, $wrapped, $enc, $index, $share)
            ON CONFLICT (node_id) DO UPDATE SET parent_id = excluded.parent_id, kind = excluded.kind, name = excluded.name, name_key = excluded.name_key,
                seq = excluded.seq, key_generation = excluded.key_generation, deleted = excluded.deleted, version_id = excluded.version_id, size = excluded.size,
                content_hash = excluded.content_hash, modified_at = excluded.modified_at, wrapped_key = excluded.wrapped_key, enc_name = excluded.enc_name,
                name_index = excluded.name_index, mount_share_id = excluded.mount_share_id
            """,
            ("$id", SyncStateDb.Bytes(node.NodeId)), ("$parent", Id(node.ParentId)), ("$kind", (int)node.Kind), ("$name", Value(node.Name)),
            ("$key", node.Name is null ? DBNull.Value : SyncStateDb.NameKey(node.Name)), ("$seq", node.Seq), ("$gen", node.KeyGeneration), ("$deleted", node.Deleted ? 1 : 0),
            ("$version", Id(node.VersionId)), ("$size", Value(node.Size)), ("$hash", Value(node.ContentHash)), ("$mtime", Value(node.ModifiedAt)),
            ("$wrapped", Value(node.WrappedKey)), ("$enc", Value(node.EncName)), ("$index", Value(node.NameIndex)), ("$share", Id(node.MountShareId)));
    }

    /// <summary>Removes a node from the Remote tree (e.g. purged on the server, or a lost share's subtree).</summary>
    public void DeleteRemote(Guid nodeId) => Exec("DELETE FROM remote WHERE node_id = $id", ("$id", SyncStateDb.Bytes(nodeId)));

    /// <summary>Empties the Remote tree (before loading a fresh snapshot).</summary>
    public void ClearRemote() => Exec("DELETE FROM remote");

    /// <summary>Adds or replaces a node in the Synced tree.</summary>
    public void UpsertSynced(SyncedNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        Exec(
            """
            INSERT INTO synced (node_id, parent_id, kind, name, version_id, size, content_hash, modified_at, file_id)
            VALUES ($id, $parent, $kind, $name, $version, $size, $hash, $mtime, $file)
            ON CONFLICT (node_id) DO UPDATE SET parent_id = excluded.parent_id, kind = excluded.kind, name = excluded.name, version_id = excluded.version_id,
                size = excluded.size, content_hash = excluded.content_hash, modified_at = excluded.modified_at, file_id = excluded.file_id
            """,
            ("$id", SyncStateDb.Bytes(node.NodeId)), ("$parent", Id(node.ParentId)), ("$kind", (int)node.Kind), ("$name", Value(node.Name)),
            ("$version", Id(node.VersionId)), ("$size", Value(node.Size)), ("$hash", Value(node.ContentHash)), ("$mtime", Value(node.ModifiedAt)), ("$file", Value(node.FileId)));
    }

    /// <summary>Removes a node from the Synced tree.</summary>
    public void DeleteSynced(Guid nodeId) => Exec("DELETE FROM synced WHERE node_id = $id", ("$id", SyncStateDb.Bytes(nodeId)));

    /// <summary>Adds or replaces the Local tree's entry at a path.</summary>
    public void UpsertLocal(LocalEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        Exec(
            """
            INSERT INTO local (path, parent_path, kind, file_id, size, modified_at, content_hash, node_id, dirty)
            VALUES ($path, $parent, $kind, $file, $size, $mtime, $hash, $node, $dirty)
            ON CONFLICT (path) DO UPDATE SET parent_path = excluded.parent_path, kind = excluded.kind, file_id = excluded.file_id, size = excluded.size,
                modified_at = excluded.modified_at, content_hash = excluded.content_hash, node_id = excluded.node_id, dirty = excluded.dirty
            """,
            ("$path", entry.Path), ("$parent", Value(entry.ParentPath)), ("$kind", (int)entry.Kind), ("$file", Value(entry.FileId)), ("$size", Value(entry.Size)),
            ("$mtime", Value(entry.ModifiedAt)), ("$hash", Value(entry.ContentHash)), ("$node", Id(entry.NodeId)), ("$dirty", entry.Dirty ? 1 : 0));
    }

    /// <summary>Removes the Local tree's entry at a path, and with <paramref name="withDescendants"/> everything below it.</summary>
    public void DeleteLocal(string path, bool withDescendants = false)
    {
        Exec("DELETE FROM local WHERE path = $p", ("$p", path));
        if (withDescendants)
        {
            // Everything whose path starts with "path/" (or everything, for the root): a range on the primary key.
            if (path.Length == 0)
            {
                Exec("DELETE FROM local");
            }
            else
            {
                Exec("DELETE FROM local WHERE path >= $lo AND path < $hi", ("$lo", path + "/"), ("$hi", path + "0")); // '0' sorts right after '/'
            }
        }
    }

    /// <summary>Pins (or re-pins) an account's identity keys (and whether its safety number was compared).</summary>
    public void Pin(IdentityPin pin)
    {
        ArgumentNullException.ThrowIfNull(pin);
        Exec("""
            INSERT INTO identity_pins (account_id, x25519_pub, ed25519_pub, email, pinned_at, verified) VALUES ($a, $x, $e, $m, $t, $v)
            ON CONFLICT (account_id) DO UPDATE SET x25519_pub = $x, ed25519_pub = $e, email = $m, pinned_at = $t, verified = $v
            """, ("$a", SyncStateDb.Bytes(pin.AccountId)), ("$x", pin.AgreementPublicKey), ("$e", pin.SigningPublicKey), ("$m", pin.Email),
            ("$t", pin.PinnedAt.ToUnixTimeMilliseconds()), ("$v", pin.Verified ? 1 : 0));
    }

    /// <summary>Excludes a folder from this device: it stays on the server but isn't kept here (selective sync).</summary>
    public void Exclude(Guid nodeId) => Exec("INSERT INTO excluded (node_id) VALUES ($n) ON CONFLICT (node_id) DO NOTHING", ("$n", SyncStateDb.Bytes(nodeId)));

    /// <summary>Includes an excluded folder again: it's downloaded on the next sync.</summary>
    public void Include(Guid nodeId) => Exec("DELETE FROM excluded WHERE node_id = $n", ("$n", SyncStateDb.Bytes(nodeId)));

    /// <summary>Records a resolved conflict (once: recording the same conflicted copy again changes nothing).</summary>
    public void RecordConflict(Planning.PlannedConflict conflict, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(conflict);
        Exec(
            "INSERT INTO conflicts (kind, path, copy_path, copy_node_id, detected_at) VALUES ($kind, $path, $copy, $node, $at) ON CONFLICT (copy_node_id) DO NOTHING",
            ("$kind", (int)conflict.Kind), ("$path", conflict.Path), ("$copy", conflict.CopyPath), ("$node", SyncStateDb.Bytes(conflict.CopyNode)), ("$at", at.ToUnixTimeMilliseconds()));
    }

    /// <summary>Marks a conflict as seen by the user.</summary>
    public void MarkConflictSeen(long id) => Exec("UPDATE conflicts SET seen = 1 WHERE id = $id", ("$id", id));

    /// <summary>Forgets a conflict (dismissed).</summary>
    public void ForgetConflict(long id) => Exec("DELETE FROM conflicts WHERE id = $id", ("$id", id));

    /// <summary>Marks a path dirty (a watcher saw something there). An unknown path gets a placeholder entry.</summary>
    public void MarkDirty(string path) => Exec(
        "INSERT INTO local (path, parent_path, kind, dirty) VALUES ($p, $parent, 4, 1) ON CONFLICT (path) DO UPDATE SET dirty = 1",
        ("$p", path), ("$parent", Value(new LocalEntry(path, LocalKind.Unsupported, null, null, null, null, null).ParentPath)));

    /// <summary>Clears a path's dirty mark (a scan confirmed what's there).</summary>
    public void ClearDirty(string path) => Exec("UPDATE local SET dirty = 0 WHERE path = $p", ("$p", path));

    /// <summary>Makes every change in this transaction durable, together.</summary>
    public void Commit()
    {
        ObjectDisposedException.ThrowIf(_done, this);
        _tx.Commit();
        _done = true;
        _db.Active = null;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (!_done)
        {
            _tx.Rollback();
            _done = true;
        }

        _tx.Dispose();
        _db.Active = null;
    }

    internal void SetMeta(string key, string value) =>
        Exec("INSERT INTO meta (key, value) VALUES ($k, $v) ON CONFLICT (key) DO UPDATE SET value = excluded.value", ("$k", key), ("$v", value));

    private static object Id(Guid? g) => g is { } v ? SyncStateDb.Bytes(v) : DBNull.Value;

    private static object Value(object? v) => v ?? DBNull.Value;

    private void Exec(string sql, params (string Name, object Value)[] args)
    {
        ObjectDisposedException.ThrowIf(_done, this);
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = _tx;
        cmd.CommandText = sql;
        foreach (var (n, v) in args)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        cmd.ExecuteNonQuery();
    }
}
