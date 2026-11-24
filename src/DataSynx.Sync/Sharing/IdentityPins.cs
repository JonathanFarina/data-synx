using DataSynx.Core.Formats;
using DataSynx.Protocol.Sharing.V1;
using DataSynx.Sync.State;

namespace DataSynx.Sync.Sharing;

/// <summary>What pinning found for someone's identity keys.</summary>
public enum PinOutcome
{
    /// <summary>First seen: pinned now.</summary>
    New = 1,

    /// <summary>The keys this device pinned before.</summary>
    Same = 2,

    /// <summary>
    /// Different from the pinned keys: they recovered their account, or the server is lying. Nothing is shared with the new
    /// keys until the user accepts the change (ideally after comparing safety numbers again).
    /// </summary>
    Changed = 3,
}

/// <summary>The result of checking someone's published keys against the pins.</summary>
/// <param name="Outcome">New, same or changed.</param>
/// <param name="Pin">What's pinned now (for <see cref="PinOutcome.Changed"/>, still the old keys).</param>
/// <param name="Published">The keys the directory returned (checked against their fingerprint).</param>
public sealed record PinCheck(PinOutcome Outcome, IdentityPin Pin, IdentityPin Published);

/// <summary>
/// Trust on first use for other people's identity keys (encryption.md §6.1, F-6.1): the first keys seen for an account
/// are pinned in the state database; later lookups must match, and a change is reported instead of used. A fingerprint
/// from the server is never trusted: it's recomputed from the keys. Safety numbers let two people confirm the pins out of
/// band, which marks a pin verified.
/// </summary>
public sealed class IdentityPins(SyncStateDb state, Lock stateGate, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Checks (and on first use pins) the identity the key directory returned for someone.</summary>
    /// <exception cref="InvalidDataException">The response is malformed, or its fingerprint doesn't match its keys.</exception>
    public PinCheck Check(GetPublicIdentityResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        var published = Parse(response.Identity, response.Email);
        lock (stateGate)
        {
            if (state.GetPin(published.AccountId) is not { } pinned)
            {
                using var tx = state.Begin();
                tx.Pin(published);
                tx.Commit();
                return new PinCheck(PinOutcome.New, published, published);
            }

            var same = pinned.Fingerprint.AsSpan().SequenceEqual(published.Fingerprint);
            if (same && pinned.Email != published.Email)
            {
                using var tx = state.Begin();
                tx.Pin(pinned with { Email = published.Email }); // a changed address: same keys, same person
                tx.Commit();
                pinned = pinned with { Email = published.Email };
            }

            return new PinCheck(same ? PinOutcome.Same : PinOutcome.Changed, pinned, published);
        }
    }

    /// <summary>The user accepts a key change: the new keys replace the pin (not verified until compared again).</summary>
    public void AcceptChange(PinCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        if (check.Outcome != PinOutcome.Changed)
        {
            throw new InvalidOperationException("There's no key change to accept.");
        }

        lock (stateGate)
        {
            using var tx = state.Begin();
            tx.Pin(check.Published);
            tx.Commit();
        }
    }

    /// <summary>The user compared safety numbers with this person and they matched.</summary>
    public void MarkVerified(Guid accountId)
    {
        lock (stateGate)
        {
            var pin = state.GetPin(accountId) ?? throw new InvalidOperationException("Nothing is pinned for that account.");
            using var tx = state.Begin();
            tx.Pin(pin with { Verified = true });
            tx.Commit();
        }
    }

    /// <summary>The pin for an account, if any.</summary>
    public IdentityPin? Get(Guid accountId)
    {
        lock (stateGate)
        {
            return state.GetPin(accountId);
        }
    }

    /// <summary>Everyone pinned, by email.</summary>
    public IReadOnlyList<IdentityPin> All()
    {
        lock (stateGate)
        {
            return state.AllPins();
        }
    }

    /// <summary>The safety number between this account and a pinned one.</summary>
    public static string SafetyNumberWith(Guid ownAccount, ReadOnlySpan<byte> ownFingerprint, IdentityPin other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return SafetyNumber.Compute(ownAccount, ownFingerprint, other.AccountId, other.Fingerprint);
    }

    private IdentityPin Parse(PublicIdentity? identity, string email)
    {
        if (identity is null || identity.AccountId.Length != 16 || identity.X25519Public.Length != 32 || identity.Ed25519Public.Length != 32)
        {
            throw new InvalidDataException("The key directory returned a malformed identity.");
        }

        var x = identity.X25519Public.ToByteArray();
        var ed = identity.Ed25519Public.ToByteArray();
        if (!ShareGrant.IdentityFingerprint(x, ed).AsSpan().SequenceEqual(identity.Fingerprint.Span))
        {
            throw new InvalidDataException("The key directory's fingerprint doesn't match the keys it returned.");
        }

        return new IdentityPin(new Guid(identity.AccountId.Span, bigEndian: true), x, ed, email, _time.GetUtcNow(), false);
    }
}
