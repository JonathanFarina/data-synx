using System.Diagnostics;
using System.Text.RegularExpressions;
using DataSynx.Protocol.Diagnostics.V1;
using Google.Protobuf;

namespace DataSynx.Desktop.Agent;

/// <summary>
/// The app's crashes (F-8.14), written where the agent keeps its crash reports (<c>diagnostics</c> in its data folder)
/// for it to send if the user opted in, or delete if not. Like the agent's: the exception's type names and the code
/// locations only, never its message or file paths.
/// </summary>
public static partial class AppCrashes
{
    /// <summary>A report of <paramref name="exception"/>, sanitized as the agent sanitizes its own.</summary>
    public static Crash Report(Exception exception, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var crash = new Crash { Component = "app", AtUnixSeconds = at.ToUnixTimeSeconds() };
        for (var e = exception; e is not null && crash.ExceptionTypes.Count < 8; e = e is AggregateException { InnerExceptions.Count: > 0 } a ? a.InnerExceptions[0] : e.InnerException)
        {
            crash.ExceptionTypes.Add(CodeName(e.GetType()) ?? "Exception");
        }

        foreach (var frame in new StackTrace(exception, fNeedFileInfo: false).GetFrames())
        {
            if (crash.Frames.Count >= 64)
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

    /// <summary>Writes the report into <paramref name="dataDirectory"/>'s <c>diagnostics</c> folder. Never throws.</summary>
    public static void Save(string dataDirectory, Exception exception, DateTimeOffset at)
    {
        try
        {
            var folder = Path.Combine(dataDirectory, "diagnostics");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, $"crash-{at:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..8]}.json"), JsonFormatter.Default.Format(Report(exception, at)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Crashing anyway.
        }
    }

    private static string? CodeName(Type? type)
    {
        if (type is null)
        {
            return null;
        }

        var name = (type.IsGenericType ? type.GetGenericTypeDefinition().FullName : type.FullName)?.Split('[')[0];
        return name is not null && Safe(name) ? name : null;
    }

    private static bool Safe(string name) => name.Length is > 0 and <= 200 && CodeNamePattern().IsMatch(name);

    // The same rule as the agent's CrashReports and the server's DiagnosticsGrpcService.
    [GeneratedRegex(@"^[A-Za-z_<][A-Za-z0-9_.<>`+|]{0,199}$", RegexOptions.CultureInvariant)]
    private static partial Regex CodeNamePattern();
}
