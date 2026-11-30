using DataSynx.Api.Nodes;

namespace DataSynx.Api.Tests;

/// <summary>Change-feed cursors name the journal entry they stand at, so a restored server spots a rewound history (F-9.6).</summary>
public sealed class NamespaceCursorTests
{
    [Fact]
    public void A_cursor_round_trips_with_its_fingerprint_and_paging_start()
    {
        var fingerprint = NamespaceCursor.Fingerprint(DateTimeOffset.FromUnixTimeMilliseconds(1_795_000_000_123).AddTicks(4560), Guid.Parse("0190a0b1-2222-7000-8000-000000000001"));
        Assert.Equal("6608b01611240-00000001", fingerprint); // microseconds since 1970 in hex, then the ID's random end

        Assert.True(NamespaceCursor.TryParse(NamespaceCursor.Format(42, fingerprint), out var seq, out var since, out var parsed));
        Assert.Equal((42L, 42L, fingerprint), (seq, since, parsed));
        Assert.True(NamespaceCursor.TryParse(NamespaceCursor.Format(42, fingerprint, 30), out seq, out since, out parsed));
        Assert.Equal((42L, 30L, fingerprint), (seq, since, parsed));
        Assert.Equal(NamespaceCursor.Format(42, fingerprint), NamespaceCursor.Format(42, fingerprint, 42)); // no run: no start
        Assert.True(NamespaceCursor.TryParse(NamespaceCursor.Format(0, NamespaceCursor.Origin), out seq, out _, out parsed));
        Assert.Equal((0L, "0"), (seq, parsed));
    }

    [Fact]
    public void Older_cursors_still_parse_without_a_fingerprint()
    {
        Assert.True(NamespaceCursor.TryParse("c1.17", out var seq, out var since, out var fingerprint));
        Assert.Equal((17L, 17L, (string?)null), (seq, since, fingerprint));
        Assert.True(NamespaceCursor.TryParse("c1.17.9", out seq, out since, out fingerprint));
        Assert.Equal((17L, 9L, (string?)null), (seq, since, fingerprint));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("c1")]
    [InlineData("c1.x")]
    [InlineData("c1.5.9")]          // a run can't start after its position
    [InlineData("c1.-5")]
    [InlineData("c2.5")]            // no fingerprint
    [InlineData("c2.5.ABC")]        // not lower-case hex
    [InlineData("c2.5.ab;cd")]
    [InlineData("c2.5.ab.9")]
    [InlineData("c2.5.ab.1.2")]
    [InlineData("c3.5.ab")]
    [InlineData("s1.5.ab")]
    public void Anything_else_is_refused(string? cursor) => Assert.False(NamespaceCursor.TryParse(cursor, out _, out _, out _));

    [Fact]
    public void Two_entries_at_the_same_position_in_different_histories_have_different_fingerprints()
    {
        var node = Guid.CreateVersion7();
        var at = DateTimeOffset.UtcNow;
        Assert.NotEqual(NamespaceCursor.Fingerprint(at, node), NamespaceCursor.Fingerprint(at.AddTicks(10), node)); // the same node, re-committed later
        Assert.NotEqual(NamespaceCursor.Fingerprint(at, node), NamespaceCursor.Fingerprint(at, Guid.CreateVersion7())); // another node at the same time
    }
}
