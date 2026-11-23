using DataSynx.Core.Formats;
using DataSynx.Protocol.Sharing.V1;
using Google.Protobuf;
using Grpc.Core;

namespace DataSynx.Api.Tests;

/// <summary>KeyDirectoryService (F-6.1): public identity keys by address or account, and their history.</summary>
public sealed partial class SignInTests
{
    private KeyDirectoryService.KeyDirectoryServiceClient KeyDirectory => new(_channel);

    [Fact]
    public async Task The_key_directory_returns_identity_keys_and_their_fingerprint_by_address_or_account()
    {
        var (me, auth, _) = await NamespaceUserAsync("asker@example.com");
        var (them, _, _) = await NamespaceUserAsync("Them@Example.com");
        var byEmail = await KeyDirectory.GetPublicIdentityAsync(new GetPublicIdentityRequest { Email = "  THEM@example.COM " }, auth, cancellationToken: Ct);
        Assert.Equal("them@example.com", byEmail.Email);
        var id = byEmail.Identity;
        Assert.Equal(them.AccountId, new Guid(id.AccountId.Span, bigEndian: true));
        Assert.Equal(them.Keys.Material.IdentityAgreementPublicKey, id.X25519Public.ToByteArray());
        Assert.Equal(them.Keys.Material.IdentitySigningPublicKey, id.Ed25519Public.ToByteArray());
        Assert.Equal(ShareGrant.IdentityFingerprint(id.X25519Public.Span, id.Ed25519Public.Span), id.Fingerprint.ToByteArray());

        var byId = await KeyDirectory.GetPublicIdentityAsync(new GetPublicIdentityRequest { AccountId = id.AccountId }, auth, cancellationToken: Ct);
        Assert.Equal(id, byId.Identity);

        Assert.Equal(StatusCode.NotFound, await Status(() => KeyDirectory.GetPublicIdentityAsync(new GetPublicIdentityRequest { Email = "nobody@example.com" }, auth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => KeyDirectory.GetPublicIdentityAsync(new GetPublicIdentityRequest(), auth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => KeyDirectory.GetPublicIdentityAsync(new GetPublicIdentityRequest { AccountId = ByteString.CopyFrom(new byte[3]) }, auth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => KeyDirectory.GetPublicIdentityAsync(new GetPublicIdentityRequest { Email = "them@example.com" }, cancellationToken: Ct).ResponseAsync));

        // History: every key the account has had, oldest first (here an older pair is added directly).
        await Exec("UPDATE identity_key_history SET valid_from = now() - interval '1 day' WHERE account_id = @a", ("a", them.AccountId));
        await Exec("INSERT INTO identity_key_history (account_id, x25519_pub, ed25519_pub, valid_from, valid_to) VALUES (@a, @x, @e, now() - interval '30 days', now() - interval '1 day')",
            ("a", them.AccountId), ("x", new byte[32]), ("e", new byte[32]));
        var history = await KeyDirectory.GetIdentityHistoryAsync(new GetIdentityHistoryRequest { AccountId = id.AccountId }, auth, cancellationToken: Ct);
        Assert.Equal(2, history.Identities.Count);
        Assert.Equal(new byte[32], history.Identities[0].X25519Public.ToByteArray());
        Assert.Equal(id.X25519Public, history.Identities[1].X25519Public);
        Assert.Equal(StatusCode.NotFound, await Status(() => KeyDirectory.GetIdentityHistoryAsync(new GetIdentityHistoryRequest { AccountId = ByteString.CopyFrom(Guid.CreateVersion7().ToByteArray(bigEndian: true)) }, auth, cancellationToken: Ct).ResponseAsync));

        // An account being deleted isn't offered.
        await Exec("UPDATE accounts SET deletion_requested_at = now() WHERE id = @a", ("a", them.AccountId));
        Assert.Equal(StatusCode.NotFound, await Status(() => KeyDirectory.GetPublicIdentityAsync(new GetPublicIdentityRequest { Email = "them@example.com" }, auth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.NotFound, await Status(() => KeyDirectory.GetIdentityHistoryAsync(new GetIdentityHistoryRequest { AccountId = id.AccountId }, auth, cancellationToken: Ct).ResponseAsync));
        _ = me;
    }
}
