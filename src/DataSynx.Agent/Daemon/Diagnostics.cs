using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using DiagnosticsV1 = DataSynx.Protocol.Diagnostics.V1;

namespace DataSynx.Agent.Daemon;

/// <summary>
/// Crash reports made safe to send (F-8.14, clients.md §5): the exception's type names and the code locations it passed
/// through (namespace, type and method), never its message, data or file paths, which can hold names and paths.
/// </summary>
public static partial class CrashReports
{
    /// <summary>At most this many exception types (outermost first).</summary>
    public const int MaxTypes = 8;

    /// <summary>At most this many frames (innermost first).</summary>
    public const int MaxFrames = 64;

    /// <summary>A report of <paramref name="exception"/> from <paramref name="component"/> (<c>agent</c> or <c>app</c>).</summary>
    public static DiagnosticsV1.Crash From(Exception exception, string component, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var crash = new DiagnosticsV1.Crash { Component = component, AtUnixSeconds = at.ToUnixTimeSeconds() };
        for (var e = exception; e is not null && crash.ExceptionTypes.Count < MaxTypes; e = e is AggregateException { InnerExceptions.Count: > 0 } a ? a.InnerExceptions[0] : e.InnerException)
        {
            crash.ExceptionTypes.Add(CodeName(e.GetType()) ?? "Exception");
        }

        foreach (var frame in new StackTrace(exception, fNeedFileInfo: false).GetFrames())
        {
            if (crash.Frames.Count >= MaxFrames)
            {
                break;
            }

            if (frame.GetMethod() is { } method && CodeName(method.DeclaringType) is { } type && Safe(method.Name))
            {
                crash.Frames.Add(type + "." + method.Name);
            }
        }

        return crash;
    }

    /// <summary>A type's full name without generic arguments, or null if it isn't a plain code name.</summary>
    public static string? CodeName(Type? type)
    {
        if (type is null)
        {
            return null;
        }

        var name = type.IsGenericType ? type.GetGenericTypeDefinition().FullName : type.FullName;
        name = name?.Split('[')[0];
        return name is not null && Safe(name) ? name : null;
    }

    private static bool Safe(string name) => name.Length is > 0 and <= 200 && CodeNamePattern().IsMatch(name);

    // Must stay within what the server accepts (DiagnosticsGrpcService).
    [GeneratedRegex(@"^[A-Za-z_<][A-Za-z0-9_.<>`+|]{0,199}$", RegexOptions.CultureInvariant)]
    private static partial Regex CodeNamePattern();
}

/// <summary>Counts for the usage report (F-8.14): files moved each way and sessions that failed. Process-wide.</summary>
public static class UsageCounters
{
    private static long _uploaded;
    private static long _downloaded;
    private static long _failures;

    /// <summary>A file reached the account.</summary>
    public static void Uploaded() => Interlocked.Increment(ref _uploaded);

    /// <summary>A file arrived here.</summary>
    public static void Downloaded() => Interlocked.Increment(ref _downloaded);

    /// <summary>A sync session stopped with an error.</summary>
    public static void Failed() => Interlocked.Increment(ref _failures);

    /// <summary>The counts so far.</summary>
    public static (ulong Uploaded, ulong Downloaded, ulong Failures) Read() =>
        ((ulong)Interlocked.Read(ref _uploaded), (ulong)Interlocked.Read(ref _downloaded), (ulong)Interlocked.Read(ref _failures));

    /// <summary>Takes <paramref name="sent"/> off the counts (what came in meanwhile stays).</summary>
    public static void Subtract((ulong Uploaded, ulong Downloaded, ulong Failures) sent)
    {
        Interlocked.Add(ref _uploaded, -(long)sent.Uploaded);
        Interlocked.Add(ref _downloaded, -(long)sent.Downloaded);
        Interlocked.Add(ref _failures, -(long)sent.Failures);
    }
}

/// <summary>
/// Crash reports waiting to be sent, as files in the data folder's <c>diagnostics</c> folder (written as a process dies,
/// sent at the next opportunity, and deleted unsent if the user hasn't opted in). The app drops its own there too.
/// </summary>
public sealed class DiagnosticsStore(string dataDirectory)
{
    /// <summary>At most this many are kept (the newest).</summary>
    public const int MaxKept = 10;

    /// <summary>The folder.</summary>
    public string Folder { get; } = Path.Combine(dataDirectory, "diagnostics");

    /// <summary>Keeps a crash report.</summary>
    public void Save(DiagnosticsV1.Crash crash)
    {
        ArgumentNullException.ThrowIfNull(crash);
        Directory.CreateDirectory(Folder);
        var name = $"crash-{DateTimeOffset.FromUnixTimeSeconds(crash.AtUnixSeconds):yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..8]}.json";
        File.WriteAllText(Path.Combine(Folder, name), JsonFormatter.Default.Format(crash));
    }

    /// <summary>The reports waiting, newest first; unreadable files and the oldest beyond <see cref="MaxKept"/> are deleted.</summary>
    public IReadOnlyList<(string Path, DiagnosticsV1.Crash Crash)> Pending()
    {
        if (!Directory.Exists(Folder))
        {
            return [];
        }

        var all = new List<(string, DiagnosticsV1.Crash)>();
        foreach (var path in Directory.EnumerateFiles(Folder, "crash-*.json").OrderByDescending(p => p, StringComparer.Ordinal))
        {
            try
            {
                if (all.Count < MaxKept && new FileInfo(path).Length <= 64 * 1024)
                {
                    all.Add((path, DiagnosticsV1.Crash.Parser.ParseJson(File.ReadAllText(path))));
                    continue;
                }
            }
            catch (InvalidProtocolBufferException)
            {
            }
            catch (InvalidJsonException)
            {
            }

            File.Delete(path);
        }

        return all;
    }

    /// <summary>Deletes every waiting report (the user hasn't opted in).</summary>
    public void Clear()
    {
        if (Directory.Exists(Folder))
        {
            foreach (var path in Directory.EnumerateFiles(Folder, "crash-*.json"))
            {
                File.Delete(path);
            }
        }
    }
}

/// <summary>
/// Sends what's waiting (crash reports and usage counts) to the server the user signed in with, if they opted in
/// (F-8.14, D-63). Without the opt-in it deletes the waiting crash reports and forgets the counts.
/// </summary>
public sealed class DiagnosticsReporter(DiagnosticsStore store, string dataDirectory, Func<Uri, GrpcChannel> channel, TimeProvider time)
{
    private DateTimeOffset _since = time.GetUtcNow();

    /// <summary>What a report says about this client.</summary>
    public static DiagnosticsV1.ReportRequest Header()
    {
        var v = typeof(DiagnosticsReporter).Assembly.GetName().Version ?? new Version(0, 0, 0);
        var os = Environment.OSVersion.Version;
        return new DiagnosticsV1.ReportRequest
        {
            Version = $"{Math.Max(v.Major, 0)}.{Math.Max(v.Minor, 0)}.{Math.Max(v.Build, 0)}",
            Os = OperatingSystem.IsMacOS() ? "macos" : OperatingSystem.IsWindows() ? "windows" : "linux",
            OsVersion = $"{Math.Max(os.Major, 0)}.{Math.Max(os.Minor, 0)}",
            Arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64",
        };
    }

    /// <summary>Sends (or, without the opt-in, discards) what's waiting. Returns whether a report was sent.</summary>
    public async Task<bool> SendAsync(CancellationToken cancellationToken)
    {
        var settings = AgentSettings.Load(dataDirectory);
        if (!settings.ShareDiagnostics)
        {
            store.Clear();
            UsageCounters.Subtract(UsageCounters.Read());
            _since = time.GetUtcNow();
            return false;
        }

        if (settings.Server is not { } server)
        {
            return false;
        }

        var pending = store.Pending();
        var counts = UsageCounters.Read();
        var request = Header();
        request.Crashes.AddRange(pending.Select(p => p.Crash));
        var period = (uint)Math.Clamp((time.GetUtcNow() - _since).TotalSeconds, 1, 7 * 24 * 3600);
        if (counts != default)
        {
            request.Usage = new DiagnosticsV1.Usage { PeriodSeconds = period, FilesUploaded = counts.Uploaded, FilesDownloaded = counts.Downloaded, SyncFailures = counts.Failures };
        }

        if (request.Crashes.Count == 0 && request.Usage is null)
        {
            return false;
        }

        try
        {
            using var c = channel(server);
            await new DiagnosticsV1.DiagnosticsService.DiagnosticsServiceClient(c).ReportAsync(request, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (RpcException e) when (e.StatusCode == StatusCode.InvalidArgument)
        {
            store.Clear(); // the server won't take these: don't keep trying
            return false;
        }
        catch (RpcException)
        {
            return false; // offline, or rate-limited: next time
        }

        foreach (var (path, _) in pending)
        {
            File.Delete(path);
        }

        UsageCounters.Subtract(counts);
        _since = time.GetUtcNow();
        return true;
    }
}
