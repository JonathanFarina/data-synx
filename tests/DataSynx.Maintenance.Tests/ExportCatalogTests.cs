namespace DataSynx.Maintenance.Tests;

/// <summary>Finding each account's newest export in a store, for restoring everything after losing the database (F-9.6).</summary>
public sealed class ExportCatalogTests
{
    [Fact]
    public void Each_accounts_newest_export_is_found_rewrapped_headers_keep_their_place_and_other_keys_are_ignored()
    {
        var a = Guid.Parse("0190a0b1-0000-7000-8000-000000000001");
        var b = Guid.Parse("0190a0b1-0000-7000-8000-000000000002");
        string Key(Guid account, string name) => $"exports/{account:N}/{name}";
        var keys = new[]
        {
            Key(a, "20261120-031500-40.dsxe"),
            Key(a, "20261122-031500-55-rw1795900000000.dsxe"),   // re-wrapped after a key move: still the newest
            Key(a, "20261121-031500-47.dsxe"),
            Key(b, "20261101-010000-3.dsxe"),
            Key(b, "20261101-010000-3.dsxe.tmp"),                // not an export
            "exports/not-a-guid/20261130-000000-9.dsxe",
            $"packs/{a:N}/x.pack",
            $"exports/{a:N}/nested/20261201-000000-99.dsxe",     // not at the account's level
        };

        var newest = ExportCatalog.NewestPerAccount(keys);
        Assert.Equal(2, newest.Count);
        Assert.Equal(Key(a, "20261122-031500-55-rw1795900000000.dsxe"), newest[a]);
        Assert.Equal(Key(b, "20261101-010000-3.dsxe"), newest[b]);
        Assert.Empty(ExportCatalog.NewestPerAccount([]));
    }
}
