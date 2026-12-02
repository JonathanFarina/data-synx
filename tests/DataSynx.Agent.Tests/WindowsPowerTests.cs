using DataSynx.Agent.Daemon;

namespace DataSynx.Agent.Tests;

/// <summary>F-8.10: battery and metered connections as Windows reports them, and Windows' default folders.</summary>
public sealed class WindowsPowerTests
{
    [Theory]
    [InlineData(WindowsPower.AcOffline, 0, true)]                       // a laptop, unplugged
    [InlineData(WindowsPower.AcOnline, 8, false)]                       // plugged in, charging
    [InlineData(WindowsPower.AcOffline, WindowsPower.NoBattery, null)]  // no battery at all (a desktop, a VM)
    [InlineData(WindowsPower.AcOnline, WindowsPower.UnknownBattery, null)]
    [InlineData(255, 1, null)]                                          // the mains status is unknown
    public void Battery_is_read_from_the_power_status(byte acLine, byte batteryFlag, bool? onBattery) =>
        Assert.Equal(onBattery, WindowsPower.OnBattery(acLine, batteryFlag));

    [Theory]
    [InlineData(WindowsPower.CostHint.Unrestricted, false, false, false, false)]
    [InlineData(WindowsPower.CostHint.Fixed, false, false, false, true)]       // a data cap, or "set as metered connection"
    [InlineData(WindowsPower.CostHint.Variable, false, false, false, true)]    // charged by the byte
    [InlineData(WindowsPower.CostHint.Unrestricted, false, false, true, true)] // roaming
    [InlineData(WindowsPower.CostHint.Unrestricted, true, false, false, true)] // near the data limit
    [InlineData(WindowsPower.CostHint.Unknown, false, false, false, null)]
    public void Metered_follows_the_connections_cost(WindowsPower.CostHint cost, bool approaching, bool over, bool roaming, bool? metered) =>
        Assert.Equal(metered, WindowsPower.Metered(cost, approaching, over, roaming));

    [Fact]
    public async Task Windows_answers_without_failing()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows APIs.");
        var power = new OsPowerState();
        Assert.True(power.BatterySupported);
        Assert.True(power.MeteredSupported);
        var reading = await power.ReadAsync(TestContext.Current.CancellationToken);
        Assert.Null(reading.OnBattery); // GitHub's Windows runners are VMs without a battery
    }

    [Fact]
    public void The_sync_folder_defaults_to_DataSynx_in_the_users_profile() =>
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "DataSynx"), Onboarding.DefaultFolder); // %USERPROFILE%\DataSynx on Windows
}
