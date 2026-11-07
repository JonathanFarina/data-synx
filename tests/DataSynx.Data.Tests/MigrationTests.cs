using System.Text.RegularExpressions;
using DataSynx.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace DataSynx.Data.Tests;

public sealed class MigrationRunnerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MigrationRunner Runner(NpgsqlDataSource ds, IReadOnlyList<Migration>? migrations = null) =>
        migrations is null ? new MigrationRunner(ds, NullLogger<MigrationRunner>.Instance) : new MigrationRunner(ds, NullLogger<MigrationRunner>.Instance, migrations);

    private static async Task<T> Scalar<T>(NpgsqlDataSource ds, string sql)
    {
        await using var cmd = ds.CreateCommand(sql);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task Exec(NpgsqlDataSource ds, string sql)
    {
        await using var cmd = ds.CreateCommand(sql);
        await cmd.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task Applies_everything_to_an_empty_database_then_is_a_no_op()
    {
        await using var db = await PostgresTestDatabase.CreateAsync();
        var runner = Runner(db.DataSource);
        var first = await runner.MigrateAsync(Ct);
        Assert.Equal(runner.Migrations.Select(m => m.Version), first.Applied);
        Assert.Equal(runner.Migrations.Count, first.DatabaseVersion);
        Assert.False(first.DatabaseAheadOfCode);
        Assert.Empty(await runner.PendingAsync(Ct));

        var second = await runner.MigrateAsync(Ct);
        Assert.Empty(second.Applied);
        Assert.Equal((long)runner.Migrations.Count, await Scalar<long>(db.DataSource, "SELECT count(*) FROM schema_migrations"));
    }

    [Fact]
    public async Task Concurrent_runners_apply_each_migration_exactly_once()
    {
        await using var db = await PostgresTestDatabase.CreateAsync();
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => Runner(db.DataSource).MigrateAsync(Ct), Ct)));
        var expected = Runner(db.DataSource).Migrations.Select(m => m.Version).ToList();
        Assert.Equal(expected, results.SelectMany(r => r.Applied).Order());
        Assert.Equal((long)expected.Count, await Scalar<long>(db.DataSource, "SELECT count(*) FROM schema_migrations"));
    }

    [Fact]
    public async Task An_applied_migration_that_was_edited_is_refused()
    {
        await using var db = await PostgresTestDatabase.CreateAsync();
        await Runner(db.DataSource).MigrateAsync(Ct);
        await Exec(db.DataSource, "UPDATE schema_migrations SET checksum = 'tampered' WHERE version = 1");
        var e = await Assert.ThrowsAsync<MigrationException>(() => Runner(db.DataSource).MigrateAsync(Ct));
        Assert.Contains("changed after it was applied", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_database_ahead_of_the_code_is_tolerated_for_rolling_deploys()
    {
        await using var db = await PostgresTestDatabase.CreateAsync();
        await Runner(db.DataSource).MigrateAsync(Ct);
        await Exec(db.DataSource, "INSERT INTO schema_migrations (version, name, checksum, duration_ms) VALUES (9999, 'from_a_newer_release', 'x', 0)");
        var result = await Runner(db.DataSource).MigrateAsync(Ct);
        Assert.True(result.DatabaseAheadOfCode);
        Assert.Equal(9999, result.DatabaseVersion);
        Assert.Empty(await Runner(db.DataSource).PendingAsync(Ct));
    }

    [Fact]
    public async Task A_gap_in_the_database_is_refused()
    {
        await using var db = await PostgresTestDatabase.CreateAsync();
        var migrations = MigrationRunner.FromFiles([("0001_a.sql", "CREATE TABLE a (x int);"), ("0002_b.sql", "CREATE TABLE b (x int);")]);
        await Runner(db.DataSource, migrations).MigrateAsync(Ct);
        await Exec(db.DataSource, "DELETE FROM schema_migrations WHERE version = 1");
        var e = await Assert.ThrowsAsync<MigrationException>(() => Runner(db.DataSource, migrations).MigrateAsync(Ct));
        Assert.Contains("missing from the database although later migrations are applied", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failing_migration_is_rolled_back_completely()
    {
        await using var db = await PostgresTestDatabase.CreateAsync();
        var migrations = MigrationRunner.FromFiles([
            ("0001_good.sql", "CREATE TABLE good (x int);"),
            ("0002_bad.sql", "CREATE TABLE half_done (x int);\nINSERT INTO half_done VALUES (1);\nSELECT 1 / 0;"),
        ]);
        var e = await Assert.ThrowsAsync<MigrationException>(() => Runner(db.DataSource, migrations).MigrateAsync(Ct));
        Assert.Contains("Migration 2 (bad) failed and was rolled back", e.Message, StringComparison.Ordinal);
        Assert.Equal(1L, await Scalar<long>(db.DataSource, "SELECT count(*) FROM schema_migrations"));
        Assert.False(await Scalar<bool>(db.DataSource, "SELECT to_regclass('half_done') IS NOT NULL"));
        Assert.True(await Scalar<bool>(db.DataSource, "SELECT to_regclass('good') IS NOT NULL"));
    }

    [Fact]
    public async Task No_transaction_migrations_can_create_indexes_concurrently()
    {
        await using var db = await PostgresTestDatabase.CreateAsync();
        var migrations = MigrationRunner.FromFiles([
            ("0001_table.sql", "CREATE TABLE t (x int);"),
            ("0002_index.sql", "-- dsx:no-transaction\nCREATE INDEX CONCURRENTLY t_x_idx ON t (x);"),
        ]);
        Assert.True(migrations[0].Transactional);
        Assert.False(migrations[1].Transactional);
        await Runner(db.DataSource, migrations).MigrateAsync(Ct);
        Assert.True(await Scalar<bool>(db.DataSource, "SELECT to_regclass('t_x_idx') IS NOT NULL"));
    }

    [Theory]
    [InlineData("1_short.sql")]
    [InlineData("0001-dash.sql")]
    [InlineData("0001_Upper.sql")]
    [InlineData("0001_x.txt")]
    public void Badly_named_files_are_refused(string file) =>
        Assert.Throws<MigrationException>(() => MigrationRunner.FromFiles([(file, "SELECT 1;")]));

    [Fact]
    public void Versions_must_be_contiguous_and_unique()
    {
        Assert.Throws<MigrationException>(() => MigrationRunner.FromFiles([("0001_a.sql", ""), ("0003_c.sql", "")]));
        Assert.Throws<MigrationException>(() => MigrationRunner.FromFiles([("0001_a.sql", ""), ("0001_b.sql", "")]));
        Assert.Throws<MigrationException>(() => MigrationRunner.FromFiles([("0002_b.sql", "")]));
    }

    [Fact]
    public void Checksums_ignore_line_endings_so_every_os_agrees()
    {
        var lf = MigrationRunner.FromFiles([("0001_a.sql", "CREATE TABLE a (x int);\nSELECT 1;\n")]);
        var crlf = MigrationRunner.FromFiles([("0001_a.sql", "CREATE TABLE a (x int);\r\nSELECT 1;\r\n")]);
        Assert.Equal(lf[0].Checksum, crlf[0].Checksum);
    }

    // ---- Expand / contract (zero-downtime deploys) ----

    private static readonly Regex Destructive = new(
        @"\b(DROP\s+(TABLE|COLUMN|INDEX|CONSTRAINT|TYPE|VIEW|SCHEMA)|RENAME\b|ALTER\s+COLUMN\s+\S+\s+(SET\s+DATA\s+)?TYPE|SET\s+NOT\s+NULL|TRUNCATE)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [Fact]
    public void Destructive_changes_are_explicit_contract_steps()
    {
        // Migrations must stay backward-compatible for one release (expand → migrate → contract). Anything that
        // breaks the previous release's queries must say so on its first line, naming the release it follows.
        foreach (var m in MigrationRunner.Load(typeof(MigrationRunner).Assembly))
        {
            var code = Regex.Replace(m.Sql, @"--[^\n]*", string.Empty);
            if (Destructive.IsMatch(code))
            {
                Assert.True(m.Sql.StartsWith("-- dsx:contract", StringComparison.Ordinal), $"Migration {m.Version} ({m.Name}) has a destructive statement but isn't marked '-- dsx:contract'.");
            }
        }
    }

    [Theory]
    [InlineData("ALTER TABLE a DROP COLUMN b;")]
    [InlineData("ALTER TABLE a RENAME COLUMN b TO c;")]
    [InlineData("ALTER TABLE a ALTER COLUMN b TYPE bigint;")]
    [InlineData("ALTER TABLE a ALTER COLUMN b SET NOT NULL;")]
    [InlineData("DROP TABLE a;")]
    [InlineData("TRUNCATE a;")]
    public void The_lint_recognises_destructive_statements(string sql) => Assert.Matches(Destructive, sql);

    [Theory]
    [InlineData("ALTER TABLE a ADD COLUMN b int;")]
    [InlineData("CREATE INDEX a_b_idx ON a (b);")]
    [InlineData("-- we never DROP TABLE here\nCREATE TABLE z (x int);")]
    public void The_lint_allows_additive_statements(string sql) => Assert.DoesNotMatch(Destructive, Regex.Replace(sql, @"--[^\n]*", string.Empty));

    // ---- Schema snapshot ----

    [Fact]
    public async Task Schema_matches_the_committed_snapshot()
    {
        await using var db = await PostgresTestDatabase.CreateAsync();
        await Runner(db.DataSource).MigrateAsync(Ct);
        var actual = await SchemaSnapshot.TakeAsync(db.DataSource);
        var path = Path.Combine(AppContext.BaseDirectory, "schema-snapshot.txt");
        if (Environment.GetEnvironmentVariable("DSX_UPDATE_SCHEMA_SNAPSHOT") == "1")
        {
            var source = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "schema-snapshot.txt"));
            await File.WriteAllTextAsync(source, actual, Ct);
            return;
        }

        var expected = (await File.ReadAllTextAsync(path, Ct)).ReplaceLineEndings("\n");
        Assert.True(expected == actual, "Schema differs from tests/DataSynx.Data.Tests/schema-snapshot.txt. If the change is intended, rerun with DSX_UPDATE_SCHEMA_SNAPSHOT=1 and commit the diff.\n" + actual);
    }

    // ---- Host start-up ----

    private static IHost Host(PostgresTestDatabase db, bool migrate, string? connectionString = "")
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = connectionString == string.Empty ? db.ConnectionString : connectionString,
            ["Database:MigrateOnStartup"] = migrate ? "true" : "false",
        });
        builder.Services.AddDataSynxDatabase(builder.Configuration.GetSection("Database"));
        return builder.Build();
    }

    [Fact]
    public async Task Host_migrates_on_start_when_enabled_and_refuses_to_start_on_an_old_schema_otherwise()
    {
        await using var db = await PostgresTestDatabase.CreateAsync();
        using (var stale = Host(db, migrate: false))
        {
            var e = await Assert.ThrowsAsync<MigrationException>(() => stale.StartAsync(Ct));
            Assert.Contains("behind this build", e.Message, StringComparison.Ordinal);
        }

        using (var migrating = Host(db, migrate: true))
        {
            await migrating.StartAsync(Ct);
            await migrating.StopAsync(Ct);
        }

        using var current = Host(db, migrate: false);
        await current.StartAsync(Ct);
        await current.StopAsync(Ct);
    }

    [Fact]
    public async Task Host_needs_a_connection_string()
    {
        await using var db = await PostgresTestDatabase.CreateAsync();
        using var host = Host(db, migrate: true, connectionString: null);
        var e = await Assert.ThrowsAnyAsync<Exception>(() => host.StartAsync(Ct));
        Assert.Contains("ConnectionString is required", e.Message, StringComparison.Ordinal);
    }
}
