namespace DataSynx.Maintenance;

/// <summary>
/// Finding exports in a store (F-9.6): after losing the database, an operator knows no account IDs, only the store.
/// Keys are <c>exports/&lt;account without dashes&gt;/&lt;yyyyMMdd-HHmmss&gt;-&lt;journal position&gt;[-rw&lt;ms&gt;].dsxe</c>
/// (<see cref="ExportScheduler"/>), so within an account the ordinally greatest key is the newest export (a re-wrapped
/// header keeps its original's place, F-2.10).
/// </summary>
public static class ExportCatalog
{
    /// <summary>The prefix every export is under.</summary>
    public const string Prefix = "exports/";

    /// <summary>Each account's newest export among <paramref name="keys"/>; keys that aren't exports are ignored.</summary>
    public static IReadOnlyDictionary<Guid, string> NewestPerAccount(IEnumerable<string> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var newest = new Dictionary<Guid, string>();
        foreach (var key in keys)
        {
            var parts = key.Split('/');
            if (parts.Length != 3 || parts[0] + "/" != Prefix || !parts[2].EndsWith(".dsxe", StringComparison.Ordinal)
                || !Guid.TryParseExact(parts[1], "N", out var account))
            {
                continue;
            }

            if (!newest.TryGetValue(account, out var current) || string.CompareOrdinal(key, current) > 0)
            {
                newest[account] = key;
            }
        }

        return newest;
    }
}
