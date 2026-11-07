using Npgsql;
using Xunit;

namespace DataSynx.Testing;

/// <summary>
/// A fresh, empty PostgreSQL database for one test (class), dropped afterwards. The server comes from
/// <c>DSX_TEST_PG</c>, an admin connection string such as
/// <c>Host=127.0.0.1;Username=datasynx;Password=…;Database=postgres</c> (Postgres in CI; any local Postgres).
/// Without it the test is skipped, unless <c>DSX_REQUIRE_PG=1</c> (set in CI), which makes that a failure.
/// </summary>
public sealed class PostgresTestDatabase : IAsyncDisposable
{
    private readonly string _admin;

    private PostgresTestDatabase(string admin, string name, string connectionString)
    {
        _admin = admin;
        Name = name;
        ConnectionString = connectionString;
        DataSource = NpgsqlDataSource.Create(connectionString);
    }

    /// <summary>Database name (<c>dsx_test_…</c>).</summary>
    public string Name { get; }

    /// <summary>Connection string for the new database.</summary>
    public string ConnectionString { get; }

    /// <summary>A data source for the new database.</summary>
    public NpgsqlDataSource DataSource { get; }

    /// <summary>Creates the database (or skips the test if no server is configured).</summary>
    public static async Task<PostgresTestDatabase> CreateAsync()
    {
        var admin = Environment.GetEnvironmentVariable("DSX_TEST_PG");
        if (string.IsNullOrWhiteSpace(admin))
        {
            if (Environment.GetEnvironmentVariable("DSX_REQUIRE_PG") == "1")
            {
                throw new InvalidOperationException("DSX_REQUIRE_PG=1 but DSX_TEST_PG (an admin connection string) is not set.");
            }

            Assert.Skip("No PostgreSQL configured (set DSX_TEST_PG, or run in CI).");
        }

        var name = "dsx_test_" + Guid.NewGuid().ToString("N");
        await using (var ds = NpgsqlDataSource.Create(admin))
        await using (var cmd = ds.CreateCommand($"CREATE DATABASE \"{name}\" TEMPLATE template0 ENCODING 'UTF8'"))
        {
            await cmd.ExecuteNonQueryAsync();
        }

        var cs = new NpgsqlConnectionStringBuilder(admin) { Database = name }.ConnectionString;
        return new PostgresTestDatabase(admin, name, cs);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await DataSource.DisposeAsync();
        NpgsqlConnection.ClearAllPools();
        await using var ds = NpgsqlDataSource.Create(_admin);
        await using var cmd = ds.CreateCommand($"DROP DATABASE IF EXISTS \"{Name}\" WITH (FORCE)");
        await cmd.ExecuteNonQueryAsync();
    }
}
