namespace DataSynx.Desktop.Agent;

/// <summary>
/// Where this user's background agent keeps its files and listens (D-61): the same data folder the agent uses, with
/// <c>agent.sock</c> and the <c>agent-ipc-token</c> file in it; on Windows, <c>agent-ipc-pipe</c> naming the agent's
/// pipe instead of the socket (F-8.10). The app never reads anything else there.
/// </summary>
/// <param name="DataDirectory">The agent's data folder.</param>
public sealed record AgentLocation(string DataDirectory)
{
    /// <summary>The socket's file name.</summary>
    public const string SocketFileName = "agent.sock";

    /// <summary>The token file's name.</summary>
    public const string TokenFileName = "agent-ipc-token";

    /// <summary>The socket.</summary>
    public string SocketPath => Path.Combine(DataDirectory, SocketFileName);

    /// <summary>The token file.</summary>
    public string TokenPath => Path.Combine(DataDirectory, TokenFileName);

    /// <summary>The pipe-name file's name (Windows).</summary>
    public const string PipeFileName = "agent-ipc-pipe";

    /// <summary>The file naming the running agent's pipe (Windows).</summary>
    public string PipeFilePath => Path.Combine(DataDirectory, PipeFileName);

    /// <summary>The running agent's pipe (Windows), or null if it isn't running.</summary>
    public string? ReadPipeName()
    {
        try
        {
            var name = File.ReadAllText(PipeFilePath).Trim();
            return name.Length > 0 ? name : null;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>The default for this user: what <c>datasynx-agent</c> uses without <c>--data</c>.</summary>
    public static AgentLocation ForCurrentUser() => new(DefaultDataDirectory());

    /// <summary><c>~/Library/Application Support/DataSynx</c> on macOS, the local application-data folder elsewhere.</summary>
    public static string DefaultDataDirectory() => OperatingSystem.IsMacOS()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "DataSynx")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "DataSynx");

    /// <summary>The token the running agent wrote, or null if it isn't running.</summary>
    public string? ReadToken()
    {
        try
        {
            var token = File.ReadAllText(TokenPath).Trim();
            return token.Length > 0 ? token : null;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }
}
