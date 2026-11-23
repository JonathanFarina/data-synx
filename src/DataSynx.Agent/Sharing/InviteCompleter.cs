using DataSynx.Core.Formats;
using DataSynx.Keys;
using DataSynx.Protocol.Sharing.V1;
using DataSynx.Sync.Remote;
using DataSynx.Sync.Sharing;
using DataSynx.Sync.State;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using StateKind = DataSynx.Sync.State.NodeKind;

namespace DataSynx.Agent.Sharing;

/// <summary>
/// The owner's side of an invite (F-6.2, F-6.5, D-54): an invite to an address with no account can't carry a grant, so once
/// its recipient has signed up and confirmed the address the server shows their account on the invite, and this seals the
/// real grant to their keys (pinned on first sight, like anyone shared with) and completes it. The grant gives exactly what
/// the invite promised. A recipient whose pinned keys changed is left until the user accepts the change.
/// </summary>
/// <param name="ownState">The account's own state database (its tree and the pins).</param>
/// <param name="ownGate">Held for every use of <paramref name="ownState"/>.</param>
/// <param name="account">The unlocked account keys.</param>
/// <param name="directory">The server.</param>
/// <param name="pins">This device's pins.</param>
/// <param name="time">The clock.</param>
/// <param name="notice">Tells the user something (a key change holding an invite back).</param>
/// <param name="logger">Structured log.</param>
public sealed partial class InviteCompleter(
    SyncStateDb ownState, Lock ownGate, AccountKeys account, IShareDirectory directory, IdentityPins pins, TimeProvider time, Action<string>? notice = null, ILogger? logger = null)
{
    private readonly ILogger _log = logger ?? NullLogger.Instance;
    private readonly HashSet<Guid> _told = [];
    private DateTimeOffset _last = DateTimeOffset.MinValue;

    /// <summary>Shortest time between checks.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Checks if <see cref="Interval"/> has passed since the last check.</summary>
    public async Task RunDueAsync(CancellationToken cancellationToken)
    {
        if (time.GetUtcNow() - _last >= Interval)
        {
            await CompleteAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Completes every invite whose recipient now has an account. Returns how many were completed.</summary>
    public async Task<int> CompleteAsync(CancellationToken cancellationToken)
    {
        _last = time.GetUtcNow();
        var completed = 0;
        foreach (var share in await directory.OwnedAsync(cancellationToken).ConfigureAwait(false))
        {
            if (share is not { Status: ShareStatus.Invited, RecipientAccountId.Length: 16 } || new Guid(share.GranterAccountId.Span, bigEndian: true) != account.AccountId)
            {
                continue;
            }

            var shareId = new Guid(share.ShareId.Span, bigEndian: true);
            var recipient = new Guid(share.RecipientAccountId.Span, bigEndian: true);
            var check = pins.Check(await directory.IdentityAsync(recipient, cancellationToken).ConfigureAwait(false));
            if (check.Outcome == PinOutcome.Changed)
            {
                if (_told.Add(shareId))
                {
                    notice?.Invoke($"Your invite to {check.Pin.Email} is waiting: their keys have changed since this device last saw them. Compare safety numbers with them, then accept the change.");
                }

                continue;
            }

            if (Grant(share, shareId, check.Pin) is not { } grant)
            {
                continue;
            }

            await directory.CompletePendingAsync(shareId, grant, cancellationToken).ConfigureAwait(false);
            LogCompleted(_log, shareId);
            completed++;
        }

        return completed;
    }

    /// <summary>The grant the invite promised, sealed to the pinned keys; null if the node isn't in this tree any more.</summary>
    private SealedGrant? Grant(Share share, Guid shareId, IdentityPin recipient)
    {
        var nodeId = new Guid(share.NodeId.Span, bigEndian: true);
        RemoteNode? node;
        NodeKey? key;
        using var keyring = new RemoteKeyring(account.RootFolder);
        lock (ownGate)
        {
            node = ownState.GetRemote(nodeId) is { Deleted: false, Kind: StateKind.Folder or StateKind.File } n ? n : null;
            key = node is null ? null : keyring.KeyOf(nodeId, id => ownState.GetRemote(id) is { Deleted: false } r ? r : null);
        }

        if (node is null || key is null)
        {
            return null;
        }

        var now = DateTimeOffset.FromUnixTimeMilliseconds(time.GetUtcNow().ToUnixTimeMilliseconds());
        var grant = new ShareGrant(shareId, nodeId, node.Kind == StateKind.Folder, key.Generation,
            share.Role == Protocol.Sharing.V1.ShareRole.Editor ? Core.Formats.ShareRole.Editor : Core.Formats.ShareRole.Viewer, share.CanReshare,
            account.AccountId, recipient.AccountId, recipient.Fingerprint, now, share.ExpiresUnixSeconds == 0 ? null : DateTimeOffset.FromUnixTimeSeconds(share.ExpiresUnixSeconds));
        var sealedShare = ShareSeal.Create(account.IdentitySigning, key, grant, recipient.AgreementPublicKey, recipient.SigningPublicKey);
        return new SealedGrant
        {
            Grant = ByteString.CopyFrom(sealedShare.Grant),
            Signature = ByteString.CopyFrom(sealedShare.Signature),
            SealedNodeKey = ByteString.CopyFrom(sealedShare.SealedNodeKey),
        };
    }

    [LoggerMessage(EventId = 5110, Level = LogLevel.Information, Message = "Completed invite {ShareId}")]
    private static partial void LogCompleted(ILogger logger, Guid shareId);
}
