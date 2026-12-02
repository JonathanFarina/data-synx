using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DataSynx.Agent.Daemon;

/// <summary>
/// Windows' view of power and the connection (F-8.10): <c>GetSystemPowerStatus</c> for battery vs mains, and
/// <c>GetNetworkConnectivityHint</c> (Windows 10 2004 and later) for whether the connection costs money.
/// </summary>
public static partial class WindowsPower
{
    /// <summary>The <c>ACLineStatus</c> value for "offline": running on battery.</summary>
    public const byte AcOffline = 0;

    /// <summary>The <c>ACLineStatus</c> value for "online".</summary>
    public const byte AcOnline = 1;

    /// <summary>The <c>BatteryFlag</c> bit for "no system battery".</summary>
    public const byte NoBattery = 128;

    /// <summary>The <c>BatteryFlag</c> value for "unknown status".</summary>
    public const byte UnknownBattery = 255;

    /// <summary>On battery from <c>SYSTEM_POWER_STATUS</c>: null without a battery (a desktop, a VM) or when Windows can't tell.</summary>
    public static bool? OnBattery(byte acLineStatus, byte batteryFlag) =>
        batteryFlag == UnknownBattery || (batteryFlag & NoBattery) != 0 ? null
        : acLineStatus == AcOffline ? true
        : acLineStatus == AcOnline ? false
        : null;

    /// <summary>The connection's cost (<c>NL_NETWORK_CONNECTIVITY_COST_HINT</c>).</summary>
    public enum CostHint
    {
        /// <summary>Unknown.</summary>
        Unknown = 0,

        /// <summary>Unlimited.</summary>
        Unrestricted = 1,

        /// <summary>A data cap.</summary>
        Fixed = 2,

        /// <summary>Charged by the byte.</summary>
        Variable = 3,
    }

    /// <summary>
    /// Metered as Windows means it (the "metered connection" switch, a mobile plan): a capped or per-byte cost, or
    /// roaming, or near or over the data limit. Null when Windows doesn't know.
    /// </summary>
    public static bool? Metered(CostHint cost, bool approachingDataLimit, bool overDataLimit, bool roaming) =>
        cost is CostHint.Fixed or CostHint.Variable || approachingDataLimit || overDataLimit || roaming ? true
        : cost == CostHint.Unrestricted ? false
        : null;

    /// <summary>Now (Windows only).</summary>
    [SupportedOSPlatform("windows")]
    public static PowerReading Read()
    {
        bool? battery = GetSystemPowerStatus(out var power) ? OnBattery(power.AcLineStatus, power.BatteryFlag) : null;
        bool? metered = null;
        try
        {
            if (GetNetworkConnectivityHint(out var hint) == 0)
            {
                metered = Metered((CostHint)hint.ConnectivityCost, hint.ApproachingDataLimit != 0, hint.OverDataLimit != 0, hint.Roaming != 0);
            }
        }
        catch (EntryPointNotFoundException)
        {
            // older than Windows 10 2004: can't tell
        }

        return new PowerReading(battery, metered);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte AcLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ConnectivityHint
    {
        public int ConnectivityLevel;
        public int ConnectivityCost;
        public byte ApproachingDataLimit;
        public byte OverDataLimit;
        public byte Roaming;
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemPowerStatus(out SystemPowerStatus status);

    [LibraryImport("iphlpapi.dll")]
    private static partial uint GetNetworkConnectivityHint(out ConnectivityHint hint);
}
