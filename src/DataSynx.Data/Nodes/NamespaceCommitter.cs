using DataSynx.Core.Crypto;
using DataSynx.Core.Formats;
using DataSynx.Data.Usage;
using Npgsql;
using NpgsqlTypes;

namespace DataSynx.Data.Nodes;

/// <summary>
/// A node's new place: parent, encrypted name, name index and key wrapped under the parent. A mount's key comes from its
/// share, so a mount's placement has an empty <see cref="WrappedKey"/> (and every other node's has one).
/// </summary>
public sealed record Placement(Guid ParentId, byte[] EncName, byte[] NameIndex, byte[] WrappedKey);

/// <summary>The content of a new version (encryption.md §4.3, §4.5). Byte fields are opaque to the server.</summary>
public sealed record NewVersionSpec(
    Guid VersionId,
    Guid? BaseVersionId,
    long SizeBytes,
    byte[] ManifestHash,
    byte[] ManifestRoot,
    int ManifestPages,
    byte[] VersionMac,
    byte[] AuthorSig,
    short KeyGeneration,
    Guid? UploadId,
    Guid? FromVersionId,
    long ChunkCount,
    byte[] ChunkSetDigest);

/// <summary>One operation of a commit.</summary>
public abstract record CommitOp;

/// <summary>A new folder.</summary>
public sealed record CreateFolderOp(Guid NodeId, Placement Place) : CommitOp;

/// <summary>A new file with its first version.</summary>
public sealed record CreateFileOp(Guid NodeId, Placement Place, NewVersionSpec Version) : CommitOp;

/// <summary>A new version of a file.</summary>
public sealed record UpdateFileOp(Guid NodeId, long BaseSeq, NewVersionSpec Version) : CommitOp;

/// <summary>Rename and/or move (key re-wrapped under the new parent, name re-encrypted).</summary>
public sealed record MoveOp(Guid NodeId, long BaseSeq, Placement Place) : CommitOp;

/// <summary>Move to trash, with the subtree.</summary>
public sealed record DeleteOp(Guid NodeId, long BaseSeq) : CommitOp;

/// <summary>Bring back from trash, to its old place or to <see cref="NewPlace"/>.</summary>
public sealed record UndeleteOp(Guid NodeId, long BaseSeq, Placement? NewPlace) : CommitOp;

/// <summary>
/// Places a share the caller received in their own tree (F-6.2/F-6.3): a pending share becomes active, and an active one
/// whose mount went to trash can be placed again. The placement's wrapped key is empty.
/// </summary>
public sealed record CreateMountOp(Guid NodeId, Placement Place, Guid ShareId) : CommitOp;

/// <summary>A child's key and name under its parent's new key.</summary>
public sealed record RewrappedChild(Guid NodeId, byte[] WrappedKey, byte[] EncName, byte[] NameIndex);

/// <summary>A new node key (generation + 1), with every live direct child re-wrapped under it.</summary>
public sealed record RekeyOp(Guid NodeId, long BaseSeq, short NewGeneration, byte[] WrappedKey, IReadOnlyList<RewrappedChild> Children) : CommitOp;

/// <summary>Why an operation can't be applied to the current state (numbers match the protocol's ConflictReason).</summary>
public enum CommitConflictReason
{
    /// <summary>The node changed since the base the client gave.</summary>
    Changed = 1,

    /// <summary>The folder already has a live child with this name.</summary>
    NameTaken = 2,

    /// <summary>The parent doesn't exist, is in trash or isn't a folder.</summary>
    ParentMissing = 3,

    /// <summary>No such node (or, for undelete, not at the top of something in trash).</summary>
    NodeMissing = 4,

    /// <summary>A node or version with this ID already exists.</summary>
    AlreadyExists = 5,

    /// <summary>The move would put a folder inside itself.</summary>
    Cycle = 6,

    /// <summary>The version's chunks or manifest pages aren't all uploaded, or don't match what it declares.</summary>
    UploadIncomplete = 7,

    /// <summary>The version is larger than the owner's plan allows, or would take the owner over quota (F-4.8).</summary>
    QuotaExceeded = 8,
}

/// <summary>An operation that conflicts, with the node's current state if there is one.</summary>
public sealed record CommitConflict(int OperationIndex, CommitConflictReason Reason, NodeRecord? Current);

/// <summary>A request the client should never have sent (not a conflict with someone else's change). Safe to show.</summary>
public class CommitRefusedException(string message) : Exception(message);

/// <summary>An operation through a share that reaches outside it, or that only the owner may do (F-6.4).</summary>
public sealed class CommitForbiddenException(string message) : CommitRefusedException(message);

/// <summary>
/// A commit through a share by an editor (F-6.4): it may only touch the shared node's subtree (not the shared node's own
/// place), and its versions are the editor's, signed with the editor's identity key, while the owner's quota pays.
/// </summary>
/// <param name="Root">The shared node.</param>
/// <param name="Author">The editor.</param>
public sealed record CommitScope(Guid Root, Guid Author);

/// <summary>The result of a commit: either applied (position and touched nodes) or not (the first conflict).</summary>
public sealed record CommitOutcome(long Seq, IReadOnlyList<NodeRecord> Nodes, CommitConflict? Conflict)
{
    /// <summary>Whether it was applied.</summary>
    public bool Committed => Conflict is null;
}

/// <summary>
/// The commit protocol (F-4.3, sync-and-transfer.md §1.3): a list of operations applied atomically, each checked against
/// the state the client derived it from (its <c>base_seq</c>), so the server never silently picks a winner. Commits to
/// one account run one at a time (they lock its journal head), which makes every check race-free; each operation takes
/// the next journal position. An idempotency key makes a retry return the original reply instead of applying twice.
/// </summary>
public static class NamespaceCommitter
{
    /// <summary>Applies <paramref name="ops"/> for <paramref name="accountId"/>, or nothing.</summary>
    /// <param name="db">The database.</param>
    /// <param name="accountId">The namespace's owner, who is also the author of new versions.</param>
    /// <param name="deviceId">The device committing.</param>
    /// <param name="idempotencyKey">16 bytes the client chose for this logical commit.</param>
    /// <param name="requestHash">A hash of the whole request: the same key with a different request is refused.</param>
    /// <param name="ops">The operations, in order.</param>
    /// <param name="serialize">Turns a successful outcome into the reply to keep for retries.</param>
    /// <param name="now">The time to record.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <param name="scope">For an editor's commit through a share (F-6.4): the subtree it may touch, and its author.</param>
    /// <returns>The outcome, or, for a retry of an earlier successful commit, the reply kept from it.</returns>
    /// <exception cref="CommitRefusedException">An invalid request (e.g. operating on the root, a forged signature).</exception>
    public static async Task<(CommitOutcome? Outcome, byte[]? Replay)> CommitAsync(
        NpgsqlDataSource db, Guid accountId, Guid deviceId, byte[] idempotencyKey, byte[] requestHash, IReadOnlyList<CommitOp> ops,
        Func<CommitOutcome, byte[]> serialize, DateTimeOffset now, CancellationToken cancellationToken, CommitScope? scope = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(ops);
        ArgumentNullException.ThrowIfNull(serialize);
        return await Transient.RetryAsync(() => CommitOnceAsync(db, accountId, deviceId, idempotencyKey, requestHash, ops, serialize, now, scope, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(CommitOutcome? Outcome, byte[]? Replay)> CommitOnceAsync(
        NpgsqlDataSource db, Guid accountId, Guid deviceId, byte[] idempotencyKey, byte[] requestHash, IReadOnlyList<CommitOp> ops,
        Func<CommitOutcome, byte[]> serialize, DateTimeOffset now, CommitScope? scope, CancellationToken cancellationToken)
    {
        await using var c = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var run = new Run(c, tx, accountId, deviceId, now, scope, cancellationToken);

        // One commit per account at a time: everything below sees a stable namespace.
        await using (var lockHead = run.Command("SELECT seq FROM namespace_heads WHERE account_id = @a FOR UPDATE"))
        {
            if (await lockHead.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not long)
            {
                throw new CommitRefusedException("No namespace.");
            }
        }

        await using (var earlier = run.Command("SELECT request_hash, response FROM commit_requests WHERE account_id = @a AND idempotency_key = @k"))
        {
            earlier.Parameters.AddWithValue("k", idempotencyKey);
            await using var r = await earlier.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return ((byte[])r[0]).AsSpan().SequenceEqual(requestHash)
                    ? (null, (byte[])r[1])
                    : throw new CommitRefusedException("This idempotency key was already used for a different request.");
            }
        }

        var touched = new List<Guid>();
        long seq = 0;
        for (var i = 0; i < ops.Count; i++)
        {
            await run.CheckScopeAsync(ops[i]).ConfigureAwait(false);
            var (reason, conflictNode, positions) = ops[i] switch
            {
                CreateFolderOp op => await run.CreateFolderAsync(op).ConfigureAwait(false),
                CreateFileOp op => await run.CreateFileAsync(op).ConfigureAwait(false),
                UpdateFileOp op => await run.UpdateFileAsync(op).ConfigureAwait(false),
                MoveOp op => await run.MoveAsync(op).ConfigureAwait(false),
                DeleteOp op => await run.DeleteAsync(op).ConfigureAwait(false),
                UndeleteOp op => await run.UndeleteAsync(op).ConfigureAwait(false),
                RekeyOp op => await run.RekeyAsync(op).ConfigureAwait(false),
                CreateMountOp op => await run.CreateMountAsync(op).ConfigureAwait(false),
                _ => throw new CommitRefusedException("Unknown operation."),
            };
            if (reason is { } why)
            {
                var current = conflictNode is { } id ? (await NamespaceReader.NodesAsync(c, tx, accountId, [id], cancellationToken).ConfigureAwait(false)).FirstOrDefault() : null;
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return (new CommitOutcome(0, [], new CommitConflict(i, why, current)), null);
            }

            foreach (var (node, position) in positions)
            {
                touched.Add(node);
                seq = position;
            }
        }

        var nodes = await NamespaceReader.NodesAsync(c, tx, accountId, touched, cancellationToken).ConfigureAwait(false);
        var outcome = new CommitOutcome(seq, nodes, null);
        await using (var keep = run.Command("INSERT INTO commit_requests (account_id, idempotency_key, request_hash, response, created_at) VALUES (@a, @k, @h, @r, @now)"))
        {
            keep.Parameters.AddWithValue("k", idempotencyKey);
            keep.Parameters.AddWithValue("h", requestHash);
            keep.Parameters.AddWithValue("r", serialize(outcome));
            keep.Parameters.AddWithValue("now", now);
            await keep.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return (outcome, null);
    }

    /// <summary>The digest a version declares for its chunk set: BLAKE3 of its distinct chunk IDs, sorted bytewise, concatenated.</summary>
    public static byte[] ChunkSetDigest(IEnumerable<byte[]> chunkIds) => Core.Formats.ChunkSet.Digest(chunkIds);

    private readonly record struct NodeRow(Guid NodeId, Guid? ParentId, short Kind, short KeyGeneration, long Seq, bool Deleted, Guid? TrashedBy, Guid? CurrentVersionId);

    /// <summary>One commit's transaction and the operations' SQL.</summary>
    private sealed class Run(NpgsqlConnection c, NpgsqlTransaction tx, Guid account, Guid device, DateTimeOffset now, CommitScope? scope, CancellationToken ct)
    {
        /// <summary>Whose versions these are: the editor through a share, else the owner.</summary>
        private Guid Author => scope?.Author ?? account;

        /// <summary>
        /// Through a share, every node an operation touches must be inside the shared subtree, and the shared node's own
        /// place (move, trash) and keys are the owner's. Commits to one account run one at a time, so this can't race.
        /// </summary>
        public async Task CheckScopeAsync(CommitOp op)
        {
            if (scope is null)
            {
                return;
            }

            var (nodes, places) = op switch
            {
                CreateFolderOp o => (Array.Empty<Guid>(), new[] { o.Place.ParentId }),
                CreateFileOp o => ([], [o.Place.ParentId]),
                UpdateFileOp o => ([o.NodeId], []),
                MoveOp o => (new[] { o.NodeId }, new[] { o.Place.ParentId }),
                DeleteOp o => ([o.NodeId], []),
                UndeleteOp o => ([o.NodeId], o.NewPlace is { } p ? [p.ParentId] : []),
                _ => throw new CommitForbiddenException("Only the owner re-keys or places shares."),
            };
            if (nodes.Contains(scope.Root) && op is not UpdateFileOp)
            {
                throw new CommitForbiddenException("The shared item itself can only be moved or trashed by its owner.");
            }

            foreach (var id in nodes.Concat(places))
            {
                await using var cmd = Command("""
                    WITH RECURSIVE up(node_id, parent_id, kind) AS (
                        SELECT node_id, parent_id, kind FROM nodes WHERE account_id = @a AND node_id = @n AND purged_at IS NULL
                        UNION ALL
                        SELECT p.node_id, p.parent_id, p.kind FROM nodes p JOIN up ON p.node_id = up.parent_id WHERE p.account_id = @a AND up.node_id <> @root)
                    SELECT EXISTS (SELECT 1 FROM up WHERE node_id = @root) AND NOT EXISTS (SELECT 1 FROM up WHERE kind = 3)
                    """);
                cmd.Parameters.AddWithValue("n", id);
                cmd.Parameters.AddWithValue("root", scope.Root);
                if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not true)
                {
                    throw new CommitForbiddenException("That's outside the share.");
                }
            }
        }

        public NpgsqlCommand Command(string sql)
        {
            var cmd = new NpgsqlCommand(sql, c, tx);
            cmd.Parameters.AddWithValue("a", account);
            return cmd;
        }

        private static (CommitConflictReason?, Guid?, IReadOnlyList<(Guid, long)>) Conflict(CommitConflictReason reason, Guid? node = null) => (reason, node, []);

        public async Task<(CommitConflictReason?, Guid?, IReadOnlyList<(Guid, long)>)> CreateFolderAsync(CreateFolderOp op)
        {
            KeyFits(1, op.Place);
            if (await CheckNewNodeAsync(op.NodeId, op.Place).ConfigureAwait(false) is { } conflict)
            {
                return conflict;
            }

            var seq = await JournalAsync(new JournalEntry(JournalOp.Create, op.NodeId)).ConfigureAwait(false);
            await using var cmd = Command("INSERT INTO nodes (account_id, node_id, parent_id, kind, enc_name, name_index, wrapped_key, seq, created_at) VALUES (@a, @n, @p, 1, @name, @idx, @key, @seq, @now)");
            AddPlace(cmd, op.NodeId, op.Place, seq);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return (null, null, [(op.NodeId, seq)]);
        }

        public async Task<(CommitConflictReason?, Guid?, IReadOnlyList<(Guid, long)>)> CreateFileAsync(CreateFileOp op)
        {
            KeyFits(2, op.Place);
            if (await CheckNewNodeAsync(op.NodeId, op.Place).ConfigureAwait(false) is { } conflict)
            {
                return conflict;
            }

            if (op.Version.BaseVersionId is not null || op.Version.KeyGeneration != 0)
            {
                throw new CommitRefusedException("A new file's first version has no base version and key generation 0.");
            }

            if (await CheckVersionAsync(op.NodeId, op.Version).ConfigureAwait(false) is { } bad)
            {
                return Conflict(bad);
            }

            var seq = await JournalAsync(new JournalEntry(JournalOp.Create, op.NodeId, op.Version.VersionId)).ConfigureAwait(false);
            if (await InsertVersionAsync(op.NodeId, op.Version).ConfigureAwait(false) is { } refused)
            {
                return Conflict(refused);
            }

            await using var cmd = Command("INSERT INTO nodes (account_id, node_id, parent_id, kind, enc_name, name_index, wrapped_key, current_version_id, seq, created_at) VALUES (@a, @n, @p, 2, @name, @idx, @key, @v, @seq, @now)");
            AddPlace(cmd, op.NodeId, op.Place, seq);
            cmd.Parameters.AddWithValue("v", op.Version.VersionId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return (null, null, [(op.NodeId, seq)]);
        }

        public async Task<(CommitConflictReason?, Guid?, IReadOnlyList<(Guid, long)>)> UpdateFileAsync(UpdateFileOp op)
        {
            var node = await NodeAsync(op.NodeId).ConfigureAwait(false);
            if (node is not { Deleted: false } n || n.Kind != 2)
            {
                return Conflict(CommitConflictReason.NodeMissing, node?.NodeId);
            }

            if (n.Seq != op.BaseSeq || op.Version.BaseVersionId != n.CurrentVersionId || op.Version.KeyGeneration != n.KeyGeneration)
            {
                return Conflict(CommitConflictReason.Changed, n.NodeId);
            }

            if (await CheckVersionAsync(op.NodeId, op.Version).ConfigureAwait(false) is { } bad)
            {
                return Conflict(bad, n.NodeId);
            }

            var seq = await JournalAsync(new JournalEntry(JournalOp.Update, op.NodeId, op.Version.VersionId)).ConfigureAwait(false);
            if (await InsertVersionAsync(op.NodeId, op.Version).ConfigureAwait(false) is { } refused)
            {
                return Conflict(refused, n.NodeId);
            }

            // The superseded version stays in history for the tier's retention period (D-25, D-44).
            await using (var expire = Command("""
                UPDATE versions SET expires_at = @now + make_interval(days => (SELECT t.version_retention_days FROM accounts x JOIN tiers t ON t.id = x.tier_id WHERE x.id = @a))
                WHERE account_id = @a AND version_id = @old
                """))
            {
                expire.Parameters.AddWithValue("now", now);
                expire.Parameters.AddWithValue("old", n.CurrentVersionId!.Value);
                await expire.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using var cmd = Command("UPDATE nodes SET current_version_id = @v, seq = @seq WHERE account_id = @a AND node_id = @n");
            cmd.Parameters.AddWithValue("v", op.Version.VersionId);
            cmd.Parameters.AddWithValue("seq", seq);
            cmd.Parameters.AddWithValue("n", op.NodeId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return (null, null, [(op.NodeId, seq)]);
        }

        public async Task<(CommitConflictReason?, Guid?, IReadOnlyList<(Guid, long)>)> MoveAsync(MoveOp op)
        {
            var node = await NodeAsync(op.NodeId).ConfigureAwait(false);
            if (node is not { Deleted: false } n)
            {
                return Conflict(CommitConflictReason.NodeMissing, node?.NodeId);
            }

            RefuseRoot(n, "moved or renamed");
            KeyFits(n.Kind, op.Place);
            if (n.Seq != op.BaseSeq)
            {
                return Conflict(CommitConflictReason.Changed, n.NodeId);
            }

            if (await CheckPlaceAsync(op.Place, op.NodeId).ConfigureAwait(false) is { } conflict)
            {
                return conflict;
            }

            if (n.Kind != 2 && await IsInSubtreeAsync(op.Place.ParentId, op.NodeId).ConfigureAwait(false))
            {
                return Conflict(CommitConflictReason.Cycle, n.NodeId);
            }

            var seq = await JournalAsync(new JournalEntry(JournalOp.Move, op.NodeId, FromParentId: n.ParentId)).ConfigureAwait(false);
            await using var cmd = Command("UPDATE nodes SET parent_id = @p, enc_name = @name, name_index = @idx, wrapped_key = @key, seq = @seq WHERE account_id = @a AND node_id = @n");
            AddPlace(cmd, op.NodeId, op.Place, seq);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return (null, null, [(op.NodeId, seq)]);
        }

        public async Task<(CommitConflictReason?, Guid?, IReadOnlyList<(Guid, long)>)> DeleteAsync(DeleteOp op)
        {
            var node = await NodeAsync(op.NodeId).ConfigureAwait(false);
            if (node is not { Deleted: false } n)
            {
                return Conflict(CommitConflictReason.NodeMissing, node?.NodeId);
            }

            RefuseRoot(n, "deleted");
            if (n.Seq != op.BaseSeq)
            {
                return Conflict(CommitConflictReason.Changed, n.NodeId);
            }

            // The subtree goes to trash with it; only the node itself gets a new position (its change covers the rest).
            var seq = await JournalAsync(new JournalEntry(JournalOp.Delete, op.NodeId)).ConfigureAwait(false);
            await using var cmd = Command("""
                WITH RECURSIVE sub AS (
                    SELECT node_id FROM nodes WHERE account_id = @a AND node_id = @n
                    UNION ALL
                    SELECT c.node_id FROM nodes c JOIN sub ON c.parent_id = sub.node_id WHERE c.account_id = @a AND c.deleted_at IS NULL)
                UPDATE nodes SET deleted_at = @now, trashed_by = @n, seq = CASE WHEN node_id = @n THEN @seq ELSE seq END
                WHERE account_id = @a AND node_id IN (SELECT node_id FROM sub)
                """);
            cmd.Parameters.AddWithValue("n", op.NodeId);
            cmd.Parameters.AddWithValue("now", now);
            cmd.Parameters.AddWithValue("seq", seq);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return (null, null, [(op.NodeId, seq)]);
        }

        public async Task<(CommitConflictReason?, Guid?, IReadOnlyList<(Guid, long)>)> UndeleteAsync(UndeleteOp op)
        {
            var node = await NodeAsync(op.NodeId).ConfigureAwait(false);
            if (node is not { Deleted: true } n || n.TrashedBy != n.NodeId)
            {
                // Not in trash, or in trash only because an ancestor is: restore that ancestor instead.
                return Conflict(CommitConflictReason.NodeMissing, node?.NodeId);
            }

            if (n.Seq != op.BaseSeq)
            {
                return Conflict(CommitConflictReason.Changed, n.NodeId);
            }

            if (n.Kind == 3 && await LiveMountOfSameShareAsync(op.NodeId).ConfigureAwait(false) is { } other)
            {
                return Conflict(CommitConflictReason.AlreadyExists, other); // the share was placed again meanwhile
            }

            // Check first (the node and its subtree are still in trash, so they never collide with themselves).
            if (op.NewPlace is { } place)
            {
                KeyFits(n.Kind, place);
                if (await CheckPlaceAsync(place, op.NodeId).ConfigureAwait(false) is { } conflict)
                {
                    return conflict;
                }

                if (n.Kind != 2 && await IsInSubtreeAsync(place.ParentId, op.NodeId).ConfigureAwait(false))
                {
                    return Conflict(CommitConflictReason.Cycle, n.NodeId);
                }
            }
            else
            {
                await using var old = Command("SELECT name_index FROM nodes WHERE account_id = @a AND node_id = @n");
                old.Parameters.AddWithValue("n", op.NodeId);
                var nameIndex = (byte[])(await old.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
                if (await ParentProblemAsync(n.ParentId!.Value).ConfigureAwait(false) is { } missing)
                {
                    return Conflict(missing, n.NodeId);
                }

                if (await NameTakenAsync(n.ParentId!.Value, nameIndex, op.NodeId).ConfigureAwait(false) is { } sibling)
                {
                    return Conflict(CommitConflictReason.NameTaken, sibling);
                }
            }

            // Then move it (while still in trash, outside the name index) and bring the subtree back.
            var seq = await JournalAsync(new JournalEntry(JournalOp.Undelete, op.NodeId, FromParentId: op.NewPlace is null ? null : n.ParentId)).ConfigureAwait(false);
            await using (var cmd = op.NewPlace is null
                ? Command("UPDATE nodes SET seq = @seq WHERE account_id = @a AND node_id = @n")
                : Command("UPDATE nodes SET parent_id = @p, enc_name = @name, name_index = @idx, wrapped_key = @key, seq = @seq WHERE account_id = @a AND node_id = @n"))
            {
                if (op.NewPlace is { } p)
                {
                    AddPlace(cmd, op.NodeId, p, seq);
                }
                else
                {
                    cmd.Parameters.AddWithValue("n", op.NodeId);
                    cmd.Parameters.AddWithValue("seq", seq);
                }

                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            // The subtree comes back at new journal positions, parents first, so the change feed carries it: a client that
            // saw the delete only saw the top node go (sync-and-transfer.md §1.3).
            var restored = new List<Guid>();
            await using (var list = Command("""
                WITH RECURSIVE sub(node_id, depth) AS (
                    SELECT node_id, 0 FROM nodes WHERE account_id = @a AND node_id = @n
                    UNION ALL
                    SELECT c.node_id, sub.depth + 1 FROM nodes c JOIN sub ON c.parent_id = sub.node_id WHERE c.account_id = @a AND c.trashed_by = @n)
                SELECT node_id FROM sub WHERE node_id <> @n ORDER BY depth, node_id
                """))
            {
                list.Parameters.AddWithValue("n", op.NodeId);
                await using var reader = await list.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    restored.Add(reader.GetGuid(0));
                }
            }

            IReadOnlyList<long> positions = [];
            if (restored.Count > 0)
            {
                positions = await NamespaceJournal.AppendAsync(c, tx, account, device, [.. restored.Select(id => new JournalEntry(JournalOp.Undelete, id))], now, ct).ConfigureAwait(false);
                await using var stamp = Command("UPDATE nodes n SET seq = p.seq FROM unnest(@ids, @seqs) AS p(node_id, seq) WHERE n.account_id = @a AND n.node_id = p.node_id");
                stamp.Parameters.AddWithValue("ids", restored.ToArray());
                stamp.Parameters.AddWithValue("seqs", positions.ToArray());
                await stamp.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var restore = Command("UPDATE nodes SET deleted_at = NULL, trashed_by = NULL WHERE account_id = @a AND trashed_by = @n"))
            {
                restore.Parameters.AddWithValue("n", op.NodeId);
                await restore.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            return (null, null, [(op.NodeId, seq), .. restored.Zip(positions)]);
        }

        public async Task<(CommitConflictReason?, Guid?, IReadOnlyList<(Guid, long)>)> RekeyAsync(RekeyOp op)
        {
            var node = await NodeAsync(op.NodeId).ConfigureAwait(false);
            if (node is not { Deleted: false } n)
            {
                return Conflict(CommitConflictReason.NodeMissing, node?.NodeId);
            }

            RefuseRoot(n, "re-keyed (change the account's keys instead)");
            if (n.Kind == 3)
            {
                throw new CommitRefusedException("A mount is re-keyed by its owner, not here.");
            }

            if (n.Seq != op.BaseSeq)
            {
                return Conflict(CommitConflictReason.Changed, n.NodeId);
            }

            if (op.NewGeneration != n.KeyGeneration + 1)
            {
                throw new CommitRefusedException("The new key generation must be the current one plus one (at most 255).");
            }

            // Every live direct child must be re-wrapped, exactly once; a different set means the folder changed.
            var live = new Dictionary<Guid, short>();
            await using (var children = Command("SELECT node_id, kind FROM nodes WHERE account_id = @a AND parent_id = @n AND deleted_at IS NULL"))
            {
                children.Parameters.AddWithValue("n", op.NodeId);
                await using var r = await children.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    live[r.GetGuid(0)] = r.GetInt16(1);
                }
            }

            if (op.Children.Count != live.Count || !op.Children.Select(ch => ch.NodeId).ToHashSet().SetEquals(live.Keys))
            {
                return Conflict(CommitConflictReason.Changed, n.NodeId);
            }

            // Mounts have no wrapped key (theirs comes from the share); every other child needs its new one.
            if (op.Children.Any(ch => (live[ch.NodeId] == 3) != (ch.WrappedKey.Length == 0)))
            {
                throw new CommitRefusedException("Every re-wrapped child except a mount needs its new wrapped key (and a mount none).");
            }

            var positions = new List<(Guid, long)>();
            var seq = await JournalAsync(new JournalEntry(JournalOp.Rekey, op.NodeId)).ConfigureAwait(false);
            positions.Add((op.NodeId, seq));
            await using (var cmd = Command("UPDATE nodes SET wrapped_key = @key, key_generation = @g, seq = @seq WHERE account_id = @a AND node_id = @n"))
            {
                cmd.Parameters.AddWithValue("key", op.WrappedKey);
                cmd.Parameters.AddWithValue("g", op.NewGeneration);
                cmd.Parameters.AddWithValue("seq", seq);
                cmd.Parameters.AddWithValue("n", op.NodeId);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            // Children get new names (the folder's NameKey changed) and keys; free their name indexes first, so swapping
            // names between siblings can't trip the uniqueness index half-way.
            await using (var free = Command("UPDATE nodes SET deleted_at = @now, trashed_by = node_id WHERE account_id = @a AND parent_id = @n AND deleted_at IS NULL"))
            {
                free.Parameters.AddWithValue("n", op.NodeId);
                free.Parameters.AddWithValue("now", now);
                await free.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            foreach (var child in op.Children)
            {
                var childSeq = await JournalAsync(new JournalEntry(JournalOp.Rekey, child.NodeId)).ConfigureAwait(false);
                positions.Add((child.NodeId, childSeq));
                await using var cmd = Command("UPDATE nodes SET wrapped_key = CASE WHEN kind = 3 THEN NULL ELSE @key END, enc_name = @name, name_index = @idx, deleted_at = NULL, trashed_by = NULL, seq = @seq WHERE account_id = @a AND node_id = @n");
                cmd.Parameters.AddWithValue("key", child.WrappedKey);
                cmd.Parameters.AddWithValue("name", child.EncName);
                cmd.Parameters.AddWithValue("idx", child.NameIndex);
                cmd.Parameters.AddWithValue("seq", childSeq);
                cmd.Parameters.AddWithValue("n", child.NodeId);
                try
                {
                    await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
                catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
                {
                    throw new CommitRefusedException("Two children were given the same name index.");
                }
            }

            return (null, null, positions);
        }

        // ---- Checks ----

        private async Task<(CommitConflictReason?, Guid?, IReadOnlyList<(Guid, long)>)?> CheckNewNodeAsync(Guid nodeId, Placement place)
        {
            await using (var exists = Command("SELECT EXISTS (SELECT 1 FROM nodes WHERE account_id = @a AND node_id = @n)"))
            {
                exists.Parameters.AddWithValue("n", nodeId);
                if (await exists.ExecuteScalarAsync(ct).ConfigureAwait(false) is true)
                {
                    return Conflict(CommitConflictReason.AlreadyExists, nodeId);
                }
            }

            return await CheckPlaceAsync(place, nodeId).ConfigureAwait(false);
        }

        private async Task<(CommitConflictReason?, Guid?, IReadOnlyList<(Guid, long)>)?> CheckPlaceAsync(Placement place, Guid self)
        {
            if (place.ParentId == self)
            {
                return Conflict(CommitConflictReason.Cycle, self);
            }

            if (await ParentProblemAsync(place.ParentId).ConfigureAwait(false) is { } missing)
            {
                return Conflict(missing, place.ParentId);
            }

            return await NameTakenAsync(place.ParentId, place.NameIndex, self).ConfigureAwait(false) is { } sibling
                ? Conflict(CommitConflictReason.NameTaken, sibling)
                : null;
        }

        private async Task<CommitConflictReason?> ParentProblemAsync(Guid parentId)
        {
            await using var cmd = Command("SELECT kind = 1 AND deleted_at IS NULL FROM nodes WHERE account_id = @a AND node_id = @p");
            cmd.Parameters.AddWithValue("p", parentId);
            return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is true ? null : CommitConflictReason.ParentMissing;
        }

        /// <summary>The live sibling already using this name, if any.</summary>
        private async Task<Guid?> NameTakenAsync(Guid parentId, byte[] nameIndex, Guid self)
        {
            await using var cmd = Command("SELECT node_id FROM nodes WHERE account_id = @a AND parent_id = @p AND name_index = @idx AND deleted_at IS NULL AND node_id <> @self");
            cmd.Parameters.AddWithValue("p", parentId);
            cmd.Parameters.AddWithValue("idx", nameIndex);
            cmd.Parameters.AddWithValue("self", self);
            return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as Guid?;
        }

        /// <summary>Whether <paramref name="candidate"/> is <paramref name="ancestor"/> or below it.</summary>
        private async Task<bool> IsInSubtreeAsync(Guid candidate, Guid ancestor)
        {
            await using var cmd = Command("""
                WITH RECURSIVE up AS (
                    SELECT node_id, parent_id FROM nodes WHERE account_id = @a AND node_id = @c
                    UNION ALL
                    SELECT p.node_id, p.parent_id FROM nodes p JOIN up ON p.node_id = up.parent_id WHERE p.account_id = @a)
                SELECT EXISTS (SELECT 1 FROM up WHERE node_id = @anc)
                """);
            cmd.Parameters.AddWithValue("c", candidate);
            cmd.Parameters.AddWithValue("anc", ancestor);
            return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
        }

        private async Task<CommitConflictReason?> CheckVersionAsync(Guid nodeId, NewVersionSpec v)
        {
            await using (var exists = Command("SELECT EXISTS (SELECT 1 FROM versions WHERE account_id = @a AND version_id = @v)"))
            {
                exists.Parameters.AddWithValue("v", v.VersionId);
                if (await exists.ExecuteScalarAsync(ct).ConfigureAwait(false) is true)
                {
                    return CommitConflictReason.AlreadyExists;
                }
            }

            // Integrity (encryption.md §4.5): the manifest hash is the sealed root's, and the author (the caller) signed
            // exactly these fields. Clients check the MAC; the server can check this much without keys.
            if (!Blake3Hashing.Hash(v.ManifestRoot).AsSpan().SequenceEqual(v.ManifestHash))
            {
                throw new CommitRefusedException("manifest_hash isn't the BLAKE3 of manifest_root.");
            }

            byte[] authorKey;
            await using (var key = Command("SELECT identity_ed25519_pub FROM accounts WHERE id = @author"))
            {
                key.Parameters.AddWithValue("author", Author);
                authorKey = (byte[])(await key.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
            }

            try
            {
                VersionIntegrity.VerifySignature(authorKey, new VersionFields(nodeId, v.VersionId, new Hash256(v.ManifestHash), v.BaseVersionId, Author), v.AuthorSig);
            }
            catch (InvalidDataException)
            {
                throw new CommitRefusedException("author_sig doesn't verify with the account's identity key.");
            }

            if (v.UploadId is { } upload)
            {
                return await CheckUploadAsync(nodeId, v, upload).ConfigureAwait(false);
            }

            if (v.ManifestPages != 0)
            {
                // Pages are sealed to their version ID, so a new version can't reuse another's: they come through an upload.
                return CommitConflictReason.UploadIncomplete;
            }

            await using var source = Command("SELECT chunk_count, chunk_set_digest FROM versions WHERE account_id = @a AND version_id = @src FOR SHARE");
            source.Parameters.AddWithValue("src", v.FromVersionId!.Value);
            await using var r = await source.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await r.ReadAsync(ct).ConfigureAwait(false))
            {
                return CommitConflictReason.UploadIncomplete;
            }

            return r.GetInt64(0) == v.ChunkCount && ((byte[])r[1]).AsSpan().SequenceEqual(v.ChunkSetDigest) ? null : CommitConflictReason.UploadIncomplete;
        }

        /// <summary>
        /// A version whose content came through an upload session (F-4.4): the session is this version's, still open, and
        /// declared exactly the chunk set the version declares; every one of those chunks is stored, and every manifest page
        /// is uploaded and confirmed by the store.
        /// </summary>
        private async Task<CommitConflictReason?> CheckUploadAsync(Guid nodeId, NewVersionSpec v, Guid upload)
        {
            await using (var session = Command("SELECT node_id = @n AND version_id = @v AND uploader_account_id IS NOT DISTINCT FROM @uploader, committed_at IS NULL AND expires_at > @now FROM upload_sessions WHERE account_id = @a AND upload_id = @u FOR UPDATE"))
            {
                session.Parameters.Add(new NpgsqlParameter<Guid?>("uploader", scope?.Author) { NpgsqlDbType = NpgsqlDbType.Uuid });
                session.Parameters.AddWithValue("n", nodeId);
                session.Parameters.AddWithValue("v", v.VersionId);
                session.Parameters.AddWithValue("now", now);
                session.Parameters.AddWithValue("u", upload);
                await using var r = await session.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (!await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    return CommitConflictReason.UploadIncomplete;
                }

                if (!r.GetBoolean(0))
                {
                    throw new CommitRefusedException("The upload session belongs to another version, or to someone else.");
                }

                if (!r.GetBoolean(1))
                {
                    return CommitConflictReason.UploadIncomplete; // committed or expired
                }
            }

            var declared = new List<byte[]>();
            await using (var chunks = Command("SELECT chunk_id FROM upload_session_chunks WHERE account_id = @a AND upload_id = @u"))
            {
                chunks.Parameters.AddWithValue("u", upload);
                await using var r = await chunks.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    declared.Add((byte[])r[0]);
                }
            }

            if (declared.Count != v.ChunkCount || !ChunkSetDigest(declared).AsSpan().SequenceEqual(v.ChunkSetDigest))
            {
                return CommitConflictReason.UploadIncomplete;
            }

            await using (var unstored = Command("SELECT EXISTS (SELECT 1 FROM upload_session_chunks s WHERE s.account_id = @a AND s.upload_id = @u AND NOT EXISTS (SELECT 1 FROM chunks k WHERE k.account_id = @a AND k.chunk_id = s.chunk_id))"))
            {
                unstored.Parameters.AddWithValue("u", upload);
                if (await unstored.ExecuteScalarAsync(ct).ConfigureAwait(false) is true)
                {
                    return CommitConflictReason.UploadIncomplete;
                }
            }

            await using var pages = Command("SELECT count(*), count(*) FILTER (WHERE verified_at IS NOT NULL AND upload_id = @u), coalesce(max(page_index), -1) FROM manifest_pages WHERE account_id = @a AND version_id = @v");
            pages.Parameters.AddWithValue("u", upload);
            pages.Parameters.AddWithValue("v", v.VersionId);
            await using var p = await pages.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await p.ReadAsync(ct).ConfigureAwait(false);
            var (count, verified, max) = (p.GetInt64(0), p.GetInt64(1), p.GetInt32(2));
            return count == v.ManifestPages && verified == count && max == count - 1 ? null : CommitConflictReason.UploadIncomplete;
        }

        /// <summary>
        /// Records the version, takes its chunk references and charges it to the owner's usage. Returns why the commit
        /// must not proceed, if it mustn't:
        /// <list type="bullet">
        /// <item><see cref="CommitConflictReason.UploadIncomplete"/>: a chunk it needs is no longer there. Garbage
        /// collection (F-4.7) deletes unreferenced chunks concurrently, and whichever of the two locks a chunk row first
        /// wins: GC only deletes rows still unreferenced once it holds the lock, and a reference taken here only counts
        /// rows that still exist.</item>
        /// <item><see cref="CommitConflictReason.QuotaExceeded"/>: the version is larger than the plan allows, or would
        /// take the owner over quota (F-4.8). Checked last, under the usage row's lock, once the bytes it adds are known
        /// (chunks are locked before usage everywhere, so this never deadlocks with retention).</item>
        /// </list>
        /// </summary>
        private async Task<CommitConflictReason?> InsertVersionAsync(Guid nodeId, NewVersionSpec v)
        {
            await using (var cmd = Command("""
                INSERT INTO versions (account_id, version_id, node_id, base_version_id, size_bytes, stored_bytes, manifest_hash, manifest_root, manifest_pages,
                                      version_mac, author_account_id, author_sig, device_id, key_generation, created_at, chunk_count, chunk_set_digest)
                VALUES (@a, @v, @n, @base, @size, 0, @hash, @root, @pages, @mac, @author, @sig, @d, @g, @now, @count, @digest)
                """))
            {
                cmd.Parameters.AddWithValue("author", Author);
                cmd.Parameters.AddWithValue("v", v.VersionId);
                cmd.Parameters.AddWithValue("n", nodeId);
                cmd.Parameters.Add(new NpgsqlParameter<Guid?>("base", v.BaseVersionId) { NpgsqlDbType = NpgsqlDbType.Uuid });
                cmd.Parameters.AddWithValue("size", v.SizeBytes);
                cmd.Parameters.AddWithValue("hash", v.ManifestHash);
                cmd.Parameters.AddWithValue("root", v.ManifestRoot);
                cmd.Parameters.AddWithValue("pages", v.ManifestPages);
                cmd.Parameters.AddWithValue("mac", v.VersionMac);
                cmd.Parameters.AddWithValue("sig", v.AuthorSig);
                cmd.Parameters.AddWithValue("d", device);
                cmd.Parameters.AddWithValue("g", v.KeyGeneration);
                cmd.Parameters.AddWithValue("now", now);
                cmd.Parameters.AddWithValue("count", v.ChunkCount);
                cmd.Parameters.AddWithValue("digest", v.ChunkSetDigest);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            // The version's chunk set: from its upload session, or (a restore or copy) the same chunks as its source.
            int referenced;
            await using (var chunks = v.UploadId is not null
                ? Command("INSERT INTO version_chunks (account_id, version_id, chunk_id) SELECT account_id, @v, chunk_id FROM upload_session_chunks WHERE account_id = @a AND upload_id = @src")
                : Command("INSERT INTO version_chunks (account_id, version_id, chunk_id) SELECT account_id, @v, chunk_id FROM version_chunks WHERE account_id = @a AND version_id = @src"))
            {
                chunks.Parameters.AddWithValue("v", v.VersionId);
                chunks.Parameters.AddWithValue("src", v.UploadId ?? v.FromVersionId!.Value);
                referenced = await chunks.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            if (referenced != v.ChunkCount)
            {
                return CommitConflictReason.UploadIncomplete; // the source version went (retention) between the check and here
            }

            // Reference counts change in the same transaction. Chunks no version referenced before are the bytes this
            // version adds to storage.
            long addedBytes;
            await using (var added = Command("""
                SELECT coalesce(sum(k.length) FILTER (WHERE k.refcount = 0), 0)::bigint FROM chunks k
                JOIN version_chunks vc ON vc.account_id = k.account_id AND vc.chunk_id = k.chunk_id
                WHERE vc.account_id = @a AND vc.version_id = @v
                """))
            {
                added.Parameters.AddWithValue("v", v.VersionId);
                var bytes = addedBytes = (long)(await added.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
                await using var stored = Command("UPDATE versions SET stored_bytes = @b WHERE account_id = @a AND version_id = @v");
                stored.Parameters.AddWithValue("b", bytes);
                stored.Parameters.AddWithValue("v", v.VersionId);
                await stored.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            // Chunk rows are locked in key order (as every writer does) before the counts change.
            await using (var lockChunks = Command("SELECT 1 FROM chunks k JOIN version_chunks vc ON vc.account_id = k.account_id AND vc.chunk_id = k.chunk_id WHERE vc.account_id = @a AND vc.version_id = @v ORDER BY k.chunk_id FOR UPDATE OF k"))
            {
                lockChunks.Parameters.AddWithValue("v", v.VersionId);
                await lockChunks.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var refs = Command("UPDATE chunks k SET refcount = k.refcount + 1 FROM version_chunks vc WHERE vc.account_id = @a AND vc.version_id = @v AND k.account_id = @a AND k.chunk_id = vc.chunk_id"))
            {
                refs.Parameters.AddWithValue("v", v.VersionId);
                if (await refs.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != referenced)
                {
                    return CommitConflictReason.UploadIncomplete; // a chunk was collected in the meantime
                }
            }

            try
            {
                await Quotas.EnsureFitsAsync(c, tx, account, v.SizeBytes, addedBytes, v.SizeBytes, ct).ConfigureAwait(false);
            }
            catch (QuotaExceededException)
            {
                return CommitConflictReason.QuotaExceeded;
            }

            await using (var usage = Command("UPDATE usage_current SET logical_bytes = logical_bytes + @l, physical_bytes = physical_bytes + @p, updated_at = @now WHERE account_id = @a"))
            {
                usage.Parameters.AddWithValue("l", v.SizeBytes);
                usage.Parameters.AddWithValue("p", addedBytes);
                usage.Parameters.AddWithValue("now", now);
                await usage.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            if (v.UploadId is { } done)
            {
                await using var close = Command("UPDATE upload_sessions SET committed_at = @now WHERE account_id = @a AND upload_id = @u");
                close.Parameters.AddWithValue("now", now);
                close.Parameters.AddWithValue("u", done);
                await close.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            return null;
        }

        public async Task<(CommitConflictReason?, Guid?, IReadOnlyList<(Guid, long)>)> CreateMountAsync(CreateMountOp op)
        {
            KeyFits(3, op.Place);
            await using (var share = Command("SELECT status, expires_at IS NOT NULL AND expires_at <= @now FROM shares WHERE share_id = @s AND recipient_account_id = @a FOR UPDATE"))
            {
                share.Parameters.AddWithValue("s", op.ShareId);
                share.Parameters.AddWithValue("now", now);
                await using var r = await share.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (!await r.ReadAsync(ct).ConfigureAwait(false) || r.GetInt16(0) is not (2 or 3) || r.GetBoolean(1))
                {
                    throw new CommitRefusedException("No share to place: it isn't yours, or it was declined, revoked or has expired.");
                }
            }

            if (await LiveMountAsync(op.ShareId).ConfigureAwait(false) is { } existing)
            {
                return Conflict(CommitConflictReason.AlreadyExists, existing);
            }

            if (await CheckNewNodeAsync(op.NodeId, op.Place).ConfigureAwait(false) is { } conflict)
            {
                return conflict;
            }

            var seq = await JournalAsync(new JournalEntry(JournalOp.Create, op.NodeId)).ConfigureAwait(false);
            await using (var cmd = Command("INSERT INTO nodes (account_id, node_id, parent_id, kind, enc_name, name_index, wrapped_key, mount_share_id, seq, created_at) VALUES (@a, @n, @p, 3, @name, @idx, @key, @s, @seq, @now)"))
            {
                AddPlace(cmd, op.NodeId, op.Place, seq);
                cmd.Parameters.AddWithValue("s", op.ShareId);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var accept = Command("UPDATE shares SET status = 3, mount_node_id = @n, updated_at = @now WHERE share_id = @s"))
            {
                accept.Parameters.AddWithValue("n", op.NodeId);
                accept.Parameters.AddWithValue("s", op.ShareId);
                accept.Parameters.AddWithValue("now", now);
                await accept.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            return (null, null, [(op.NodeId, seq)]);
        }

        // ---- Helpers ----

        /// <summary>A mount's placement has no wrapped key (its key comes from the share); every other node's has one.</summary>
        private static void KeyFits(short kind, Placement place)
        {
            if ((kind == 3) != (place.WrappedKey.Length == 0))
            {
                throw new CommitRefusedException(kind == 3 ? "A mount has no wrapped key." : "A wrapped key is required.");
            }
        }

        /// <summary>This account's live mount of a share, if it has one.</summary>
        private async Task<Guid?> LiveMountAsync(Guid shareId)
        {
            await using var cmd = Command("SELECT node_id FROM nodes WHERE account_id = @a AND mount_share_id = @s AND deleted_at IS NULL");
            cmd.Parameters.AddWithValue("s", shareId);
            return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as Guid?;
        }

        /// <summary>For a mount in trash: another live mount of the same share, if there is one.</summary>
        private async Task<Guid?> LiveMountOfSameShareAsync(Guid mountNodeId)
        {
            await using var cmd = Command("SELECT m.node_id FROM nodes t JOIN nodes m ON m.account_id = t.account_id AND m.mount_share_id = t.mount_share_id AND m.deleted_at IS NULL WHERE t.account_id = @a AND t.node_id = @n");
            cmd.Parameters.AddWithValue("n", mountNodeId);
            return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as Guid?;
        }

        private async Task<NodeRow?> NodeAsync(Guid nodeId)
        {
            await using var cmd = Command("SELECT node_id, parent_id, kind, key_generation, seq, deleted_at IS NOT NULL, trashed_by, current_version_id FROM nodes WHERE account_id = @a AND node_id = @n AND purged_at IS NULL"); // purged: gone for good
            cmd.Parameters.AddWithValue("n", nodeId);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            return await r.ReadAsync(ct).ConfigureAwait(false)
                ? new NodeRow(r.GetGuid(0), r.IsDBNull(1) ? null : r.GetGuid(1), r.GetInt16(2), r.GetInt16(3), r.GetInt64(4), r.GetBoolean(5), r.IsDBNull(6) ? null : r.GetGuid(6), r.IsDBNull(7) ? null : r.GetGuid(7))
                : null;
        }

        private static void RefuseRoot(NodeRow n, string what)
        {
            if (n.ParentId is null)
            {
                throw new CommitRefusedException($"The root folder can't be {what}.");
            }
        }

        private async Task<long> JournalAsync(JournalEntry entry) =>
            (await NamespaceJournal.AppendAsync(c, tx, account, device, [entry], now, ct).ConfigureAwait(false))[0];

        private void AddPlace(NpgsqlCommand cmd, Guid nodeId, Placement place, long seq)
        {
            cmd.Parameters.AddWithValue("n", nodeId);
            cmd.Parameters.AddWithValue("p", place.ParentId);
            cmd.Parameters.AddWithValue("name", place.EncName);
            cmd.Parameters.AddWithValue("idx", place.NameIndex);
            cmd.Parameters.Add(new NpgsqlParameter<byte[]?>("key", place.WrappedKey.Length == 0 ? null : place.WrappedKey) { NpgsqlDbType = NpgsqlDbType.Bytea });
            cmd.Parameters.AddWithValue("seq", seq);
            cmd.Parameters.AddWithValue("now", now);
        }
    }
}
