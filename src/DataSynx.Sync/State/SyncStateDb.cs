using System.Globalization;
using Microsoft.Data.Sqlite;

namespace DataSynx.Sync.State;

/// <summary>
/// The agent's local state (F-5.1, sync-and-transfer.md §1.2): the three trees — Remote (the server's state as of the
/// cursor), Local (what was last observed on disk) and Synced (where they last agreed) — plus the cursor, in one SQLite
/// database per account and sync root.
/// <para>
/// Restart safety comes from SQLite: write-ahead logging with full syncs, and every change made in an explicit
/// transaction (<see cref="Begin"/>), so a crash at any point (even <c>kill -9</c> mid-write or mid-checkpoint) leaves
/// the database as of the last committed transaction, never half of one. The planner then re-derives what's left from
/// the three trees. A fault-injection test kills a writer at random points and checks exactly that.
/// </para>
/// <para>
/// One agent per database: opening takes an exclusive lock file next to it. Reads are cheap and synchronous (the
/// database is local); writes go through <see cref="SyncStateTransaction"/>.
/// </para>
/// </summary>
public sealed class SyncStateDb : IDisposable
{
    /// <summary>The schema version this build writes.</summary>
    public const int SchemaVersion = 5;

    private static readonly string[] Migrations =
    [
        // 1: the three trees, the cursor and the account.
        """
        CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL) STRICT;
        CREATE TABLE remote (
            node_id        BLOB PRIMARY KEY CHECK (length(node_id) = 16),
            parent_id      BLOB CHECK (parent_id IS NULL OR length(parent_id) = 16),
            kind           INTEGER NOT NULL CHECK (kind BETWEEN 1 AND 3),
            name           TEXT,
            name_key       TEXT,
            seq            INTEGER NOT NULL CHECK (seq >= 0),
            key_generation INTEGER NOT NULL CHECK (key_generation BETWEEN 0 AND 255),
            deleted        INTEGER NOT NULL CHECK (deleted IN (0, 1)),
            version_id     BLOB,
            size           INTEGER,
            content_hash   BLOB,
            modified_at    INTEGER,
            wrapped_key    BLOB,
            enc_name       BLOB,
            name_index     BLOB
        ) STRICT;
        CREATE INDEX remote_children ON remote (parent_id, name_key);
        CREATE TABLE synced (
            node_id        BLOB PRIMARY KEY CHECK (length(node_id) = 16),
            parent_id      BLOB,
            kind           INTEGER NOT NULL CHECK (kind BETWEEN 1 AND 3),
            name           TEXT,
            version_id     BLOB,
            size           INTEGER,
            content_hash   BLOB,
            modified_at    INTEGER,
            file_id        BLOB
        ) STRICT;
        CREATE INDEX synced_children ON synced (parent_id);
        CREATE TABLE local (
            path           TEXT PRIMARY KEY,
            parent_path    TEXT,
            kind           INTEGER NOT NULL CHECK (kind IN (1, 2, 4)),
            file_id        BLOB,
            size           INTEGER,
            modified_at    INTEGER,
            content_hash   BLOB,
            node_id        BLOB,
            dirty          INTEGER NOT NULL DEFAULT 0 CHECK (dirty IN (0, 1))
        ) STRICT;
        CREATE INDEX local_children ON local (parent_path);
        CREATE INDEX local_file_id ON local (file_id) WHERE file_id IS NOT NULL;
        CREATE INDEX local_node ON local (node_id) WHERE node_id IS NOT NULL;
        CREATE INDEX local_dirty ON local (path) WHERE dirty = 1;
        """,

        // 2: conflicts resolved, for the UI (F-5.9). One row per conflicted copy (or renamed node).
        """
        CREATE TABLE conflicts (
            id            INTEGER PRIMARY KEY,
            kind          INTEGER NOT NULL CHECK (kind IN (1, 2)),
            path          TEXT NOT NULL,
            copy_path     TEXT NOT NULL,
            copy_node_id  BLOB NOT NULL UNIQUE CHECK (length(copy_node_id) = 16),
            detected_at   INTEGER NOT NULL,
            seen          INTEGER NOT NULL DEFAULT 0 CHECK (seen IN (0, 1))
        ) STRICT;
        """,

        // 3: folders excluded from this device (selective sync, F-5.11).
        """
        CREATE TABLE excluded (node_id BLOB PRIMARY KEY CHECK (length(node_id) = 16)) STRICT;
        """,

        // 4: other people's identity keys, pinned on first use (F-6.1).
        """
        CREATE TABLE identity_pins (
            account_id    BLOB PRIMARY KEY CHECK (length(account_id) = 16),
            x25519_pub    BLOB NOT NULL CHECK (length(x25519_pub) = 32),
            ed25519_pub   BLOB NOT NULL CHECK (length(ed25519_pub) = 32),
            email         TEXT NOT NULL,
            pinned_at     INTEGER NOT NULL,
            verified      INTEGER NOT NULL DEFAULT 0 CHECK (verified IN (0, 1))
        ) STRICT;
        """,

        // 5: which share a mount shows (F-6.5).
        """
        ALTER TABLE remote ADD COLUMN mount_share_id BLOB CHECK (mount_share_id IS NULL OR length(mount_share_id) = 16);
        """,
    ];

    private readonly SqliteConnection _connection;
    private readonly FileStream _lock;
    private bool _disposed;

    private SyncStateDb(SqliteConnection connection, FileStream lockFile, Guid accountId)
    {
        _connection = connection;
        _lock = lockFile;
        AccountId = accountId;
    }

    /// <summary>
    /// Opens the connection and recovers the WAL. Right after a crash, Windows (an anti-virus scan, or the dead
    /// process's shared-memory mapping not yet released) can fail recovery with a transient I/O error; that's retried for
    /// up to about two seconds before the database is reported unreadable.
    /// </summary>
    private static SqliteConnection Connect(string path)
    {
        const int SqliteIoErr = 10;
        for (var attempt = 1; ; attempt++)
        {
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
            try
            {
                connection.Open();
                Exec(connection, "PRAGMA journal_mode = WAL; PRAGMA synchronous = FULL; PRAGMA busy_timeout = 5000; PRAGMA foreign_keys = ON;");
                return connection;
            }
            catch (SqliteException e) when (e.SqliteErrorCode == SqliteIoErr && attempt < 20)
            {
                connection.Dispose();
                Thread.Sleep(100);
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }
    }

    /// <summary>The account this database belongs to.</summary>
    public Guid AccountId { get; }

    /// <summary>The change-feed cursor the Remote tree is current as of (null before the first snapshot completes).</summary>
    public string? Cursor => Meta("cursor");

    /// <summary>
    /// Opens (or creates) the state database at <paramref name="path"/> for <paramref name="accountId"/>, checking its
    /// integrity and bringing its schema up to date.
    /// </summary>
    /// <exception cref="SyncStateLockedException">Another agent has it open.</exception>
    /// <exception cref="SyncStateCorruptException">It's damaged, from a newer build, or belongs to another account.</exception>
    public static SyncStateDb Open(string path, Guid accountId)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        FileStream lockFile;
        try
        {
            lockFile = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException e)
        {
            throw new SyncStateLockedException("Another DataSynx agent is using this sync state.", e);
        }

        SqliteConnection? connection = null;
        try
        {
            connection = Connect(path);
            var check = Scalar<string>(connection, "PRAGMA quick_check");
            if (check != "ok")
            {
                throw new SyncStateCorruptException("The sync state failed its integrity check: " + check);
            }

            Migrate(connection);
            var db = new SyncStateDb(connection, lockFile, accountId);
            db.BindAccount(accountId);
            return db;
        }
        catch (SqliteException e)
        {
            connection?.Dispose();
            lockFile.Dispose();
            throw new SyncStateCorruptException("The sync state can't be read: " + e.Message, e);
        }
        catch
        {
            connection?.Dispose();
            lockFile.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Starts a write transaction. Nothing it does is durable until <see cref="SyncStateTransaction.Commit"/>; reads made
    /// meanwhile see its changes. One at a time.
    /// </summary>
    /// <exception cref="InvalidOperationException">A transaction is already open.</exception>
    public SyncStateTransaction Begin()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Active is not null)
        {
            throw new InvalidOperationException("A sync state transaction is already open.");
        }

        Active = _connection.BeginTransaction(deferred: false);
        return new SyncStateTransaction(this, _connection, Active);
    }

    /// <summary>The open transaction, which reads join.</summary>
    internal SqliteTransaction? Active { get; set; }

    // ---- Reads ----

    /// <summary>A node in the Remote tree, or null.</summary>
    public RemoteNode? GetRemote(Guid nodeId) => QueryRemote("WHERE node_id = $id", ("$id", Bytes(nodeId))).FirstOrDefault();

    /// <summary>The Remote tree's children of a folder, by name.</summary>
    public IReadOnlyList<RemoteNode> RemoteChildren(Guid parentId) => QueryRemote("WHERE parent_id = $p ORDER BY name_key, node_id", ("$p", Bytes(parentId)));

    /// <summary>The Remote tree's child of a folder with this name (case-insensitively), if any is live.</summary>
    public RemoteNode? RemoteChild(Guid parentId, string name) =>
        QueryRemote("WHERE parent_id = $p AND name_key = $k AND deleted = 0", ("$p", Bytes(parentId)), ("$k", NameKey(name))).FirstOrDefault();

    /// <summary>How many nodes the Remote tree holds.</summary>
    public long RemoteCount() => Scalar<long>(_connection, "SELECT count(*) FROM remote");

    /// <summary>A node in the Synced tree, or null.</summary>
    public SyncedNode? GetSynced(Guid nodeId) => QuerySynced("WHERE node_id = $id", ("$id", Bytes(nodeId))).FirstOrDefault();

    /// <summary>The Synced tree's children of a folder.</summary>
    public IReadOnlyList<SyncedNode> AllSynced() => QuerySynced(string.Empty);

    /// <summary>The Synced entries under a parent.</summary>
    public IReadOnlyList<SyncedNode> SyncedChildren(Guid parentId) => QuerySynced("WHERE parent_id = $p ORDER BY node_id", ("$p", Bytes(parentId)));

    /// <summary>The Local tree's entry at a path, or null.</summary>
    public LocalEntry? GetLocal(string path) => QueryLocal("WHERE path = $p", ("$p", path)).FirstOrDefault();

    /// <summary>The Local tree's entries directly inside a folder path.</summary>
    public IReadOnlyList<LocalEntry> LocalChildren(string parentPath) => QueryLocal("WHERE parent_path = $p ORDER BY path", ("$p", parentPath));

    /// <summary>The Local entry with this file identity (a move or rename candidate), if any.</summary>
    public LocalEntry? LocalByFileId(byte[] fileId) => QueryLocal("WHERE file_id = $f LIMIT 1", ("$f", fileId)).FirstOrDefault();

    /// <summary>The Local entry known to be this remote node, if any.</summary>
    public LocalEntry? LocalByNode(Guid nodeId) => QueryLocal("WHERE node_id = $n LIMIT 1", ("$n", Bytes(nodeId))).FirstOrDefault();

    /// <summary>
    /// All three trees, read in one transaction so they're consistent, for the planner. <paramref name="rootId"/> is the
    /// namespace root (the sync root's node).
    /// </summary>
    public Planning.SyncSnapshot Snapshot(Guid rootId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Active is not null)
        {
            throw new InvalidOperationException("Take the snapshot outside a transaction.");
        }

        using var tx = _connection.BeginTransaction(deferred: true);
        Active = tx;
        try
        {
            var remote = QueryRemote(string.Empty);
            var synced = QuerySynced(string.Empty);
            var local = QueryLocal(string.Empty);
            var excluded = Excluded();
            tx.Commit();
            return new Planning.SyncSnapshot(rootId, remote, synced, WithoutMountContents(local, remote, synced)) { Excluded = excluded };
        }
        finally
        {
            Active = null;
        }
    }

    /// <summary>
    /// The Local tree without what lies inside mounts: a mount's folder is this tree's, but its contents belong to the share
    /// and are synced by the share's own engine (F-6.5), so this tree must never upload or delete them.
    /// </summary>
    public static List<LocalEntry> WithoutMountContents(IReadOnlyCollection<LocalEntry> local, IReadOnlyCollection<RemoteNode> remote, IReadOnlyCollection<SyncedNode> synced)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(remote);
        ArgumentNullException.ThrowIfNull(synced);
        var mounts = remote.Where(r => r.Kind == NodeKind.Mount).Select(r => r.NodeId).Concat(synced.Where(n => n.Kind == NodeKind.Mount).Select(n => n.NodeId)).ToHashSet();
        if (mounts.Count == 0)
        {
            return [.. local];
        }

        var prefixes = local.Where(e => e.NodeId is { } id && mounts.Contains(id)).Select(e => e.Path + "/").ToList();
        return [.. local.Where(e => !prefixes.Any(p => e.Path.StartsWith(p, StringComparison.Ordinal)))];
    }

    /// <summary>Folders excluded from this device (selective sync).</summary>
    public IReadOnlySet<Guid> Excluded()
    {
        using var cmd = Command("SELECT node_id FROM excluded");
        using var r = cmd.ExecuteReader();
        var set = new HashSet<Guid>();
        while (r.Read())
        {
            set.Add(FromBytes((byte[])r[0]));
        }

        return set;
    }

    /// <summary>The identity keys pinned for <paramref name="accountId"/>, if any (F-6.1).</summary>
    public IdentityPin? GetPin(Guid accountId)
    {
        using var cmd = Command("SELECT x25519_pub, ed25519_pub, email, pinned_at, verified FROM identity_pins WHERE account_id = $a");
        cmd.Parameters.AddWithValue("$a", Bytes(accountId));
        using var r = cmd.ExecuteReader();
        return r.Read()
            ? new IdentityPin(accountId, (byte[])r[0], (byte[])r[1], r.GetString(2), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(3)), r.GetInt64(4) == 1)
            : null;
    }

    /// <summary>Every pinned identity, by email (F-8.6: the app's contacts).</summary>
    public IReadOnlyList<IdentityPin> AllPins()
    {
        using var cmd = Command("SELECT account_id, x25519_pub, ed25519_pub, email, pinned_at, verified FROM identity_pins ORDER BY email");
        using var r = cmd.ExecuteReader();
        var pins = new List<IdentityPin>();
        while (r.Read())
        {
            pins.Add(new IdentityPin(FromBytes((byte[])r[0]), (byte[])r[1], (byte[])r[2], r.GetString(3), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(4)), r.GetInt64(5) == 1));
        }

        return pins;
    }

    /// <summary>Conflicts recorded (newest first), for the UI.</summary>
    public IReadOnlyList<SyncConflict> Conflicts()
    {
        using var cmd = Command("SELECT id, kind, path, copy_path, copy_node_id, detected_at, seen FROM conflicts ORDER BY detected_at DESC, id DESC");
        using var r = cmd.ExecuteReader();
        var list = new List<SyncConflict>();
        while (r.Read())
        {
            list.Add(new SyncConflict(r.GetInt64(0), (Planning.ConflictKind)r.GetInt32(1), r.GetString(2), r.GetString(3), FromBytes((byte[])r[4]),
                DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(5)), r.GetInt64(6) == 1));
        }

        return list;
    }

    /// <summary>Files whose content hasn't been hashed yet (new or changed since): what the settler reads next.</summary>
    public IReadOnlyList<string> UnhashedFiles() => Paths("SELECT path FROM local WHERE kind = 2 AND content_hash IS NULL ORDER BY path");

    /// <summary>Symbolic links and other special files sync leaves alone (D-15).</summary>
    public IReadOnlyList<string> UnsupportedPaths() => Paths("SELECT path FROM local WHERE kind = 4 ORDER BY path");

    private List<string> Paths(string sql)
    {
        using var cmd = Command(sql);
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read())
        {
            list.Add(r.GetString(0));
        }

        return list;
    }

    /// <summary>Paths a watcher marked dirty and no scan has confirmed yet.</summary>
    public IReadOnlyList<string> DirtyPaths()
    {
        using var cmd = Command("SELECT path FROM local WHERE dirty = 1 ORDER BY path");
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read())
        {
            list.Add(r.GetString(0));
        }

        return list;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _connection.Dispose();
        _lock.Dispose();
    }

    /// <summary>The lookup key for case-insensitive names (the same folding the server's name index uses).</summary>
    internal static string NameKey(string name) => Core.Text.NodeNames.IndexForm(name);

    internal static byte[] Bytes(Guid g) => g.ToByteArray(bigEndian: true);

    internal static Guid FromBytes(byte[] b) => new(b, bigEndian: true);

    private string? Meta(string key)
    {
        using var cmd = Command("SELECT value FROM meta WHERE key = $k");
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    private void BindAccount(Guid accountId)
    {
        var stored = Meta("account_id");
        if (stored is null)
        {
            using var tx = Begin();
            tx.SetMeta("account_id", accountId.ToString("D"));
            tx.Commit();
        }
        else if (!Guid.TryParse(stored, out var g) || g != accountId)
        {
            throw new SyncStateCorruptException("This sync state belongs to another account.");
        }
    }

    private static void Migrate(SqliteConnection c)
    {
        var version = (int)Scalar<long>(c, "PRAGMA user_version");
        if (version > SchemaVersion)
        {
            throw new SyncStateCorruptException($"The sync state is from a newer DataSynx (schema {version}); update the app.");
        }

        for (var v = version; v < SchemaVersion; v++)
        {
            using var tx = c.BeginTransaction(deferred: false);
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = Migrations[v] + $"\nPRAGMA user_version = {(v + 1).ToString(CultureInfo.InvariantCulture)};";
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    private SqliteCommand Command(string sql)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var cmd = _connection.CreateCommand();
        cmd.Transaction = Active;
        cmd.CommandText = sql;
        return cmd;
    }

    private List<RemoteNode> QueryRemote(string where, params (string Name, object Value)[] args)
    {
        using var cmd = Command($"SELECT node_id, parent_id, kind, name, seq, key_generation, deleted, version_id, size, content_hash, modified_at, wrapped_key, enc_name, name_index, mount_share_id FROM remote {where}");
        foreach (var (n, v) in args)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        using var r = cmd.ExecuteReader();
        var list = new List<RemoteNode>();
        while (r.Read())
        {
            list.Add(new RemoteNode(
                FromBytes((byte[])r[0]), r.IsDBNull(1) ? null : FromBytes((byte[])r[1]), (NodeKind)r.GetInt32(2), r.IsDBNull(3) ? null : r.GetString(3),
                r.GetInt64(4), r.GetInt32(5), r.GetInt64(6) == 1, r.IsDBNull(7) ? null : FromBytes((byte[])r[7]), r.IsDBNull(8) ? null : r.GetInt64(8),
                r.IsDBNull(9) ? null : (byte[])r[9], r.IsDBNull(10) ? null : r.GetInt64(10), r.IsDBNull(11) ? null : (byte[])r[11],
                r.IsDBNull(12) ? null : (byte[])r[12], r.IsDBNull(13) ? null : (byte[])r[13]) { MountShareId = r.IsDBNull(14) ? null : FromBytes((byte[])r[14]) });
        }

        return list;
    }

    private List<SyncedNode> QuerySynced(string where, params (string Name, object Value)[] args)
    {
        using var cmd = Command($"SELECT node_id, parent_id, kind, name, version_id, size, content_hash, modified_at, file_id FROM synced {where}");
        foreach (var (n, v) in args)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        using var r = cmd.ExecuteReader();
        var list = new List<SyncedNode>();
        while (r.Read())
        {
            list.Add(new SyncedNode(
                FromBytes((byte[])r[0]), r.IsDBNull(1) ? null : FromBytes((byte[])r[1]), (NodeKind)r.GetInt32(2), r.IsDBNull(3) ? null : r.GetString(3),
                r.IsDBNull(4) ? null : FromBytes((byte[])r[4]), r.IsDBNull(5) ? null : r.GetInt64(5), r.IsDBNull(6) ? null : (byte[])r[6],
                r.IsDBNull(7) ? null : r.GetInt64(7), r.IsDBNull(8) ? null : (byte[])r[8]));
        }

        return list;
    }

    private List<LocalEntry> QueryLocal(string where, params (string Name, object Value)[] args)
    {
        using var cmd = Command($"SELECT path, kind, file_id, size, modified_at, content_hash, node_id, dirty FROM local {where}");
        foreach (var (n, v) in args)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        using var r = cmd.ExecuteReader();
        var list = new List<LocalEntry>();
        while (r.Read())
        {
            list.Add(new LocalEntry(
                r.GetString(0), (LocalKind)r.GetInt32(1), r.IsDBNull(2) ? null : (byte[])r[2], r.IsDBNull(3) ? null : r.GetInt64(3),
                r.IsDBNull(4) ? null : r.GetInt64(4), r.IsDBNull(5) ? null : (byte[])r[5], r.IsDBNull(6) ? null : FromBytes((byte[])r[6]), r.GetInt64(7) == 1));
        }

        return list;
    }

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static T Scalar<T>(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return (T)cmd.ExecuteScalar()!;
    }
}
