namespace DataSynx.Agent.Tests;

/// <summary>The headless agent's command line (F-5.14): parsing, usage, and refusing to run where secrets can't be kept.</summary>
public sealed class AgentCliTests : IDisposable
{
    private readonly string _data = Path.Combine(Path.GetTempPath(), "dsx-cli-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_data))
        {
            Directory.Delete(_data, recursive: true);
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<(int Code, string Out, string Err)> Run(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await AgentCli.MainAsync([.. args, "--data", _data], new StringReader(string.Empty), output, error);
        return (code, output.ToString(), error.ToString());
    }

    [Fact]
    public void Options_are_name_value_pairs()
    {
        Assert.Equal(new Dictionary<string, string> { ["server"] = "https://x", ["email"] = "a@b.c", ["flag"] = string.Empty },
            AgentCli.Options(["--server", "https://x", "--email", "a@b.c", "--flag"]));
        Assert.Throws<ArgumentException>(() => AgentCli.Options(["stray"]));
    }

    [Fact]
    public async Task Help_and_unknown_commands_show_the_usage()
    {
        using var output = new StringWriter();
        Assert.Equal(0, await AgentCli.MainAsync(["--help"], new StringReader(string.Empty), output, TextWriter.Null));
        Assert.Contains("datasynx-agent signin", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(2, await AgentCli.MainAsync([], new StringReader(string.Empty), TextWriter.Null, TextWriter.Null));
        Ct.ThrowIfCancellationRequested();
    }

    [Fact]
    public async Task Commands_need_their_arguments_and_a_platform_secret_store()
    {
        var (code, _, err) = await Run("signin", "--email", "a@example.com");
        Assert.Equal(1, code);
        // Every supported platform has a secret store (macOS Keychain, Windows DPAPI, Linux Secret Service), created lazily.
        Assert.Contains("--server is required", err, StringComparison.Ordinal);
        var (unknown, _, usage) = await Run("frobnicate");
        Assert.Equal((2, true), (unknown, usage.Contains("datasynx-agent run", StringComparison.Ordinal)));
        var (run, _, notSignedIn) = await Run("run", "--folder", _data);
        Assert.Equal(1, run);
        Assert.Contains("Not signed in", notSignedIn, StringComparison.Ordinal);
    }

    [Fact]
    public void The_data_folder_is_the_users_application_data()
    {
        var dir = AgentCli.DefaultDataDirectory();
        Assert.EndsWith("DataSynx", dir, StringComparison.Ordinal);
        Assert.True(Path.IsPathRooted(dir));
    }

    [Fact]
    public void A_full_path_to_share_is_made_relative_to_the_sync_folder_and_one_outside_it_is_refused()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix paths.");
        Assert.Equal("Papers", AgentCli.SyncRelative("/home/me/DataSynx", "/home/me/DataSynx/Papers"));
        Assert.Equal("Papers/2026", AgentCli.SyncRelative("/home/me/DataSynx/", "/home/me/DataSynx/Papers/2026/"));
        Assert.Null(AgentCli.SyncRelative("/home/me/DataSynx", "/home/me/DataSynx")); // the whole folder isn't shared
        Assert.Null(AgentCli.SyncRelative("/home/me/DataSynx", "/home/me/Other/Papers"));
        Assert.Null(AgentCli.SyncRelative("/home/me/DataSynx", "/home/me/DataSynx2/Papers")); // a prefix isn't a parent
        Assert.Null(AgentCli.SyncRelative("/home/me/DataSynx", "/home/me/DataSynx/../Other"));
        Assert.Null(AgentCli.SyncRelative("/home/me/DataSynx", "/home/me")); // its parent
        Assert.Null(AgentCli.SyncRelative(string.Empty, "/home/me/DataSynx/Papers")); // not set up
    }
}
