using System.Text.Json;
using System.Text.Json.Serialization;

namespace DataSynx.Agent.Daemon;

/// <summary>
/// What the background agent remembers between starts (D-61): the server last used, the sync folder, and whether the
/// initial selective sync was done. Nothing secret: the session is in <see cref="DataSynx.Sync.Secrets.SessionStore"/>.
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
