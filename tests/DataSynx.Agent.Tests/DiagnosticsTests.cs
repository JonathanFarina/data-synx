using DataSynx.Agent.Daemon;
using DataSynx.Sync.Local;
using DiagnosticsV1 = DataSynx.Protocol.Diagnostics.V1;

namespace DataSynx.Agent.Tests;

/// <summary>Crash reports that are safe to send (F-8.14).</summary>
public sealed class DiagnosticsTests : IDisposable
{
    private readonly string _data = Path.Combine(Path.GetTempPath(), "dsx-diag-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_data))
        {
            Directory.Delete(_data, recursive: true);
        }
    }

    private sealed class Generic<T>
    {
        public static void Fail(string path) => throw new AggregateException(new IOException("Disk full writing " + path));
    }

    private static Exception Caught(Action a)
    {
        try
        {
            a();
        }
        catch (Exception e)
        {
            return e;
        }

        throw new InvalidOperationException("Nothing was thrown.");
    }

    [Fact]
    public void A_report_has_type_names_and_code_locations_but_no_message_or_path()
    {
        var e = Caught(() => Generic<List<string>>.Fail("/home/jon/Secret Plans.docx"));
        var crash = CrashReports.From(e, "agent", DateTimeOffset.FromUnixTimeSeconds(1_790_000_000));
        Assert.Equal(("agent", 1_790_000_000L), (crash.Component, crash.AtUnixSeconds));
        Assert.Equal(["System.AggregateException", "System.IO.IOException"], crash.ExceptionTypes);
        Assert.Contains("DataSynx.Agent.Tests.DiagnosticsTests+Generic`1.Fail", crash.Frames); // no generic arguments
        var text = crash.ToString();
        Assert.DoesNotContain("Secret", text, StringComparison.Ordinal);
        Assert.DoesNotContain("/home", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Disk full", text, StringComparison.Ordinal);
        Assert.DoesNotContain(".cs", text, StringComparison.Ordinal); // no source file names
    }

    [Fact]
    public void A_deep_chain_or_stack_is_cut_to_what_the_server_takes()
    {
        Exception e = new InvalidOperationException("x");
        for (var i = 0; i < 20; i++)
        {
            e = new InvalidOperationException("wrapped", e);
        }

        Assert.Equal(CrashReports.MaxTypes, CrashReports.From(e, "agent", DateTimeOffset.UnixEpoch.AddSeconds(1)).ExceptionTypes.Count);
        static void Recurse(int n)
        {
            if (n == 0)
            {
                throw new InvalidDataException("deep");
            }

            Recurse(n - 1);
        }

        Assert.Equal(CrashReports.MaxFrames, CrashReports.From(Caught(() => Recurse(200)), "agent", DateTimeOffset.UnixEpoch.AddSeconds(1)).Frames.Count);
    }

    [Fact]
    public void Reports_wait_in_the_data_folder_newest_first_at_most_ten_and_damaged_ones_are_dropped()
    {
        var store = new DiagnosticsStore(_data);
        Assert.Empty(store.Pending());
        for (var i = 0; i < 12; i++)
        {
            store.Save(new DiagnosticsV1.Crash { Component = "agent", AtUnixSeconds = 1_790_000_000 + i, ExceptionTypes = { "System.Exception" } });
        }

        File.WriteAllText(Path.Combine(store.Folder, "crash-29991231235959-broken.json"), "{ not json");
        var pending = store.Pending();
        Assert.Equal(DiagnosticsStore.MaxKept, pending.Count);
        Assert.Equal(1_790_000_011L, pending[0].Crash.AtUnixSeconds);
        Assert.Equal(DiagnosticsStore.MaxKept, Directory.GetFiles(store.Folder).Length); // the broken and the oldest are gone
        store.Clear();
        Assert.Empty(store.Pending());
    }

    [Theory]
    [InlineData(typeof(SyncRootMissingException), false)]
    [InlineData(typeof(IOException), false)]
    [InlineData(typeof(UnauthorizedAccessException), false)]
    [InlineData(typeof(HttpRequestException), false)]
    [InlineData(typeof(TimeoutException), false)]
    [InlineData(typeof(NullReferenceException), true)]
    [InlineData(typeof(InvalidOperationException), true)]
    public void Only_failures_that_look_like_bugs_become_crash_reports(Type type, bool bug) =>
        Assert.Equal(bug, AgentDaemon.IsBug((Exception)Activator.CreateInstance(type, "x")!));

    [Fact]
    public void The_report_says_which_client_version_and_system_without_more()
    {
        var header = DiagnosticsReporter.Header();
        Assert.Matches(@"^[0-9]+\.[0-9]+\.[0-9]+$", header.Version);
        Assert.Matches("^(macos|linux|windows)$", header.Os);
        Assert.Matches(@"^[0-9]+\.[0-9]+$", header.OsVersion);
        Assert.Matches("^(arm64|x64)$", header.Arch);
        Assert.Empty(header.Crashes);
    }
}
