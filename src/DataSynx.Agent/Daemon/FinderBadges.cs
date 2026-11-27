using System.Text.Json;
using Microsoft.Extensions.Logging;
using System.Text.Json.Serialization;
using DataSynx.Agent.Ipc;
using DataSynx.Protocol.Agent.V1;

namespace DataSynx.Agent.Daemon;

/// <summary>What Finder's badges show, as written for the extension (F-8.9, D-64).</summary>
/// <param name="Root">The sync folder (absolute).</param>
/// <param name="State"><c>ok</c>, <c>syncing</c>, <c>paused</c>, <c>offline</c>, <c>attention</c> or <c>stopped</c>.</param>
/// <param name="Syncing">Paths still to upload or download, relative to the root with <c>/</c>; a folder covers what's in it.</param>
/// <param name="Problems">Paths that need the user (can't sync here, unseen conflict copies); same form.</param>
/// <param name="Truncated">The lists were too long and were cut: treat the whole folder as syncing.</param>
/// <param name="Version">The file format's version (the extension ignores a file with another).</param>
public sealed record BadgeSnapshot(
    [property: JsonPropertyName("root")] string Root,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("syncing")] IReadOnlyList<string> Syncing,
    [property: JsonPropertyName("problems")] IReadOnlyList<string> Problems,
    [property: JsonPropertyName("truncated")] bool Truncated,
    [property: JsonPropertyName("version")] int Version = 1)
{
    /// <summary>Nothing to badge: the agent isn't syncing.</summary>
    public static BadgeSnapshot Stopped(string root) => new(root, "stopped", [], [], false);
}

/// <summary>
/// Writes <c>badges.json</c> for the Finder extension (F-8.9, D-64) into the app group's container, the only place a
/// sandboxed extension can read: the agent's state, the files still syncing and the ones that need the user. Menu actions
/// don't come this way: the extension opens <c>datasynx:</c> links, which the app handles (F-8.7).
/// </summary>
public sealed partial class FinderBadges(string folder, ILogger? log = null)
{
    private string? _lastFailure;

    /// <summary>The file's name in the container.</summary>
    public const string FileName = "badges.json";

    /// <summary>At most this many paths per list; beyond it, <see cref="BadgeSnapshot.Truncated"/>.</summary>
    public const int MaxPaths = 10_000;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };
    private string? _last;

    /// <summary>The file.</summary>
    public string FilePath => Path.Combine(folder, FileName);

    /// <summary>
    /// Where Finder's extension reads the badges on macOS: <c>&lt;data folder&gt;/Finder</c>, which holds nothing but
    /// <see cref="FileName"/>. The extension is sandboxed with a read-only exception for exactly this folder under the
    /// default data folder (D-67), so it can't see the agent's other files (the IPC token among them). Not the app group's
    /// container: macOS refuses an unsandboxed Developer ID agent that container without a provisioning profile, which a
    /// bare executable can't carry. Null elsewhere.
    /// </summary>
    public static string? FolderFor(string dataDirectory) => OperatingSystem.IsMacOS() ? Path.Combine(dataDirectory, "Finder") : null;

    /// <summary>What to show now, from the agent's status and the engine's latest plan.</summary>
    public static BadgeSnapshot From(AgentStatus status, IReadOnlyList<string> pending, IReadOnlyList<string> problems)
    {
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(pending);
        ArgumentNullException.ThrowIfNull(problems);
        var syncing = pending.Concat(status.Mounts.Where(m => m.State == "syncing").Select(m => m.Path));
        var stuck = problems.Concat(status.Mounts.Where(m => m.State is not ("syncing" or "up to date")).Select(m => m.Path));
        var (s, cutS) = Bounded(syncing);
        var (p, cutP) = Bounded(stuck);
        var state = status.State switch
        {
            SyncState.UpToDate => "ok",
            SyncState.Syncing => "syncing",
            SyncState.Paused => "paused",
            SyncState.Offline => "offline",
            SyncState.Error or SyncState.WaitingForConfirmation => "attention",
            _ => "stopped",
        };
        return new BadgeSnapshot(status.SyncRoot, state, s, p, cutS || cutP);
    }

    private static (IReadOnlyList<string> Paths, bool Cut) Bounded(IEnumerable<string> paths)
    {
        var all = paths.Select(p => p.Replace('\\', '/').Trim('/')).Where(p => p.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return all.Count > MaxPaths ? (all[..MaxPaths], true) : (all, false);
    }

    /// <summary>The file's text.</summary>
    public static string Serialize(BadgeSnapshot snapshot) => JsonSerializer.Serialize(snapshot, Json);

    /// <summary>Writes the snapshot if it changed (atomically, readable by this user only). Returns whether it wrote.</summary>
    public bool Write(BadgeSnapshot snapshot)
    {
        var text = Serialize(snapshot);
        if (text == _last)
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(folder);
        }
        else
        {
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var temp = FilePath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var stream = new FileStream(temp, options))
        using (var writer = new StreamWriter(stream))
        {
            writer.Write(text);
        }

        File.Move(temp, FilePath, overwrite: true);
        _last = text;
        return true;
    }

    /// <summary>
    /// Keeps the file current while a session runs (at most every <paramref name="settle"/>), then marks it stopped.
    /// Never throws for a write that fails: badges aren't worth stopping syncing for.
    /// </summary>
    public async Task FollowAsync(AgentControl control, TimeSpan settle, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(control);
        var root = control.Status.SyncRoot;
        try
        {
            await foreach (var status in control.WatchAsync(cancellationToken).ConfigureAwait(false))
            {
                root = status.SyncRoot.Length > 0 ? status.SyncRoot : root;
                TryWrite(From(status, control.Pending, [.. control.Unsyncable.Select(u => u.Path), .. control.UnseenConflictCopies()]));
                await Task.Delay(settle, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            // Badges aren't worth stopping syncing for, but they shouldn't vanish without a word either.
            if (log is not null)
            {
                LogFollowFailed(log, e);
            }
        }
        finally
        {
            TryWrite(BadgeSnapshot.Stopped(root));
        }
    }

    private void TryWrite(BadgeSnapshot snapshot)
    {
        try
        {
            Write(snapshot);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (log is not null && e.Message != _lastFailure)
            {
                _lastFailure = e.Message; // once per kind of failure, not every half second
                LogWriteFailed(log, FilePath, e);
            }
        }
    }

    [LoggerMessage(EventId = 5301, Level = LogLevel.Warning, Message = "Couldn't write Finder's badges to {Path}")]
    private static partial void LogWriteFailed(ILogger logger, string path, Exception exception);

    [LoggerMessage(EventId = 5302, Level = LogLevel.Error, Message = "Finder's badges stopped updating")]
    private static partial void LogFollowFailed(ILogger logger, Exception exception);
}
