using DataSynx.Core.Formats;
using DataSynx.Sync.Sharing;

namespace DataSynx.Sync.Tests;

/// <summary>Clients check a version's author against the signed grants themselves (F-6.4).</summary>
public sealed class EditRightsTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeMilliseconds(1_760_000_000_000);
    private readonly Guid _owner = Guid.CreateVersion7(), _alice = Guid.CreateVersion7(), _bob = Guid.CreateVersion7(), _carol = Guid.CreateVersion7();
    private readonly Guid _root = Guid.CreateVersion7(), _top = Guid.CreateVersion7(), _inner = Guid.CreateVersion7(), _file = Guid.CreateVersion7(), _elsewhere = Guid.CreateVersion7();

    private IReadOnlyList<Guid> Path => [_file, _inner, _top, _root];

    private static ShareGrant Grant(Guid granter, Guid recipient, Guid node, ShareRole role = ShareRole.Editor, bool reshare = false, DateTimeOffset? created = null, DateTimeOffset? expires = null) =>
        new(Guid.CreateVersion7(), node, true, 0, role, reshare, granter, recipient, new byte[32], created ?? T0, expires);

    private bool May(Guid author, DateTimeOffset at, params ShareGrant[] grants) => EditRights.MayHaveWritten(_owner, author, Path, at, grants);

    [Fact]
    public void The_owner_and_editors_with_a_grant_from_the_owner_may_write()
    {
        Assert.True(May(_owner, T0));
        Assert.True(May(_alice, T0.AddHours(1), Grant(_owner, _alice, _top)));
        Assert.True(May(_alice, T0.AddHours(1), Grant(_owner, _alice, _file)));
        Assert.False(May(_alice, T0.AddHours(1)));
        Assert.False(May(_alice, T0.AddHours(1), Grant(_owner, _alice, _top, ShareRole.Viewer)));
        Assert.False(May(_alice, T0.AddHours(1), Grant(_owner, _alice, _elsewhere)));
        Assert.False(May(_alice, T0.AddHours(1), Grant(_owner, _bob, _top)));
        Assert.False(May(_alice, T0.AddHours(-1), Grant(_owner, _alice, _top)));                          // before the grant
        Assert.False(May(_alice, T0.AddHours(2), Grant(_owner, _alice, _top, expires: T0.AddHours(1))));  // after it expired
        Assert.False(May(_alice, T0.AddHours(1), Grant(_bob, _alice, _top)));                             // from someone with no rights
    }

    [Fact]
    public void A_reshared_editor_needs_a_chain_back_to_the_owner_with_the_reshare_right_at_each_step()
    {
        var aliceFromOwner = Grant(_owner, _alice, _top, reshare: true);
        var bobFromAlice = Grant(_alice, _bob, _inner, created: T0.AddMinutes(10));
        Assert.True(May(_bob, T0.AddHours(1), aliceFromOwner, bobFromAlice));
        Assert.False(May(_bob, T0.AddHours(1), Grant(_owner, _alice, _top), bobFromAlice));                         // no re-share right
        Assert.False(May(_bob, T0.AddHours(1), Grant(_owner, _alice, _top, ShareRole.Viewer, reshare: true), bobFromAlice)); // a viewer can't make an editor
        Assert.False(May(_bob, T0.AddHours(1), Grant(_owner, _alice, _inner, reshare: true), Grant(_alice, _bob, _top, created: T0.AddMinutes(10)))); // wider than its parent
        Assert.False(May(_bob, T0.AddHours(1), Grant(_owner, _alice, _top, reshare: true, created: T0.AddMinutes(20)), bobFromAlice)); // granted before Alice could
        Assert.False(May(_bob, T0.AddHours(1), Grant(_owner, _alice, _top, reshare: true, expires: T0.AddMinutes(5)), bobFromAlice));  // Alice's had expired

        var carolFromBob = Grant(_bob, _carol, _file, created: T0.AddMinutes(20));
        Assert.False(May(_carol, T0.AddHours(1), aliceFromOwner, bobFromAlice, carolFromBob));
        Assert.True(May(_carol, T0.AddHours(1), aliceFromOwner, Grant(_alice, _bob, _inner, reshare: true, created: T0.AddMinutes(10)), carolFromBob));
    }

    [Fact]
    public void A_cycle_of_grants_without_the_owner_proves_nothing()
    {
        Assert.False(May(_alice, T0.AddHours(1), Grant(_bob, _alice, _top, reshare: true), Grant(_alice, _bob, _top, reshare: true)));
    }
}
