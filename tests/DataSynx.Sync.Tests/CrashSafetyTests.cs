using System.Diagnostics;
using System.Globalization;
using System.Text;
using DataSynx.Sync.CrashHelper;
using DataSynx.Sync.State;
using Microsoft.Data.Sqlite;

namespace DataSynx.Sync.Tests;

/// <summary>
/// The F-5.1 criterion: the state database survives <c>kill -9</c> at any point. A separate process writes
/// transactions that touch all three trees as fast as it can and is killed at random moments (mid-transaction,
/// mid-commit, mid-checkpoint); after every kill the database must open cleanly and hold exactly the transactions
/// committed so far: every one the writer reported, none half-applied.
/// </summary>
public sealed class CrashSafetyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dsx-crash-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _account = Guid.CreateVersion7();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    [Fact]
    public async Task The_state_survives_being_killed_at_any_point_with_every_committed_transaction_and_nothing_partial()
    {
        var db = Path.Combine(_dir, "state.db");
        var helper = typeof(CrashModel).Assembly.Location;
        var random = new Random(Environment.TickCount);
        var seed = random.Next();
        random = new Random(seed);
        long reportedTotal = 0;
        var kills = 0;

        for (var round = 0; round < 25; round++)
        {
            var psi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add(helper);
            psi.ArgumentList.Add(db);
            psi.ArgumentList.Add(_account.ToString());
            using var process = Process.Start(psi)!;
            long reported = 0;
            var reader = Task.Run(async () =>
            {
                while (await process.StandardOutput.ReadLineAsync(TestContext.Current.CancellationToken) is { } line)
                {
                    Interlocked.Exchange(ref reported, long.Parse(line, CultureInfo.InvariantCulture));
                }
            }, TestContext.Current.CancellationToken);

            // Let it get going (startup varies), then kill it at a random moment.
            var started = Stopwatch.StartNew();
            while (Interlocked.Read(ref reported) <= reportedTotal && started.Elapsed < TimeSpan.FromSeconds(20) && !process.HasExited)
            {
                await Task.Delay(5, TestContext.Current.CancellationToken);
            }

            if (process.HasExited)
            {
                Assert.Fail("The writer stopped by itself: " + await process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken));
            }
            await Task.Delay(random.Next(0, 250), TestContext.Current.CancellationToken);
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(TestContext.Current.CancellationToken);
            await reader;
            kills++;
            var lastReported = Interlocked.Read(ref reported);

            // It opens cleanly, at a transaction no earlier than the last one the writer saw committed...
            using var state = SyncStateDb.Open(db, _account);
            var last = long.Parse(state.Cursor!, CultureInfo.InvariantCulture);
            Assert.True(last >= lastReported, $"Committed transaction {lastReported} was lost (the database is at {last}); seed {seed}.");
            Assert.True(last <= lastReported + 1, $"The database is at {last}, beyond what the writer could have committed ({lastReported}); seed {seed}.");

            // ...and holds exactly what transactions 1..last produce, in all three trees.
            var expected = CrashModel.Expected(last);
            Assert.Equal(expected.Count, state.RemoteCount());
            foreach (var (n, name) in expected)
            {
                var id = CrashModel.Node(n);
                Assert.Equal(name, state.GetRemote(id)?.Name);
                Assert.Equal(name, state.GetSynced(id)?.Name);
                Assert.Equal(name, Encoding.UTF8.GetString(state.GetLocal(CrashModel.PathOf(n))?.ContentHash ?? []));
            }

            reportedTotal = last;
        }

        Assert.Equal(25, kills);
        Assert.True(reportedTotal > 100, $"Only {reportedTotal} transactions in 25 rounds: the workload barely ran.");
    }
}
