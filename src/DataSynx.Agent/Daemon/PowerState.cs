using System.Diagnostics;

namespace DataSynx.Agent.Daemon;

/// <summary>What the device is running on (F-8.4): battery or mains, and a metered connection or not.</summary>
/// <param name="OnBattery">On battery power (null: can't tell).</param>
/// <param name="Metered">The connection is metered (null: can't tell).</param>
public sealed record PowerReading(bool? OnBattery, bool? Metered);

/// <summary>Reads <see cref="PowerReading"/> (tests: a fake).</summary>
public interface IPowerState
{
    /// <summary>Whether this platform can tell when it's on battery.</summary>
    bool BatterySupported { get; }

    /// <summary>Whether this platform can tell when the connection is metered.</summary>
    bool MeteredSupported { get; }

    /// <summary>Now.</summary>
    Task<PowerReading> ReadAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The OS's view: on Linux, <c>/sys/class/power_supply</c> for mains vs battery and NetworkManager's <c>Metered</c>
/// property (through <c>busctl</c>); on macOS, <c>pmset -g batt</c> for the power source and Network.framework's path
/// monitor for an expensive or constrained (Low Data Mode) connection (<see cref="MacNetworkPath"/>, F-8.8); on Windows,
/// the power status and the connection's cost hint (<see cref="WindowsPower"/>, F-8.10).
/// </summary>
public sealed class OsPowerState : IPowerState
{
    private readonly string _sysfs;

    /// <summary>The OS's view (<paramref name="sysfs"/>: the power-supply folder, for tests).</summary>
    public OsPowerState(string sysfs = "/sys/class/power_supply") => _sysfs = sysfs;

    /// <inheritdoc />
    public bool BatterySupported => OperatingSystem.IsMacOS() || OperatingSystem.IsWindows() || (OperatingSystem.IsLinux() && Directory.Exists(_sysfs));

    /// <inheritdoc />
    public bool MeteredSupported => OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsWindows();

    /// <inheritdoc />
    public async Task<PowerReading> ReadAsync(CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsMacOS())
        {
            var batt = await RunAsync("pmset", ["-g", "batt"], cancellationToken).ConfigureAwait(false);
            return new PowerReading(MacOnBattery(batt), await MacNetworkPath.MeteredAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false));
        }

        if (OperatingSystem.IsLinux())
        {
            var metered = await RunAsync("busctl", ["get-property", "org.freedesktop.NetworkManager", "/org/freedesktop/NetworkManager", "org.freedesktop.NetworkManager", "Metered"], cancellationToken).ConfigureAwait(false);
            return new PowerReading(LinuxOnBattery(_sysfs), NetworkManagerMetered(metered));
        }

        if (OperatingSystem.IsWindows())
        {
            return WindowsPower.Read();
        }

        return new PowerReading(null, null);
    }

    /// <summary>A macOS network path is metered if it's expensive (cellular, a personal hotspot) or constrained (Low Data Mode).</summary>
    public static bool MacMetered(bool expensive, bool constrained) => expensive || constrained;

    /// <summary>From <c>pmset -g batt</c>: "Now drawing from 'Battery Power'" or "'AC Power'".</summary>
    public static bool? MacOnBattery(string? output) =>
        output is null ? null
        : output.Contains("'Battery Power'", StringComparison.Ordinal) ? true
        : output.Contains("'AC Power'", StringComparison.Ordinal) ? false
        : null;

    /// <summary>
    /// From sysfs: on battery when there's a battery and no mains or USB supply is online; null without a battery (a
    /// desktop, or a VM).
    /// </summary>
    public static bool? LinuxOnBattery(string sysfs)
    {
        if (!Directory.Exists(sysfs))
        {
            return null;
        }

        var batteries = false;
        foreach (var supply in Directory.EnumerateDirectories(sysfs))
        {
            var type = Read(Path.Combine(supply, "type"));
            if (type == "Battery")
            {
                batteries = true;
            }
            else if (type is "Mains" or "USB" or "USB_C" or "USB_PD" && Read(Path.Combine(supply, "online")) == "1")
            {
                return false;
            }
        }

        return batteries ? true : null;

        static string? Read(string path)
        {
            try
            {
                return File.ReadAllText(path).Trim();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    /// <summary>NetworkManager's <c>Metered</c> (<c>u 1</c> yes, <c>u 3</c> guessed yes, <c>u 2/4</c> no, <c>u 0</c> unknown).</summary>
    public static bool? NetworkManagerMetered(string? output) => output?.Trim() switch
    {
        "u 1" or "u 3" => true,
        "u 2" or "u 4" => false,
        _ => null,
    };

    private static async Task<string?> RunAsync(string file, string[] args, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args)
        {
            start.ArgumentList.Add(a);
        }

        try
        {
            using var process = Process.Start(start);
            if (process is null)
            {
                return null;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var output = await process.StandardOutput.ReadToEndAsync(timeout.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return process.ExitCode == 0 ? output : null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null; // the tool isn't there, or didn't answer: can't tell
        }
    }
}
