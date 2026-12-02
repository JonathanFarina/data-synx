using DataSynx.Agent.Daemon;
using DataSynx.Agent.Ipc;
using DataSynx.Protocol.Agent.V1;
using DataSynx.Sync.Local;
using DataSynx.Sync.State;
using DataSynx.Transfer.Scheduling;
using Grpc.Core;
using Microsoft.Data.Sqlite;

namespace DataSynx.Agent.Tests;

/// <summary>The preferences the app sets (F-8.4), applied by the background agent: what's saved, what's refused, and how.</summary>
public sealed class PreferencesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dsx-prefs-" + Guid.NewGuid().ToString("N")[..8]);

    private sealed class FakePower(bool battery = true, bool metered = true) : IPowerState
    {
        public PowerReading Reading { get; set; } = new(false, false);

        public bool BatterySupported => battery;

        public bool MeteredSupported => metered;

        public Task<PowerReading> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(Reading);
    }

    private string Data => Path.Combine(_dir, "data");

    private string Home => Path.Combine(_dir, "home");

    // On Windows the login items are registry values: a scratch key of this test's own, never the real Run key.
    private readonly string _testKey = @"Software\DataSynx.Tests\" + Guid.NewGuid().ToString("N")[..8];

    private string RunKey => _testKey + @"\Run";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (OperatingSystem.IsWindows())
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(_testKey, throwOnMissingSubKey: false);
        }

        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    private (AgentPreferences Prefs, AgentSupervisor Supervisor, FakePower Power, List<string> Restarts) New()
    {
        Directory.CreateDirectory(Data);
        var supervisor = new AgentSupervisor();
        var power = new FakePower();
        var restarts = new List<string>();
        var prefs = new AgentPreferences(Data, supervisor, async work =>
        {
            restarts.Add("stopped");
            await work();
        }, power, new LoginItems(Home, RunKey))
        {
            AgentCommand = () => ["/opt/datasynx/datasynx-agent"],
        };
        return (prefs, supervisor, power, restarts);
    }

    private (AgentControl Control, IDisposable Cleanup) Control()
    {
        var state = SyncStateDb.Open(Path.Combine(_dir, "state.db"), Guid.CreateVersion7());
        var scheduler = new TransferScheduler();
        Directory.CreateDirectory(Path.Combine(_dir, "root"));
        var control = new AgentControl(state, new Lock(), scheduler, new LocalTrash(Path.Combine(_dir, "root")), new BandwidthLimiter(0), new BandwidthLimiter(0), Guid.CreateVersion7());
        return (control, new Both(state, scheduler));
    }

    private sealed class Both(IDisposable a, IDisposable b) : IDisposable
    {
        public void Dispose()
        {
            a.Dispose();
            b.Dispose();
        }
    }

    [Fact]
    public async Task Preferences_are_saved_checked_and_returned_whole()
    {
        var (prefs, _, _, restarts) = New();
        var defaults = prefs.Get();
        Assert.Equal((0UL, 0UL, false, false, false, ProxyMode.System), (defaults.UploadLimitBytesPerSecond, defaults.DownloadLimitBytesPerSecond, defaults.PauseOnBattery, defaults.PauseOnMetered, defaults.StartAtLogin, defaults.ProxyMode));
        Assert.Equal((true, true), (defaults.BatterySupported, defaults.MeteredSupported));

        var request = new Preferences { UploadLimitBytesPerSecond = 500_000, DownloadLimitBytesPerSecond = 2_000_000, PauseOnBattery = true, ProxyMode = ProxyMode.Manual, ProxyUrl = " http://proxy.example.com:8080 " };
        request.IgnorePatterns.AddRange(["*.log", " node_modules ", "*.LOG", ""]);
        var saved = await prefs.SetAsync(request, Ct);
        Assert.Equal((500_000UL, 2_000_000UL, true, ProxyMode.Manual, "http://proxy.example.com:8080/"), (saved.UploadLimitBytesPerSecond, saved.DownloadLimitBytesPerSecond, saved.PauseOnBattery, saved.ProxyMode, saved.ProxyUrl));
        Assert.Equal(["*.log", "node_modules"], saved.IgnorePatterns);
        Assert.Equal(["stopped"], restarts); // ignore patterns and the proxy changed: the session starts again with them
        Assert.Equal(saved, prefs.Get());

        // The same again: nothing to restart for. Only the proxy changing: a restart; only a limit: none.
        await prefs.SetAsync(saved, Ct);
        Assert.Single(restarts);
        var direct = saved.Clone();
        direct.ProxyMode = ProxyMode.None;
        direct.ProxyUrl = string.Empty;
        await prefs.SetAsync(direct, Ct);
        Assert.Equal(2, restarts.Count);
        direct.UploadLimitBytesPerSecond = 1;
        await prefs.SetAsync(direct, Ct);
        Assert.Equal(2, restarts.Count);
        saved = await prefs.SetAsync(saved, Ct);
        Assert.Equal(3, restarts.Count);

        // Refused, and nothing changes.
        foreach (var (bad, why) in new (Action<Preferences>, string)[]
        {
            (p => p.IgnorePatterns.Add("Docs/old"), "not a path"),
            (p => p.IgnorePatterns.Add("**"), "isn't an ignore pattern"),
            (p => p.IgnorePatterns.AddRange(Enumerable.Range(0, 101).Select(i => $"f{i}")), "At most 100"),
            (p => p.ProxyUrl = "socks5://proxy:1080", "proxy address"),
            (p => p.ProxyUrl = "http://user:secret@proxy:8080", "proxy address"),
            (p => p.AppPath = "DataSynx.app", "full path"),
        })
        {
            var attempt = saved.Clone();
            bad(attempt);
            var e = await Assert.ThrowsAsync<RpcException>(() => prefs.SetAsync(attempt, Ct));
            Assert.Equal(StatusCode.InvalidArgument, e.StatusCode);
            Assert.Contains(why, e.Status.Detail, StringComparison.Ordinal);
        }

        Assert.Equal(saved, prefs.Get());
        Assert.Equal(NetworkSettings.Of(AgentSettings.Load(Data)), new NetworkSettings("manual", new Uri("http://proxy.example.com:8080/")));
    }

    [Fact]
    public async Task Limits_apply_to_the_running_session_at_once()
    {
        var (prefs, supervisor, _, _) = New();
        var (control, cleanup) = Control();
        using var _ = cleanup;
        supervisor.Attach(control);
        await prefs.SetAsync(new Preferences { UploadLimitBytesPerSecond = 1000, DownloadLimitBytesPerSecond = 3000 }, Ct);
        Assert.Equal((1000L, 3000L), control.BandwidthLimits);
    }

    [Fact]
    public async Task On_battery_or_a_metered_connection_transfers_pause_with_the_reason_and_the_users_own_pause_is_kept()
    {
        var (prefs, supervisor, power, _) = New();
        var (control, cleanup) = Control();
        using var _ = cleanup;
        supervisor.Attach(control);

        // Not asked for: nothing pauses, whatever the power.
        power.Reading = new PowerReading(true, true);
        await prefs.ApplyPowerAsync(Ct);
        Assert.Equal(SyncState.UpToDate, control.Status.State);

        await prefs.SetAsync(new Preferences { PauseOnBattery = true, PauseOnMetered = true }, Ct);
        Assert.Equal((SyncState.Paused, "Paused while on battery power"), (control.Status.State, control.Status.PausedReason));
        power.Reading = new PowerReading(false, true);
        await prefs.ApplyPowerAsync(Ct);
        Assert.Equal("Paused while on a metered connection", control.Status.PausedReason);

        // The user's own pause wins over the reason, and survives the power coming back.
        control.Pause();
        Assert.Equal((SyncState.Paused, string.Empty), (control.Status.State, control.Status.PausedReason));
        power.Reading = new PowerReading(false, false);
        await prefs.ApplyPowerAsync(Ct);
        Assert.Equal(SyncState.Paused, control.Status.State);
        control.Resume();
        Assert.Equal(SyncState.UpToDate, control.Status.State);

        // Resuming by hand while a preference holds: still paused, for that reason.
        power.Reading = new PowerReading(true, null);
        await prefs.ApplyPowerAsync(Ct);
        control.Resume();
        Assert.Equal((SyncState.Paused, "Paused while on battery power"), (control.Status.State, control.Status.PausedReason));

        // Can't tell (a desktop): not paused.
        power.Reading = new PowerReading(null, null);
        await prefs.ApplyPowerAsync(Ct);
        Assert.Equal(SyncState.UpToDate, control.Status.State);
    }

    [Fact]
    public async Task Starting_at_login_writes_and_removes_the_items_for_the_agent_and_the_app()
    {
        var (prefs, _, _, _) = New();
        var items = prefs.LoginItems;
        var appPath = OperatingSystem.IsWindows() ? @"C:\Users\Jo Smith\AppData\Local\DataSynx\DataSynx.exe" : "/Applications/DataSynx.app/Contents/MacOS/DataSynx";
        await prefs.SetAsync(new Preferences { StartAtLogin = true, AppPath = appPath }, Ct);
        if (OperatingSystem.IsWindows())
        {
            // F-8.10: values under the current user's Run key, each argument quoted for Windows.
            Assert.Equal($"\"/opt/datasynx/datasynx-agent\" \"serve\" \"--data\" \"{Data}\"", items.RunCommand(LoginItems.AgentId));
            Assert.Equal($"\"{appPath}\" \"--background\"", items.RunCommand(LoginItems.AppId));
            Assert.True(items.Enabled);
            await prefs.SetAsync(new Preferences { StartAtLogin = false }, Ct);
            Assert.Null(items.RunCommand(LoginItems.AgentId));
            Assert.Null(items.RunCommand(LoginItems.AppId));
            Assert.False(items.Enabled);
            Assert.Equal(appPath, prefs.Get().AppPath);
            return;
        }

        var agent = File.ReadAllText(items.PathOf(LoginItems.AgentId));
        var app = File.ReadAllText(items.PathOf(LoginItems.AppId));
        Assert.StartsWith(Home, items.PathOf(LoginItems.AgentId), StringComparison.Ordinal);
        if (OperatingSystem.IsMacOS())
        {
            Assert.Contains("<string>/opt/datasynx/datasynx-agent</string>", agent, StringComparison.Ordinal);
            Assert.Contains("<string>serve</string>", agent, StringComparison.Ordinal);
            Assert.Contains("<string>--background</string>", app, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains($"Exec=\"/opt/datasynx/datasynx-agent\" \"serve\" \"--data\" \"{Data}\"", agent, StringComparison.Ordinal);
            Assert.Contains("Exec=\"/Applications/DataSynx.app/Contents/MacOS/DataSynx\" \"--background\"", app, StringComparison.Ordinal);
        }

        Assert.True(items.Enabled);
        await prefs.SetAsync(new Preferences { StartAtLogin = false }, Ct);
        Assert.False(File.Exists(items.PathOf(LoginItems.AgentId)));
        Assert.False(File.Exists(items.PathOf(LoginItems.AppId)));
        Assert.Equal("/Applications/DataSynx.app/Contents/MacOS/DataSynx", prefs.Get().AppPath); // remembered for next time
    }

    [Theory]
    [InlineData("plain", "\"plain\"")]
    [InlineData("/home/Jo Smith/agent", "\"/home/Jo Smith/agent\"")]
    [InlineData("a\"b", "\"a\\\\\"b\"")]
    [InlineData("$HOME`x`", "\"\\\\$HOME\\\\`x\\\\`\"")]
    [InlineData("C:\\x", "\"C:\\\\\\\\x\"")]
    [InlineData("100%", "\"100%%\"")]
    public void Autostart_arguments_are_quoted_as_the_desktop_entry_spec_says(string arg, string quoted) => Assert.Equal(quoted, LoginItems.Quote(arg));

    [Fact]
    public void Launch_agent_arguments_are_escaped()
    {
        var plist = LoginItems.Plist("com.datasynx.agent", ["/Users/a&b/agent", "serve", "--data", "/x<y>"]);
        Assert.Contains("<string>/Users/a&amp;b/agent</string>", plist, StringComparison.Ordinal);
        Assert.Contains("<string>/x&lt;y&gt;</string>", plist, StringComparison.Ordinal);
        Assert.Contains("<key>RunAtLoad</key>", plist, StringComparison.Ordinal);
        Assert.DoesNotContain("KeepAlive", plist, StringComparison.Ordinal); // quitting is respected
        Assert.Throws<ArgumentException>(() => LoginItems.Quote("two\nlines"));
    }

    [Theory]
    [InlineData("Now drawing from 'Battery Power'\n -InternalBattery-0 (id=1)\t85%; discharging", true)]
    [InlineData("Now drawing from 'AC Power'\n -InternalBattery-0 (id=1)\t100%; charged", false)]
    [InlineData("Now drawing from 'UPS Power'", null)]
    [InlineData(null, null)]
    public void The_power_source_is_read_from_pmset(string? output, bool? onBattery) => Assert.Equal(onBattery, OsPowerState.MacOnBattery(output));

    [Theory]
    [InlineData("u 1\n", true)]
    [InlineData("u 3", true)]
    [InlineData("u 2", false)]
    [InlineData("u 4", false)]
    [InlineData("u 0", null)]
    [InlineData(null, null)]
    public void Metered_is_read_from_network_manager(string? output, bool? metered) => Assert.Equal(metered, OsPowerState.NetworkManagerMetered(output));

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]   // cellular or a personal hotspot
    [InlineData(false, true, true)]   // Low Data Mode
    [InlineData(true, true, true)]
    public void On_macOS_an_expensive_or_constrained_path_is_metered(bool expensive, bool constrained, bool metered) =>
        Assert.Equal(metered, OsPowerState.MacMetered(expensive, constrained));

    [Fact]
    public async Task On_macOS_the_network_path_monitor_answers()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "Network.framework is macOS only.");
        var power = new OsPowerState();
        Assert.True(power.MeteredSupported);
        var first = await power.ReadAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(first.Metered); // a CI runner's wired network: false; a laptop on a hotspot: true
        Assert.Equal(first.Metered, (await power.ReadAsync(TestContext.Current.CancellationToken)).Metered); // the monitor keeps running
    }

    [Fact]
    public void Battery_is_read_from_sysfs()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Linux's sysfs names (with ':') can't be made on Windows; the reader is Linux-only.");
        var sysfs = Path.Combine(_dir, "power_supply");
        void Supply(string name, string type, string? online = null)
        {
            Directory.CreateDirectory(Path.Combine(sysfs, name));
            File.WriteAllText(Path.Combine(sysfs, name, "type"), type + "\n");
            if (online is not null)
            {
                File.WriteAllText(Path.Combine(sysfs, name, "online"), online + "\n");
            }
        }

        Assert.Null(OsPowerState.LinuxOnBattery(sysfs)); // no folder
        Directory.CreateDirectory(sysfs);
        Assert.Null(OsPowerState.LinuxOnBattery(sysfs)); // no battery: a desktop
        Supply("BAT0", "Battery");
        Supply("AC", "Mains", "0");
        Assert.True(OsPowerState.LinuxOnBattery(sysfs));
        File.WriteAllText(Path.Combine(sysfs, "AC", "online"), "1");
        Assert.False(OsPowerState.LinuxOnBattery(sysfs));
        File.WriteAllText(Path.Combine(sysfs, "AC", "online"), "0");
        Supply("ucsi-source-psy-USBC000:001", "USB", "1");
        Assert.False(OsPowerState.LinuxOnBattery(sysfs)); // charging over USB-C
    }

    [Fact]
    public void The_proxy_setting_decides_how_the_server_is_reached()
    {
        using (var direct = new NetworkSettings("none", null).Handler())
        {
            Assert.False(direct.UseProxy);
        }

        using (var manual = new NetworkSettings("manual", new Uri("http://proxy.example.com:8080")).Handler())
        {
            Assert.True(manual.UseProxy);
            Assert.Equal(new Uri("http://proxy.example.com:8080/"), manual.Proxy!.GetProxy(new Uri("https://sync.example.com/")));
        }

        using (var system = NetworkSettings.System.Handler())
        {
            Assert.True(system.UseProxy);
            Assert.Null(system.Proxy); // the default proxy
        }

        Assert.Equal(NetworkSettings.System, NetworkSettings.Of(new AgentSettings { Proxy = "manual", ProxyUrl = null }));
    }

    [Fact]
    public async Task Moving_the_folder_is_checked_before_syncing_stops()
    {
        var (prefs, _, _, restarts) = New();
        var folder = Path.Combine(_dir, "Sync");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "a.txt"), "a");
        (AgentSettings.Load(Data) with { Folder = folder }).Save(Data);
        Directory.CreateDirectory(Path.Combine(_dir, "taken"));
        foreach (var (target, why) in new[]
        {
            ("relative", "full path"),
            (Path.Combine(folder, "inner"), "into itself"),
            (Path.Combine(Data, "x"), "DataSynx's own files"),
            (Path.Combine(_dir, "taken"), "already there"),
            (Path.Combine(_dir, "nowhere", "Sync"), "doesn't exist"),
        })
        {
            var e = await Assert.ThrowsAsync<RpcException>(() => prefs.MoveFolderAsync(target, Ct));
            Assert.Contains(why, e.Status.Detail, StringComparison.Ordinal);
        }

        Assert.Empty(restarts);
        var to = Path.Combine(_dir, "Moved", "DataSynx");
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        Assert.Equal(to, await prefs.MoveFolderAsync(to + Path.DirectorySeparatorChar, Ct));
        Assert.Equal(["stopped"], restarts);
        Assert.Equal("a", File.ReadAllText(Path.Combine(to, "a.txt")));
        Assert.False(Directory.Exists(folder));
        Assert.Equal(to, AgentSettings.Load(Data).Folder);
    }
}
