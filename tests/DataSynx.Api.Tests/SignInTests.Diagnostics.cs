extern alias agent;

using agent::DataSynx.Agent.Daemon;
using DataSynx.Protocol.Diagnostics.V1;
using DataSynx.Testing;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using AgentV1 = DataSynx.Protocol.Agent.V1;

namespace DataSynx.Api.Tests;

/// <summary>Opt-in crash reports and usage counts (F-8.14, D-63), against the real API and the real agent.</summary>
public sealed partial class SignInTests
{
    private DiagnosticsService.DiagnosticsServiceClient Diagnostics => new(_channel);

    private static ReportRequest GoodReport()
    {
        var r = new ReportRequest { Version = "0.8.0", Os = "linux", OsVersion = "6.8", Arch = "x64", Usage = new Usage { PeriodSeconds = 86_400, FilesUploaded = 12, FilesDownloaded = 3, SyncFailures = 1 } };
        r.Crashes.Add(new Crash { Component = "agent", AtUnixSeconds = 1_790_000_000, ExceptionTypes = { "System.InvalidOperationException", "System.IO.IOException" }, Frames = { "DataSynx.Agent.Engine.SyncEngine.<RoundAsync>d__42.MoveNext", "DataSynx.Agent.AgentHost.RunAsync" } });
        return r;
    }

    private IReadOnlyList<FakeLogRecord> CrashLogs() =>
        [.. _factory.Services.GetFakeLogCollector().GetSnapshot().Where(r => r.Category?.EndsWith("DiagnosticsGrpcService", StringComparison.Ordinal) == true)];

    [Fact]
    public async Task A_report_is_taken_anonymously_only_with_allow_listed_fields_and_limited_per_network()
    {
        var start = CrashLogs().Count;
        await Diagnostics.ReportAsync(GoodReport(), Anonymous("198.51.100.40"), cancellationToken: Ct);
        var logged = Assert.Single(CrashLogs().Skip(start), r => r.Message.Contains("SyncEngine.<RoundAsync>d__42.MoveNext", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, logged.Level);
        Assert.Contains("System.InvalidOperationException <- System.IO.IOException", logged.Message, StringComparison.Ordinal);

        // Anything that could carry a name, a path, an address or a sentence is refused, without being echoed back.
        foreach (var (field, tamper) in new (string, Action<ReportRequest>)[]
        {
            ("frames", r => r.Crashes[0].Frames.Add("/home/jon/Secret Plans.docx")),
            ("frames", r => r.Crashes[0].Frames.Add("C:\\\\Users\\\\jon")),
            ("frames", r => r.Crashes[0].Frames.Add("Could not find file plans.txt")),
            ("exception_types", r => r.Crashes[0].ExceptionTypes.Add("jon@example.com")),
            ("exception_types", r => r.Crashes[0].ExceptionTypes.Clear()),
            ("exception_types", r => r.Crashes[0].ExceptionTypes.Add(new string('A', 201))),
            ("component", r => r.Crashes[0].Component = "finder"),
            ("crashes", r => r.Crashes.AddRange(Enumerable.Range(0, 10).Select(_ => r.Crashes[0].Clone()))),
            ("frames", r => r.Crashes[0].Frames.AddRange(Enumerable.Range(0, 64).Select(i => $"A.B{i}"))),
            ("version", r => r.Version = "0.8.0 (jon's build)"),
            ("os", r => r.Os = "plan9"),
            ("os_version", r => r.OsVersion = "Ubuntu 24.04 LTS"),
            ("arch", r => r.Arch = "riscv"),
            ("period_seconds", r => r.Usage.PeriodSeconds = 0),
            ("usage", r => r.Usage.FilesUploaded = 10_000_001),
        })
        {
            var bad = GoodReport();
            tamper(bad);
            var e = await Assert.ThrowsAsync<RpcException>(async () =>
            {
                await Diagnostics.ReportAsync(bad, Anonymous("198.51.100.41"), cancellationToken: Ct);
                Assert.Fail($"Accepted a bad {field}: {bad}");
            });
            Assert.Equal((StatusCode.InvalidArgument, $"The report's {field} isn't one this server accepts."), (e.StatusCode, e.Status.Detail));
        }

        Assert.Single(CrashLogs().Skip(start)); // nothing refused was logged
        var noCrash = GoodReport();
        noCrash.Crashes.Clear();
        await Diagnostics.ReportAsync(noCrash, Anonymous("198.51.100.42"), cancellationToken: Ct); // counts only

        // 30 an hour from one network (limits are on in this host only).
        await using var limited = Abuse();
        for (var i = 0; i < 30; i++)
        {
            await limited.Diagnostics.ReportAsync(noCrash, Anonymous("198.51.100.43"), cancellationToken: Ct);
        }

        Assert.Equal(StatusCode.ResourceExhausted, await Status(() => limited.Diagnostics.ReportAsync(noCrash, Anonymous("198.51.100.43"), cancellationToken: Ct).ResponseAsync));
        await limited.Diagnostics.ReportAsync(noCrash, Anonymous("192.0.2.77"), cancellationToken: Ct); // another network
    }

    private static void ThrowNested(string secretPath)
    {
        try
        {
            throw new FileNotFoundException($"Could not find {secretPath}", secretPath);
        }
        catch (FileNotFoundException e)
        {
            throw new InvalidOperationException($"Syncing {secretPath} failed", e);
        }
    }

    [Fact]
    public async Task The_agent_sends_crashes_and_counts_only_after_the_user_opts_in_and_never_names_or_paths()
    {
        var a = await SyncAccountAsync("diagnostics@example.com");
        await using var d = await StartDaemonAsync();
        await d.Client.SignInAsync(new AgentV1.SignInRequest { Server = _factory.Server.BaseAddress.ToString(), Email = a.Email, Password = Password }, cancellationToken: Ct);
        const string secret = "/home/jon/DataSynx/Secret Plans 2027.docx";
        Exception crash;
        try
        {
            ThrowNested(secret);
            throw new InvalidOperationException("not reached");
        }
        catch (InvalidOperationException e)
        {
            crash = e;
        }

        // Not opted in (the default): the report is deleted unsent.
        Assert.False((await d.Client.GetPreferencesAsync(new AgentV1.GetPreferencesRequest(), cancellationToken: Ct)).ShareDiagnostics);
        d.Daemon.Crashes.Save(CrashReports.From(crash, "agent", _time.GetUtcNow()));
        UsageCounters.Uploaded();
        var before = CrashLogs().Count;
        Assert.False(await d.Daemon.Diagnostics.SendAsync(Ct));
        Assert.Empty(d.Daemon.Crashes.Pending());
        Assert.Equal(before, CrashLogs().Count);

        // Opted in: the agent's and the app's reports go, then are deleted.
        var prefs = await d.Client.GetPreferencesAsync(new AgentV1.GetPreferencesRequest(), cancellationToken: Ct);
        prefs.ShareDiagnostics = true;
        Assert.True((await d.Client.SetPreferencesAsync(prefs, cancellationToken: Ct)).ShareDiagnostics);
        d.Daemon.Crashes.Save(CrashReports.From(crash, "agent", _time.GetUtcNow()));
        var appCrash = CrashReports.From(new NotSupportedException("in " + secret), "app", _time.GetUtcNow());
        d.Daemon.Crashes.Save(appCrash);
        UsageCounters.Uploaded();
        Assert.True(await d.Daemon.Diagnostics.SendAsync(Ct));
        Assert.Empty(d.Daemon.Crashes.Pending());
        var sent = CrashLogs().Skip(before).ToList();
        Assert.Contains(sent, r => r.Message.Contains("System.InvalidOperationException <- System.IO.FileNotFoundException", StringComparison.Ordinal)
            && r.Message.Contains(nameof(ThrowNested), StringComparison.Ordinal) && r.Message.Contains("(agent ", StringComparison.Ordinal));
        Assert.Contains(sent, r => r.Message.Contains("(app ", StringComparison.Ordinal) && r.Message.Contains("System.NotSupportedException", StringComparison.Ordinal));
        LogLeakDetector.AssertNoLeaks(_factory.Services.GetFakeLogCollector().GetSnapshot(), [secret, "Secret Plans", "/home/jon", a.Email]);
        Assert.False(await d.Daemon.Diagnostics.SendAsync(Ct)); // nothing left to send
    }
}
