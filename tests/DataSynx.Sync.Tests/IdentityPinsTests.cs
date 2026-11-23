using DataSynx.Core.Formats;
using DataSynx.Protocol.Sharing.V1;
using DataSynx.Sync.Sharing;
using DataSynx.Sync.State;
using Google.Protobuf;
using Microsoft.Data.Sqlite;

namespace DataSynx.Sync.Tests;

/// <summary>Trust on first use for other people's identity keys (F-6.1).</summary>
public sealed class IdentityPinsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dsx-pins-" + Guid.NewGuid().ToString("N"));
    private readonly SyncStateDb _state;
    private readonly IdentityPins _pins;
    private readonly Guid _them = Guid.CreateVersion7();

    public IdentityPinsTests()
    {
        Directory.CreateDirectory(_dir);
        _state = SyncStateDb.Open(Path.Combine(_dir, "state.db"), Guid.CreateVersion7());
        _pins = new IdentityPins(_state, new Lock());
    }

    public void Dispose()
    {
        _state.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    private GetPublicIdentityResponse Published(byte seed, string email = "them@example.com", bool lie = false)
    {
        var x = Enumerable.Repeat(seed, 32).ToArray();
        var ed = Enumerable.Repeat((byte)(seed + 1), 32).ToArray();
        var fp = ShareGrant.IdentityFingerprint(x, ed);
        if (lie)
        {
            fp[0] ^= 1;
        }

        return new GetPublicIdentityResponse
        {
            Email = email,
            Identity = new PublicIdentity
            {
                AccountId = ByteString.CopyFrom(_them.ToByteArray(bigEndian: true)), X25519Public = ByteString.CopyFrom(x),
                Ed25519Public = ByteString.CopyFrom(ed), Fingerprint = ByteString.CopyFrom(fp),
            },
        };
    }

    [Fact]
    public void Keys_are_pinned_on_first_use_and_a_change_is_reported_not_used()
    {
        var first = _pins.Check(Published(1));
        Assert.Equal(PinOutcome.New, first.Outcome);
        Assert.Equal(PinOutcome.Same, _pins.Check(Published(1)).Outcome);

        var changed = _pins.Check(Published(7));
        Assert.Equal(PinOutcome.Changed, changed.Outcome);
        Assert.Equal(first.Pin.Fingerprint, changed.Pin.Fingerprint);        // still the old keys
        Assert.Equal(first.Pin.Fingerprint, _pins.Get(_them)!.Fingerprint);  // nothing replaced them
        Assert.Equal(PinOutcome.Changed, _pins.Check(Published(7)).Outcome); // and it keeps saying so

        _pins.AcceptChange(changed);
        Assert.Equal(PinOutcome.Same, _pins.Check(Published(7)).Outcome);
        Assert.Throws<InvalidOperationException>(() => _pins.AcceptChange(_pins.Check(Published(7))));
    }

    [Fact]
    public void Verification_and_address_changes_are_kept_and_a_lying_fingerprint_is_refused()
    {
        _pins.Check(Published(1));
        Assert.False(_pins.Get(_them)!.Verified);
        _pins.MarkVerified(_them);
        Assert.True(_pins.Get(_them)!.Verified);

        Assert.Equal(PinOutcome.Same, _pins.Check(Published(1, "new@example.com")).Outcome);
        Assert.Equal(("new@example.com", true), (_pins.Get(_them)!.Email, _pins.Get(_them)!.Verified));

        _pins.AcceptChange(_pins.Check(Published(9)));
        Assert.False(_pins.Get(_them)!.Verified); // new keys: compare again

        Assert.Throws<InvalidDataException>(() => _pins.Check(Published(3, lie: true)));
        Assert.Throws<InvalidOperationException>(() => _pins.MarkVerified(Guid.CreateVersion7()));

        var me = Guid.CreateVersion7();
        var myFp = ShareGrant.IdentityFingerprint(new byte[32], new byte[32]);
        Assert.Equal(SafetyNumber.Compute(me, myFp, _them, _pins.Get(_them)!.Fingerprint), IdentityPins.SafetyNumberWith(me, myFp, _pins.Get(_them)!));
    }
}
