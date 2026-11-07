using System.Data;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using DataSynx.Core.Crypto;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace DataSynx.Data;

/// <summary>One versioned SQL migration (<c>Migrations/NNNN_name.sql</c>, embedded in the assembly).</summary>
/// <param name="Version">Number, contiguous from 1.</param>
/// <param name="Name">Descriptive name from the file name.</param>
/// <param name="Sql">The SQL (line endings normalised to LF).</param>
/// <param name="Checksum">SHA-256 of the SQL; an applied migration may never change.</param>
/// <param name="Transactional">False only if the file starts with <c>-- dsx:no-transaction</c> (e.g. <c>CREATE INDEX CONCURRENTLY</c>).</param>
public sealed record Migration(int Version, string Name, string Sql, string Checksum, bool Transactional);

/// <summary>What a migration run did.</summary>
/// <param name="Applied">Versions applied by this run.</param>
/// <param name="DatabaseVersion">Highest version recorded in the database afterwards.</param>
/// <param name="DatabaseAheadOfCode">The database has migrations this build doesn't know (normal mid-way through a rolling deploy).</param>
public sealed record MigrationResult(IReadOnlyList<int> Applied, int DatabaseVersion, bool DatabaseAheadOfCode);

/// <summary>The database and the code disagree in a way that must not be papered over.</summary>
public sealed class MigrationException : Exception
{
    /// <summary>Creates the exception.</summary>
    public MigrationException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception.</summary>
    public MigrationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates the exception.</summary>
    public MigrationException()
    {
    }
}

/// <summary>
/// Applies the embedded SQL migrations (D-37). Safe with many instances starting at once: runs are serialised by
/// a Postgres advisory lock, and each migration runs in its own transaction together with its bookkeeping row,
/// so a failure leaves nothing half-applied. It refuses an applied migration whose SQL changed and a gap
/// (a missing earlier migration with later ones applied). It tolerates a database that is ahead of the code,
/// because during an expand/contract rolling deploy the old release runs against the new schema.
/// </summary>
public sealed partial class MigrationRunner
{
    /// <summary>Advisory-lock key ("DSXMIGR" as a number); one migration run per database at a time.</summary>
    public const long LockKey = 0x44_53_58_4D_49_47_52;

    private readonly NpgsqlDataSource dataSource;
    private readonly ILogger<MigrationRunner> logger;
    private readonly IReadOnlyList<Migration> _migrations;

    /// <summary>A runner for this build's embedded migrations.</summary>
    public MigrationRunner(NpgsqlDataSource dataSource, ILogger<MigrationRunner> logger)
        : this(dataSource, logger, Load(typeof(MigrationRunner).Assembly))
    {
    }

    /// <summary>A runner for the given migrations: tests only.</summary>
    internal MigrationRunner(NpgsqlDataSource dataSource, ILogger<MigrationRunner> logger, IReadOnlyList<Migration> migrations)
    {
        this.dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _migrations = migrations;
    }

    /// <summary>The migrations this build carries, in order.</summary>
    public IReadOnlyList<Migration> Migrations => _migrations;

    /// <summary>Loads and validates the embedded migrations of <paramref name="assembly"/>.</summary>
    /// <exception cref="MigrationException">Bad names, duplicate or non-contiguous versions.</exception>
    public static IReadOnlyList<Migration> Load(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        var files = new List<(string File, string Sql)>();
        foreach (var resource in assembly.GetManifestResourceNames().Where(n => n.StartsWith("DataSynx.Data.Migrations.", StringComparison.Ordinal)))
        {
            using var stream = assembly.GetManifestResourceStream(resource)!;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            files.Add((resource["DataSynx.Data.Migrations.".Length..], reader.ReadToEnd()));
        }

        return FromFiles(files);
    }

    /// <summary>Builds and validates migrations from (file name, SQL) pairs.</summary>
    internal static IReadOnlyList<Migration> FromFiles(IEnumerable<(string File, string Sql)> files)
    {
        var list = new List<Migration>();
        foreach (var (file, raw) in files)
        {
            var m = FileName().Match(file);
            if (!m.Success)
            {
                throw new MigrationException($"Migration file '{file}' must be named NNNN_lower_snake_name.sql.");
            }

            var sql = raw.ReplaceLineEndings("\n");
            list.Add(new Migration(
                int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
                m.Groups[2].Value,
                sql,
                Convert.ToHexStringLower(Sha256.Hash(Encoding.UTF8.GetBytes(sql)).AsSpan()),
                !sql.StartsWith("-- dsx:no-transaction", StringComparison.Ordinal)));
        }

        list.Sort((a, b) => a.Version.CompareTo(b.Version));
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i].Version != i + 1)
            {
                throw new MigrationException($"Migrations must be numbered 1, 2, 3… without gaps or duplicates; found {list[i].Version} at position {i + 1}.");
            }
        }

        return list;
    }

    /// <summary>Versions in this build that the database hasn't applied yet.</summary>
    public async Task<IReadOnlyList<int>> PendingAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var applied = await AppliedAsync(connection, null, cancellationToken).ConfigureAwait(false);
        return _migrations.Where(m => !applied.ContainsKey(m.Version)).Select(m => m.Version).ToList();
    }

    /// <summary>Applies every pending migration.</summary>
    /// <exception cref="MigrationException">The database and code disagree (edited migration, gap), or a migration failed.</exception>
    public async Task<MigrationResult> MigrateAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, null, "SELECT pg_advisory_lock(@k)", cancellationToken, ("k", LockKey)).ConfigureAwait(false);
        try
        {
            await ExecuteAsync(connection, null, """
                CREATE TABLE IF NOT EXISTS schema_migrations (
                    version     integer     PRIMARY KEY,
                    name        text        NOT NULL,
                    checksum    text        NOT NULL,
                    applied_at  timestamptz NOT NULL DEFAULT now(),
                    duration_ms integer     NOT NULL
                )
                """, cancellationToken).ConfigureAwait(false);

            var applied = await AppliedAsync(connection, null, cancellationToken).ConfigureAwait(false);
            foreach (var m in _migrations.Where(m => applied.ContainsKey(m.Version)))
            {
                if (applied[m.Version] != m.Checksum)
                {
                    throw new MigrationException($"Migration {m.Version} ({m.Name}) was changed after it was applied. Applied migrations are immutable: add a new migration instead.");
                }
            }

            var maxApplied = applied.Count == 0 ? 0 : applied.Keys.Max();
            var pending = _migrations.Where(m => !applied.ContainsKey(m.Version)).ToList();
            if (pending.FirstOrDefault(m => m.Version < maxApplied) is { } hole)
            {
                throw new MigrationException($"Migration {hole.Version} ({hole.Name}) is missing from the database although later migrations are applied.");
            }

            var ahead = maxApplied > (_migrations.Count == 0 ? 0 : _migrations[^1].Version);
            if (ahead)
            {
                Log.DatabaseAhead(logger, maxApplied, _migrations.Count);
            }

            var done = new List<int>();
            foreach (var m in pending)
            {
                await ApplyAsync(connection, m, cancellationToken).ConfigureAwait(false);
                done.Add(m.Version);
            }

            return new MigrationResult(done, Math.Max(maxApplied, done.Count == 0 ? 0 : done[^1]), ahead);
        }
        finally
        {
            await ExecuteAsync(connection, null, "SELECT pg_advisory_unlock(@k)", CancellationToken.None, ("k", LockKey)).ConfigureAwait(false);
        }
    }

    private static async Task<Dictionary<int, string>> AppliedAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, CancellationToken ct)
    {
        var result = new Dictionary<int, string>();
        await using (var exists = new NpgsqlCommand("SELECT to_regclass('schema_migrations') IS NOT NULL", connection, tx))
        {
            if (!(bool)(await exists.ExecuteScalarAsync(ct).ConfigureAwait(false))!)
            {
                return result;
            }
        }

        await using var cmd = new NpgsqlCommand("SELECT version, checksum FROM schema_migrations", connection, tx);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result[reader.GetInt32(0)] = reader.GetString(1);
        }

        return result;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, string sql, CancellationToken ct, params (string Name, object Value)[] parameters)
    {
        await using var cmd = new NpgsqlCommand(sql, connection, tx);
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task ApplyAsync(NpgsqlConnection connection, Migration m, CancellationToken ct)
    {
        var started = TimeProvider.System.GetTimestamp();
        Log.ApplyingMigration(logger, m.Version, m.Name);
        NpgsqlTransaction? tx = m.Transactional ? await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false) : null;
        try
        {
            if (tx is not null)
            {
                // Don't queue behind long-held locks on a live database: fail fast and let the operator retry.
                await ExecuteAsync(connection, tx, "SET LOCAL lock_timeout = '10s'", ct).ConfigureAwait(false);
            }

            await ExecuteAsync(connection, tx, m.Sql, ct).ConfigureAwait(false);
            var ms = (int)TimeProvider.System.GetElapsedTime(started).TotalMilliseconds;
            await ExecuteAsync(connection, tx, "INSERT INTO schema_migrations (version, name, checksum, duration_ms) VALUES (@v, @n, @c, @d)", ct, ("v", m.Version), ("n", m.Name), ("c", m.Checksum), ("d", ms)).ConfigureAwait(false);
            if (tx is not null)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
            }
        }
        catch (PostgresException e)
        {
            if (tx is not null)
            {
                await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }

            throw new MigrationException($"Migration {m.Version} ({m.Name}) failed and was rolled back: {e.SqlState} {e.MessageText}", e);
        }
        finally
        {
            if (tx is not null)
            {
                await tx.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    [GeneratedRegex("^([0-9]{4})_([a-z0-9_]+)\\.sql$", RegexOptions.CultureInvariant)]
    private static partial Regex FileName();
}
