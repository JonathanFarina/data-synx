using System.Text;
using System.Text.RegularExpressions;

namespace DataSynx.Sync.Local;

/// <summary>
/// How names on disk map to the namespace (sync-and-transfer.md §1.6): names are NFC (macOS hands back NFD on APFS and
/// accepts either), paths in the state database are relative to the sync root and '/'-separated, and a few names are
/// never synced (the default ignore list, user-extendable).
/// </summary>
public static partial class LocalNames
{
    private static readonly string[] DefaultIgnored = [".DS_Store", "Thumbs.db", "desktop.ini", "Icon\r"];

    /// <summary>The NFC form of a name read from disk.</summary>
    public static string Normalize(string name) => (name ?? throw new ArgumentNullException(nameof(name))).Normalize(NormalizationForm.FormC);

    /// <summary>The relative path of a child: <c>parent/name</c>, or just the name at the top.</summary>
    public static string Child(string parentPath, string name) => parentPath.Length == 0 ? name : parentPath + "/" + name;

    /// <summary>The OS path of a relative path under <paramref name="root"/>.</summary>
    public static string ToOsPath(string root, string relativePath) =>
        relativePath.Length == 0 ? root : Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>
    /// The OS path of a relative path as it's actually spelled on disk. Names are kept in NFC, but Windows (NTFS) and
    /// Linux don't normalise, so a name created in NFD is only found under its NFD spelling: where the NFC path doesn't
    /// exist, each missing component is looked up among its parent's entries by its normalised name. If nothing
    /// matches, the plain <see cref="ToOsPath"/> is returned (and simply won't exist).
    /// </summary>
    public static string Resolve(string root, string relativePath)
    {
        var direct = ToOsPath(root, relativePath);
        if (relativePath.Length == 0 || Path.Exists(direct))
        {
            return direct;
        }

        var current = root;
        foreach (var part in relativePath.Split('/'))
        {
            var next = Path.Combine(current, part);
            if (!Path.Exists(next))
            {
                try
                {
                    next = new DirectoryInfo(current).EnumerateFileSystemInfos()
                        .FirstOrDefault(e => string.Equals(Normalize(e.Name), part, StringComparison.Ordinal))?.FullName;
                }
                catch (IOException)
                {
                    next = null;
                }
                catch (UnauthorizedAccessException)
                {
                    next = null;
                }

                if (next is null)
                {
                    return direct;
                }
            }

            current = next;
        }

        return current;
    }

    /// <summary>
    /// Whether a name is never synced: OS clutter (<c>.DS_Store</c>, <c>Thumbs.db</c>, <c>desktop.ini</c>, <c>Icon\r</c>),
    /// Office and LibreOffice lock files (<c>~$*</c>, <c>.~lock.*</c>), <c>*.tmp</c> files, and the agent's own temporary
    /// files (<c>.dsx-*</c>); plus any of <paramref name="extra"/> (exact names or <c>*</c> wildcards, case-insensitive).
    /// </summary>
    public static bool IsIgnored(string name, IReadOnlyCollection<string>? extra = null)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (DefaultIgnored.Any(d => string.Equals(d, name, StringComparison.OrdinalIgnoreCase))
            || name.StartsWith("~$", StringComparison.Ordinal)
            || name.StartsWith(".~lock.", StringComparison.Ordinal)
            || name.StartsWith(".dsx-", StringComparison.Ordinal)
            || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return extra is not null && extra.Any(pattern => Wildcard(pattern).IsMatch(name));
    }

    private static Regex Wildcard(string pattern) =>
        new("^" + Regex.Escape(pattern).Replace("\\*", ".*", StringComparison.Ordinal) + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
}
