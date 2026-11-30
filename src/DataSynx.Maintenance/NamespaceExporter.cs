using System.IO.Compression;
using System.Text;
using System.Text.Json;
using DataSynx.Core.Crypto;
using DataSynx.Secrets;
using Npgsql;

namespace DataSynx.Maintenance;

/// <summary>What an export holds.</summary>
/// <param name="AccountId">The account.</param>
/// <param name="Seq">Its journal position when exported.</param>
/// <param name="Schema">The database schema version the rows are in.</param>
/// <param name="Rows">Rows exported.</param>
public sealed record ExportSummary(Guid AccountId, long Seq, int Schema, long Rows)
{
    /// <summary>The key provider that wraps the export's data key (set when exporting).</summary>
    public string? KeyProvider { get; init; }

    /// <summary>The master key that wraps it.</summary>
    public string? KeyId { get; init; }
}

/// <summary>
/// Encrypted per-account exports of the namespace and the account's durable state, for disaster recovery (F-4.10,
/// server-and-ops.md "Disaster recovery note"). With the object store's packs and manifests, an export is enough to
/// bring an account back if the database is lost beyond its PITR backups: everything in it is already opaque to the
/// server (names, keys and manifests are client-encrypted), and the export as a whole is encrypted at rest under the
/// server master key (<see cref="ExportCipher"/>).
/// <para>
/// Content: gzip-compressed JSON lines, one per row (PostgreSQL's <c>row_to_json</c>, so every column is included
/// without listing them), table by table in an order that satisfies foreign keys, between a header (format, account,
/// journal position, schema version) and a footer with the row count. Rows are read from one consistent snapshot.
/// Restoring needs a database at the same schema version with the referenced tiers, storage profiles and stores in
/// place (admin configuration, restored with the database or recreated), and the same keyring.
/// </para>
/// <para>
/// Format 2 (F-9.6) also carries the server's own secrets (<c>server_secrets</c>: the auth pepper, the PreLogin salt key,
/// token-signing keys), still sealed under the master key as they are in the database. Without them a restored account's
/// password verifier is useless on a fresh database, which makes its own. Format 1 exports are still read.
/// </para>
/// </summary>
public static class NamespaceExporter
{
    /// <summary>The export format version written.</summary>
    public const int Format = 2;

    // Account-scoped durable state, in insert order. Sessions, challenges, upload sessions, idempotency keys and other
    // short-lived rows are left out: they're meaningless after a restore.
    private static readonly (string Table, string Query)[] Tables =
    [
        // The server's secrets first: the account's verifiers are only usable with them (format 2).
        (ServerSecretsTable, "SELECT row_to_json(t)::text FROM server_secrets t ORDER BY t.purpose"),
        ("accounts", "SELECT row_to_json(t)::text FROM accounts t WHERE t.id = @a"),
        ("identity_key_history", "SELECT row_to_json(t)::text FROM identity_key_history t WHERE t.account_id = @a ORDER BY t.valid_from"),
        ("devices", "SELECT row_to_json(t)::text FROM devices t WHERE t.account_id = @a ORDER BY t.id"),
        ("mfa_totp", "SELECT row_to_json(t)::text FROM mfa_totp t WHERE t.account_id = @a"),
        ("mfa_backup_codes", "SELECT row_to_json(t)::text FROM mfa_backup_codes t WHERE t.account_id = @a ORDER BY t.code_hash"),
        ("namespace_heads", "SELECT row_to_json(t)::text FROM namespace_heads t WHERE t.account_id = @a"),
        ("usage_current", "SELECT row_to_json(t)::text FROM usage_current t WHERE t.account_id = @a"),
        // Parents before children (a batch's foreign keys are checked when it's inserted).
        ("nodes", """
            WITH RECURSIVE tree AS (
                SELECT node_id, 0 AS depth FROM nodes WHERE account_id = @a AND parent_id IS NULL
                UNION ALL
                SELECT n.node_id, tree.depth + 1 FROM nodes n JOIN tree ON n.parent_id = tree.node_id WHERE n.account_id = @a)
            SELECT row_to_json(t)::text FROM nodes t JOIN tree USING (node_id) WHERE t.account_id = @a ORDER BY tree.depth, t.node_id
            """),
        ("versions", "SELECT row_to_json(t)::text FROM versions t WHERE t.account_id = @a ORDER BY t.version_id"),
        ("journal", "SELECT row_to_json(t)::text FROM journal t WHERE t.account_id = @a ORDER BY t.seq"),
        ("version_chunks", "SELECT row_to_json(t)::text FROM version_chunks t WHERE t.account_id = @a ORDER BY t.version_id, t.chunk_id"),
        ("packs", "SELECT row_to_json(t)::text FROM packs t WHERE t.account_id = @a ORDER BY t.pack_id"),
        ("pack_locations", "SELECT row_to_json(t)::text FROM pack_locations t WHERE t.account_id = @a ORDER BY t.pack_id, t.store_id"),
        ("chunks", "SELECT row_to_json(t)::text FROM chunks t WHERE t.account_id = @a ORDER BY t.chunk_id"),
        ("manifest_pages", "SELECT row_to_json(t)::text FROM manifest_pages t WHERE t.account_id = @a ORDER BY t.version_id, t.page_index"),
    ];

    private const string ServerSecretsTable = "server_secrets";

    private static readonly HashSet<string> TableNames = [.. Tables.Select(t => t.Table)];

    /// <summary>Writes an encrypted export of <paramref name="accountId"/> to <paramref name="output"/>.</summary>
    /// <exception cref="InvalidOperationException">No such account.</exception>
    public static async Task<ExportSummary> ExportAsync(NpgsqlDataSource db, ServerSecretProtector protector, Guid accountId, Stream output, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(protector);
        await using var c = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
        long seq;
        await using (var head = new NpgsqlCommand("SELECT seq FROM namespace_heads WHERE account_id = @a", c, tx))
        {
            head.Parameters.AddWithValue("a", accountId);
            seq = await head.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as long? ?? throw new InvalidOperationException("No such account.");
        }

        var schema = await SchemaVersionAsync(c, tx, cancellationToken).ConfigureAwait(false);
        using var dataKey = SecretBytes.Random(Aes256Gcm.KeySize);
        var keyCopy = dataKey.Span.ToArray();
        byte[] wrapped;
        try
        {
            wrapped = await protector.ProtectAsync(ExportCipher.Purpose(accountId), keyCopy, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Array.Clear(keyCopy);
        }

        long rows = 0;
        await using (var encrypted = await ExportCipher.EncryptAsync(output, accountId, dataKey, wrapped, cancellationToken).ConfigureAwait(false))
        await using (var gzip = new GZipStream(encrypted, CompressionLevel.Optimal, leaveOpen: true))
        await using (var writer = new StreamWriter(gzip, new UTF8Encoding(false), 1 << 16, leaveOpen: true) { NewLine = "\n" })
        {
            await writer.WriteLineAsync(Line("header", JsonSerializer.Serialize(new { format = Format, account = accountId, seq, schema, exported_at = now }))).ConfigureAwait(false);
            foreach (var (table, query) in Tables)
            {
                await using var cmd = new NpgsqlCommand(query, c, tx);
                cmd.Parameters.AddWithValue("a", accountId);
                await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    await writer.WriteLineAsync(Line(table, r.GetString(0))).ConfigureAwait(false);
                    rows++;
                }
            }

            await writer.WriteLineAsync(Line("end", JsonSerializer.Serialize(new { rows }))).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new ExportSummary(accountId, seq, schema, rows) { KeyProvider = ServerSecretProtector.ProviderOf(wrapped), KeyId = ServerSecretProtector.KeyIdOf(wrapped) };
    }

    /// <summary>
    /// Restores an account from an export into this database, all or nothing. The account must not exist here, and the
    /// database must be at the export's schema version.
    /// </summary>
    /// <exception cref="InvalidDataException">Not a valid export, corrupt, altered, truncated, or from another schema version.</exception>
    /// <exception cref="InvalidOperationException">The account already exists here.</exception>
    public static async Task<ExportSummary> RestoreAsync(NpgsqlDataSource db, ServerSecretProtector protector, Stream input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(protector);
        var (accountId, wrapped) = await ExportCipher.ReadHeaderAsync(input, cancellationToken).ConfigureAwait(false);
        SecretBytes dataKey;
        try
        {
            dataKey = await protector.UnprotectAsync(ExportCipher.Purpose(accountId), wrapped, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new InvalidDataException("The export's key can't be unwrapped with this keyring.", e);
        }

        using (dataKey)
        {
            await using var c = await db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (var exists = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM accounts WHERE id = @a)", c, tx))
            {
                exists.Parameters.AddWithValue("a", accountId);
                if (await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true)
                {
                    throw new InvalidOperationException("This account already exists here; restore only into a database without it.");
                }
            }

            var schema = await SchemaVersionAsync(c, tx, cancellationToken).ConfigureAwait(false);
            await using var plain = ExportCipher.Decrypt(input, accountId, dataKey);
            await using var gzip = new GZipStream(plain, CompressionMode.Decompress);
            using var reader = new StreamReader(gzip, new UTF8Encoding(false));

            var header = await NextAsync(reader, cancellationToken).ConfigureAwait(false);
            if (header.Table != "header")
            {
                throw new InvalidDataException("The export has no header.");
            }

            var h = header.Row.RootElement;
            var format = h.GetProperty("format").GetInt32();
            if (format is not (1 or Format) || h.GetProperty("account").GetGuid() != accountId)
            {
                throw new InvalidDataException("The export's header doesn't match its envelope.");
            }

            var exportSchema = h.GetProperty("schema").GetInt32();
            if (exportSchema != schema)
            {
                throw new InvalidDataException($"The export is from schema version {exportSchema}; this database is at {schema}. Restore into a database at the same version, then migrate.");
            }

            long rows = 0;
            var pending = new List<string>();
            string? table = null;
            while (true)
            {
                var (name, row) = await NextAsync(reader, cancellationToken).ConfigureAwait(false);
                using (row)
                {
                    if (name != table && table is not null)
                    {
                        await InsertAsync(c, tx, table, pending, accountId, cancellationToken).ConfigureAwait(false);
                    }

                    if (name == "end")
                    {
                        if (row.RootElement.GetProperty("rows").GetInt64() != rows)
                        {
                            throw new InvalidDataException("The export's row count doesn't match its footer.");
                        }

                        break;
                    }

                    if (!TableNames.Contains(name) || (name == ServerSecretsTable && format < 2))
                    {
                        throw new InvalidDataException($"The export holds rows for an unexpected table '{name}'.");
                    }

                    if (name == ServerSecretsTable)
                    {
                        await RestoreServerSecretAsync(c, tx, protector, row.RootElement, cancellationToken).ConfigureAwait(false);
                        table = null;
                        rows++;
                        continue;
                    }

                    table = name;
                    pending.Add(row.RootElement.GetRawText());
                    rows++;
                    if (pending.Count >= 500)
                    {
                        await InsertAsync(c, tx, table, pending, accountId, cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            if (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is not null)
            {
                throw new InvalidDataException("The export has content after its footer.");
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new ExportSummary(accountId, h.GetProperty("seq").GetInt64(), exportSchema, rows) { KeyProvider = ServerSecretProtector.ProviderOf(wrapped), KeyId = ServerSecretProtector.KeyIdOf(wrapped) };
        }
    }

    /// <summary>
    /// Puts one of the server's secrets from an export in place: added if missing, accepted if this server holds the same
    /// value (compared opened, in constant time: a key move re-seals the same secret differently). A different value is
    /// replaced only while no account exists here (a fresh database made its own before the restore); with accounts
    /// here, it's refused: their verifiers depend on this server's value.
    /// </summary>
    private static async Task RestoreServerSecretAsync(NpgsqlConnection c, NpgsqlTransaction tx, ServerSecretProtector protector, JsonElement row, CancellationToken ct)
    {
        var purpose = row.GetProperty("purpose").GetString() ?? throw new InvalidDataException("A server secret in the export has no purpose.");
        // row_to_json writes bytea as "\\x" and hex.
        var envelope = row.GetProperty("envelope").GetString() is { } hex && hex.StartsWith("\\x", StringComparison.Ordinal)
            ? Convert.FromHexString(hex.AsSpan(2))
            : throw new InvalidDataException($"The export's server secret '{purpose}' has no envelope.");
        byte[]? current;
        await using (var select = new NpgsqlCommand("SELECT envelope FROM server_secrets WHERE purpose = @p FOR UPDATE", c, tx))
        {
            select.Parameters.AddWithValue("p", purpose);
            current = await select.ExecuteScalarAsync(ct).ConfigureAwait(false) as byte[];
        }

        SecretBytes exported;
        try
        {
            exported = await protector.UnprotectAsync(purpose, envelope, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            if (current is not null)
            {
                return; // sealed under a master key since moved away from (F-2.10): this server's own copy stands
            }

            throw new InvalidDataException($"The export's server secret '{purpose}' can't be opened with this keyring. If the master key has moved since the export, configure the old one as ServerKeys:Previous.", e);
        }

        using (exported)
        {
            if (current is not null)
            {
                using var here = await protector.UnprotectAsync(purpose, current, ct).ConfigureAwait(false);
                if (here.FixedTimeEquals(exported.Span))
                {
                    return;
                }

                await using (var any = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM accounts)", c, tx))
                {
                    if (await any.ExecuteScalarAsync(ct).ConfigureAwait(false) is true)
                    {
                        throw new InvalidDataException($"This server's secret '{purpose}' differs from the export's, and accounts here depend on it: restore into a fresh database, before any account is created.");
                    }
                }
            }

            // Sealed again under the current master key (the export's envelope may be under one only Previous opens).
            var plain = exported.Span.ToArray();
            byte[] sealedNow;
            try
            {
                sealedNow = await protector.ProtectAsync(purpose, plain, ct).ConfigureAwait(false);
            }
            finally
            {
                Array.Clear(plain);
            }

            await using var upsert = new NpgsqlCommand("""
                INSERT INTO server_secrets (purpose, envelope, created_at, rotated_at) VALUES (@p, @e, @c, @r)
                ON CONFLICT (purpose) DO UPDATE SET envelope = EXCLUDED.envelope, created_at = EXCLUDED.created_at, rotated_at = EXCLUDED.rotated_at
                """, c, tx);
            upsert.Parameters.AddWithValue("p", purpose);
            upsert.Parameters.AddWithValue("e", sealedNow);
            upsert.Parameters.AddWithValue("c", row.GetProperty("created_at").GetDateTimeOffset());
            upsert.Parameters.Add(new NpgsqlParameter<DateTimeOffset?>("r", row.TryGetProperty("rotated_at", out var r) && r.ValueKind != JsonValueKind.Null ? r.GetDateTimeOffset() : null) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.TimestampTz });
            await upsert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task InsertAsync(NpgsqlConnection c, NpgsqlTransaction tx, string table, List<string> rows, Guid accountId, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return;
        }

        // Table names come from the fixed list above, never from the file (checked by the caller).
        await using (var insert = new NpgsqlCommand($"INSERT INTO {table} SELECT * FROM json_populate_recordset(NULL::{table}, @rows::json)", c, tx))
        {
            insert.Parameters.AddWithValue("rows", "[" + string.Join(",", rows) + "]");
            await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        if (table == "accounts")
        {
            // A new account gets a head, a root folder and usage counters from triggers; the export brings its own.
            await using var reset = new NpgsqlCommand("DELETE FROM nodes WHERE account_id = @a; DELETE FROM namespace_heads WHERE account_id = @a; DELETE FROM usage_current WHERE account_id = @a;", c, tx);
            reset.Parameters.AddWithValue("a", accountId);
            await reset.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        rows.Clear();
    }

    private static string Line(string table, string rowJson) => "{\"t\":\"" + table + "\",\"r\":" + rowJson + "}";

    private static async Task<(string Table, JsonDocument Row)> NextAsync(StreamReader reader, CancellationToken ct)
    {
        var line = await reader.ReadLineAsync(ct).ConfigureAwait(false) ?? throw new InvalidDataException("The export ends early.");
        try
        {
            using var doc = JsonDocument.Parse(line);
            var table = doc.RootElement.GetProperty("t").GetString() ?? throw new InvalidDataException("The export is malformed.");
            return (table, JsonDocument.Parse(doc.RootElement.GetProperty("r").GetRawText()));
        }
        catch (JsonException e)
        {
            throw new InvalidDataException("The export is malformed.", e);
        }
    }

    private static async Task<int> SchemaVersionAsync(NpgsqlConnection c, NpgsqlTransaction tx, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT coalesce(max(version), 0) FROM schema_migrations", c, tx);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
    }
}
