using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.RegularExpressions;
using DataSynx.Api.Accounts;
using DataSynx.Protocol.Diagnostics.V1;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;

namespace DataSynx.Api.Diagnostics;

/// <summary>
/// Opt-in crash reports and usage counts from the clients (F-8.14, D-63). Anonymous and rate-limited per network. Every
/// field is checked against a strict allow-list (versions, OS names, .NET type and method names), so nothing a user
/// typed or named can get through, then passed into this server's OpenTelemetry pipeline: a structured log entry per
/// crash and counters for the rest. Nothing is stored in the database.
/// </summary>
[AllowAnonymous]
public sealed partial class DiagnosticsGrpcService(RateLimiter limits, ILogger<DiagnosticsGrpcService> logger) : DiagnosticsService.DiagnosticsServiceBase
{
    /// <summary>The meter (picked up as <c>DataSynx.*</c> by the hosting defaults).</summary>
    public const string MeterName = "DataSynx.Clients";

    internal const int MaxCrashes = 10;
    internal const int MaxTypes = 8;
    internal const int MaxFrames = 64;
    private static readonly string[] Systems = ["macos", "linux", "windows"];
    private static readonly string[] Architectures = ["arm64", "x64"];

    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> Crashes = Meter.CreateCounter<long>("datasynx.client.crashes", description: "Client crashes reported (opt-in)");
    private static readonly Counter<long> Uploaded = Meter.CreateCounter<long>("datasynx.client.files_uploaded", description: "Files uploaded by clients that report usage (opt-in)");
    private static readonly Counter<long> Downloaded = Meter.CreateCounter<long>("datasynx.client.files_downloaded", description: "Files downloaded by clients that report usage (opt-in)");
    private static readonly Counter<long> Failures = Meter.CreateCounter<long>("datasynx.client.sync_failures", description: "Client sync sessions that stopped with an error (opt-in)");
    private static readonly Counter<long> Reports = Meter.CreateCounter<long>("datasynx.client.reports", description: "Diagnostics reports accepted");

    /// <inheritdoc />
    public override async Task<ReportResponse> Report(ReportRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        await limits.HitAsync("diagnostics.ip", ClientNetwork.LimitKey(ClientNetwork.Address(context.GetHttpContext())), context.CancellationToken).ConfigureAwait(false);
        Check(request);

        var tags = new TagList { { "client.version", request.Version }, { "os", request.Os }, { "os.version", request.OsVersion }, { "arch", request.Arch } };
        Reports.Add(1, tags);
        foreach (var crash in request.Crashes)
        {
            var crashTags = tags;
            crashTags.Add("component", crash.Component);
            crashTags.Add("exception", crash.ExceptionTypes[0]);
            Crashes.Add(1, crashTags);
            LogCrash(logger, crash.Component, request.Version, request.Os, request.OsVersion, request.Arch, string.Join(" <- ", crash.ExceptionTypes), string.Join(" | ", crash.Frames));
        }

        if (request.Usage is { } usage)
        {
            Uploaded.Add((long)usage.FilesUploaded, tags);
            Downloaded.Add((long)usage.FilesDownloaded, tags);
            Failures.Add((long)usage.SyncFailures, tags);
        }

        return new ReportResponse();
    }

    /// <summary>Refuses anything outside the allow-list, without echoing what was sent.</summary>
    internal static void Check(ReportRequest request)
    {
        Require(VersionPattern().IsMatch(request.Version), "version");
        Require(Systems.Contains(request.Os, StringComparer.Ordinal), "os");
        Require(OsVersionPattern().IsMatch(request.OsVersion), "os_version");
        Require(Architectures.Contains(request.Arch, StringComparer.Ordinal), "arch");
        Require(request.Crashes.Count <= MaxCrashes, "crashes");
        foreach (var crash in request.Crashes)
        {
            Require(crash.Component is "agent" or "app", "component");
            Require(crash.AtUnixSeconds > 0, "at_unix_seconds");
            Require(crash.ExceptionTypes.Count is > 0 and <= MaxTypes && crash.ExceptionTypes.All(t => CodeName().IsMatch(t)), "exception_types");
            Require(crash.Frames.Count <= MaxFrames && crash.Frames.All(f => CodeName().IsMatch(f)), "frames");
        }

        if (request.Usage is { } usage)
        {
            const ulong plausible = 10_000_000; // per report
            Require(usage.PeriodSeconds is > 0 and <= 7 * 24 * 3600, "period_seconds");
            Require(usage.FilesUploaded <= plausible && usage.FilesDownloaded <= plausible && usage.SyncFailures <= plausible, "usage");
        }
    }

    private static void Require(bool ok, string field)
    {
        if (!ok)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, $"The report's {field} isn't one this server accepts."));
        }
    }

    [GeneratedRegex(@"^[0-9]{1,4}\.[0-9]{1,4}\.[0-9]{1,6}$", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"^[0-9]{1,3}(\.[0-9]{1,3})?$", RegexOptions.CultureInvariant)]
    private static partial Regex OsVersionPattern();

    // A .NET type or method name without generic arguments: letters, digits and the punctuation compilers use in
    // generated names. No spaces, slashes, colons, quotes, brackets or @, so no paths, addresses or sentences.
    [GeneratedRegex(@"^[A-Za-z_<][A-Za-z0-9_.<>`+|]{0,199}$", RegexOptions.CultureInvariant)]
    private static partial Regex CodeName();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Client crash ({Component} {Version}, {Os} {OsVersion} {Arch}): {Exceptions} at {Frames}")]
    private static partial void LogCrash(ILogger logger, string component, string version, string os, string osVersion, string arch, string exceptions, string frames);
}
