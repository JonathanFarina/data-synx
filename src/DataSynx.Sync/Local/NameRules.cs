namespace DataSynx.Sync.Local;

/// <summary>The kinds of file system a name has to be materialised on.</summary>
public enum NamePlatform
{
    /// <summary>NTFS / ReFS through Win32.</summary>
    Windows = 1,

    /// <summary>APFS.</summary>
    MacOS = 2,

    /// <summary>ext4, btrfs and friends.</summary>
    Linux = 3,
}

/// <summary>
/// Which names can exist on which platform (sync-and-transfer.md §1.6). Names are synced whatever they are, but one the
/// local file system can't hold (on Windows: <c>&lt;&gt;:"/\|?*</c> and control characters, a trailing dot or space, the
/// reserved device names <c>CON</c>, <c>PRN</c>, <c>AUX</c>, <c>NUL</c>, <c>COM1</c>–<c>COM9</c>, <c>LPT1</c>–<c>LPT9</c>)
/// is not materialised on that device: the UI lists it as "can't sync on this device" rather than renaming the user's
/// files.
/// </summary>
public static class NameRules
{
    private static readonly HashSet<string> WindowsReserved = new(
        ["CON", "PRN", "AUX", "NUL", .. Enumerable.Range(1, 9).Select(i => $"COM{i}"), .. Enumerable.Range(1, 9).Select(i => $"LPT{i}")],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>The platform this process runs on.</summary>
    public static NamePlatform Current => OperatingSystem.IsWindows() ? NamePlatform.Windows : OperatingSystem.IsMacOS() ? NamePlatform.MacOS : NamePlatform.Linux;

    /// <summary>Why <paramref name="name"/> can't exist on <paramref name="platform"/>, or null if it can.</summary>
    public static string? WhyNotOn(string name, NamePlatform platform)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Length == 0 || name is "." or "..")
        {
            return "not a name";
        }

        if (name.Contains('/', StringComparison.Ordinal) || name.Contains('\0', StringComparison.Ordinal))
        {
            return "contains '/' or a NUL character";
        }

        if (platform != NamePlatform.Windows)
        {
            return null;
        }

        foreach (var c in name)
        {
            if (c < 0x20 || c is '<' or '>' or ':' or '"' or '\\' or '|' or '?' or '*')
            {
                return c < 0x20 ? "contains a control character" : $"contains '{c}'";
            }
        }

        if (name[^1] is '.' or ' ')
        {
            return "ends with a dot or a space";
        }

        // CON, con.txt and CON .txt are all the device (whatever follows the first dot doesn't matter).
        var stem = name.Split('.')[0].TrimEnd(' ');
        return WindowsReserved.Contains(stem) ? $"'{stem}' is a reserved device name" : null;
    }

    /// <summary>Whether <paramref name="name"/> can exist on this platform.</summary>
    public static bool CanMaterialize(string name) => WhyNotOn(name, Current) is null;
}
