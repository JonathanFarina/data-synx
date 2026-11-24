using System.Text.Json;
using System.Text.Json.Serialization;

namespace DataSynx.Agent.Daemon;

/// <summary>
/// What the background agent remembers between starts (D-61): the server last used, the sync folder, whether the
/// initial selective sync was done, and the preferences (F-8.4). Nothing secret: the session is in <see cref="DataSynx.Sync.Secrets.SessionStore"/>.
/// </summary>
public sealed record AgentSettings
{
    private const string FileName = "settings.json";

    /// <summary>The server last signed in or up with.</summary>
    public Uri? Server { get; init; }

    /// <summary>The folder kept in sync (full path).</summary>
    public string? Folder { get; init; }

    /// <summary>The initial selective sync was done (or skipped): sync may start.</summary>
    public bool SelectionDone { get; init; }

    /// <summary>Upload limit in bytes per second (0: none).</summary>
    public long UploadLimit { get; init; }

    /// <summary>Download limit in bytes per second (0: none).</summary>
    public long DownloadLimit { get; init; }

    /// <summary>Pause transfers while on battery power.</summary>
    public bool PauseOnBattery { get; init; }

    /// <summary>Pause transfers while on a metered connection.</summary>
    public bool PauseOnMetered { get; init; }

    /// <summary>Start the agent (and the app, if <see cref="AppPath"/> is known) at login.</summary>
    public bool StartAtLogin { get; init; }

    /// <summary>The app's executable, to start at login with the agent.</summary>
    public string? AppPath { get; init; }

    /// <summary>Names never synced, on top of the built-in ones (exact, or with <c>*</c>).</summary>
    public IReadOnlyList<string> IgnorePatterns { get; init; } = [];

    /// <summary>How to reach the server: <c>system</c> (default), <c>none</c> or <c>manual</c>.</summary>
    public string Proxy { get; init; } = "system";

    /// <summary>With a manual proxy: its address.</summary>
    public string? ProxyUrl { get; init; }

    /// <summary>Opted in to sending crash reports and usage counts (F-8.14). Off unless the user turns it on.</summary>
    public bool ShareDiagnostics { get; init; }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>The settings in <paramref name="dataDirectory"/>, or empty ones.</summary>
    public static AgentSettings Load(string dataDirectory)
    {
        var path = Path.Combine(dataDirectory, FileName);
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<AgentSettings>(File.ReadAllBytes(path), Json) ?? new AgentSettings() : new AgentSettings();
        }
        catch (JsonException)
        {
            return new AgentSettings(); // unreadable: start setup again rather than refuse to run
        }
    }

    /// <summary>Saves them (atomically: a crash leaves the old or the new file).</summary>
    public void Save(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        var path = Path.Combine(dataDirectory, FileName);
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(this, Json));
        File.Move(temp, path, overwrite: true);
    }
}
