using System.Diagnostics;

namespace DataSynx.Agent.Tests;

/// <summary>
/// The background agent stops on SIGTERM (what launchd sends at logout, and systemd and <c>kill</c> send): a real
/// <c>datasynx-agent serve</c> process, signalled from outside. Before the fix, the local API's host took the signal and
/// <c>serve</c> kept waiting (found by the macOS app's wire tests, F-8.18).
/// </summary>
public sealed class AgentSignalTests : IDisposable
{
    // Short: a Unix socket's path is limited to 104 bytes.
    private readonly string _data = Path.Combine(OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp", "dsx-sig-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_data))
        {
            Directory.Delete(_data, recursive: true);
        }
    }

    [Fact]
    public async Task Serve_stops_on_SIGTERM()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "SIGTERM is a Unix signal.");
        var ct = TestContext.Current.CancellationToken;
        var start = new ProcessStartInfo("dotnet") { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        start.ArgumentList.Add(typeof(AgentCli).Assembly.Location);
        foreach (var a in new[] { "serve", "--data", _data })
        {
            start.ArgumentList.Add(a);
        }

        using var agent = Process.Start(start)!;
        var stderr = agent.StandardError.ReadToEndAsync(ct);
        _ = agent.StandardOutput.ReadToEndAsync(ct);
        var socket = Path.Combine(_data, "agent.sock");
        for (var i = 0; i < 300 && !File.Exists(socket) && !agent.HasExited; i++)
        {
            await Task.Delay(100, ct);
        }

        if (agent.HasExited)
        {
            // A Linux machine without a Secret Service can't run the agent at all (F-5.16).
            var err = await stderr;
            Assert.SkipWhen(err.Contains("Secret Service", StringComparison.OrdinalIgnoreCase), "No Secret Service here.");
            Assert.Fail($"The agent exited before serving ({agent.ExitCode}): {err}");
        }

        Assert.True(File.Exists(socket), "The agent didn't start serving.");
        using (var kill = Process.Start("kill", ["-TERM", agent.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)]))
        {
            await kill.WaitForExitAsync(ct);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await agent.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            agent.Kill();
            Assert.Fail("The agent didn't stop within 15 seconds of SIGTERM.");
        }

        Assert.Equal(0, agent.ExitCode);
        Assert.False(File.Exists(Path.Combine(_data, "agent-ipc-token")), "The token file should go when the agent stops.");
    }
}
