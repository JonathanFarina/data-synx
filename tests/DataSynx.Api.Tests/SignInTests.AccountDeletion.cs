using DataSynx.Api.Accounts;
using DataSynx.Core.Crypto;
using DataSynx.Data;
using DataSynx.Data.Admin;
using DataSynx.Maintenance;
using DataSynx.Protocol.Account.V1;
using DataSynx.Protocol.Admin.V1;
using DataSynx.Protocol.Namespace.V1;
using DataSynx.Protocol.Sharing.V1;
using DataSynx.Secrets;
using DataSynx.Storage.Registry;
using DataSynx.Testing;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using DeletionEmails = DataSynx.Mail.AccountDeletionEmails;
using EmailKind = DataSynx.Mail.EmailKind;

namespace DataSynx.Api.Tests;

/// <summary>
/// Account deletion end to end (F-3.9, D-69): asking needs the password and code and signs every device out; shares and
/// links pause; signing in within 7 days offers to keep the account, which puts everything back; after 7 days the
/// account, its shares and every stored object go, and the check finds nothing left.
/// </summary>
public sealed partial class SignInTests
{
    private Task<DeleteAccountResponse> DeleteAsync(Metadata auth, TestAccount a, string? code = null, byte[]? authKey = null) =>
        Client.DeleteAccountAsync(new DeleteAccountRequest { AuthKey = ByteString.CopyFrom(authKey ?? a.Keys.PasswordKeys.AuthKey.Span.ToArray()), TotpCode = code ?? string.Empty }, auth, cancellationToken: Ct).ResponseAsync;

    private async Task<long> Mails(EmailKind kind, string to) =>
        await Count("SELECT count(*) FROM email_outbox WHERE kind = @k AND to_address = @t", ("k", (short)kind), ("t", to));

    private async Task<long> Events(Guid account, AuditEvent e) =>
        await Count("SELECT count(*) FROM audit_log WHERE account_id = @a AND event = @e", ("a", account), ("e", (short)e));

    /// <summary>An owner who shares a folder with a recipient (accepted) and has a link to it.</summary>
    private async Task<(Guid Share, Guid Folder, Guid Mount, Guid Link, byte[] LinkAuth, Metadata RecipientAuth, TestAccount Recipient, Guid RecipientRoot)> SharedAndLinkedAsync(
        TestAccount owner, Metadata ownerAuth, Guid ownerRoot, string recipientEmail)
    {
        var (recipient, recipientAuth, recipientRoot) = await NamespaceUserAsync(recipientEmail);
        var folder = await TestNamespace.AddFolderAsync(_db.DataSource, owner.AccountId, ownerRoot);
        var shareId = Guid.CreateVersion7();
        await ShareAsync(ownerAuth, folder, WithGrant(shareId, GrantFor(owner, recipient, shareId, folder)));
        var (mount, _) = await AcceptAsync(recipientAuth, shareId, recipientRoot);
        var (create, secret, record) = NewLink(folder, true);
        var link = (await Links.CreateLinkAsync(create, ownerAuth, cancellationToken: Ct)).Link;
        return (shareId, folder, mount, FromId(link.LinkId), AuthOf(secret, record), recipientAuth, recipient, recipientRoot);
    }

    private Task<GetSnapshotResponse> ThroughShareAsync(Metadata auth, Guid shareId) =>
        Namespace.GetSnapshotAsync(new GetSnapshotRequest { Scope = new NamespaceScope { ShareId = IdOf(shareId) } }, auth, cancellationToken: Ct).ResponseAsync;

    [Fact]
    public async Task Deleting_needs_the_password_and_code_signs_out_everywhere_pauses_shares_and_links_and_signing_in_can_keep_it()
    {
        var enrolled = await EnrolledAsync("leaving@example.com");
        var owner = enrolled.Account;
        var ownerAuth = Bearer(enrolled.Session.AccessToken);
        var ownerRoot = await TestNamespace.RootAsync(_db.DataSource, owner.AccountId);
        var shared = await SharedAndLinkedAsync(owner, ownerAuth, ownerRoot, "stays@example.com");
        var other = NewDevice();
        var otherSession = await CompleteLoginAsync(owner, other, enrolled.Secret);
        await ThroughShareAsync(shared.RecipientAuth, shared.Share);
        await OpenAsync(shared.Link, shared.LinkAuth);

        // The password and a code, both right; anything else is refused and changes nothing.
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => DeleteAsync(ownerAuth, owner, CodeAt(enrolled.Secret), authKey: new byte[32])));
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => DeleteAsync(ownerAuth, owner)));
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => DeleteAsync(ownerAuth, owner, "000000")));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Client.DeleteAccountAsync(new DeleteAccountRequest(), cancellationToken: Ct).ResponseAsync));
        Assert.Equal(0L, await Count("SELECT count(*) FROM accounts WHERE deletion_requested_at IS NOT NULL"));
        Assert.Equal(0L, await Mails(EmailKind.AccountDeletionRequested, owner.Email));

        var asked = _time.GetUtcNow();
        var deleted = await DeleteAsync(ownerAuth, owner, CodeAt(enrolled.Secret));
        var deletesAt = asked + AccountDeletionPolicy.GracePeriod;
        Assert.Equal(deletesAt.ToUnixTimeSeconds(), deleted.DataDeletedByUnixSeconds);

        // Every device is signed out at once: access tokens stop working, refresh tokens too.
        Assert.Equal(StatusCode.Unauthenticated, await WhoAmIStatus(enrolled.Session.AccessToken));
        Assert.Equal(StatusCode.Unauthenticated, await WhoAmIStatus(otherSession.AccessToken));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => RefreshAsync(otherSession.RefreshToken, other)));
        Assert.Equal(1L, await Events(owner.AccountId, AuditEvent.AccountDeletionRequested));

        // Its share is paused for the recipient (listed with the date), and its link doesn't open.
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => ThroughShareAsync(shared.RecipientAuth, shared.Share)));
        var listed = await OneAsync(shared.RecipientAuth, ShareDirection.Received, shared.Share);
        Assert.Equal((ShareStatus.Active, deletesAt.ToUnixTimeSeconds()), (listed.Status, listed.AccountDeletionUnixSeconds));
        Assert.Equal(StatusCode.NotFound, await Status(() => OpenAsync(shared.Link, shared.LinkAuth)));
        Assert.False(await TrashedAsync(shared.Recipient.AccountId, shared.Mount)); // paused, not ended: nothing is removed

        // The owner is told when; the recipient that it's going (neither email names anything shared).
        Assert.Equal(1L, await Mails(EmailKind.AccountDeletionRequested, owner.Email));
        Assert.Equal(1L, await Mails(EmailKind.SharedWithYouGoing, shared.Recipient.Email));
        var html = await ScalarOf<string>("SELECT html_body FROM email_outbox WHERE kind = @k", ("k", (short)EmailKind.AccountDeletionRequested));
        Assert.Contains("cid:" + DataSynx.Mail.MailBrand.IconContentId, html, StringComparison.Ordinal);

        // Signing in (password, then code) gives no session: when it will be deleted, and a token to keep it.
        _time.Advance(TimeSpan.FromDays(3));
        var challenge = await ChallengeAsync(owner, other);
        var pending = await Complete(challenge, CodeAt(enrolled.Secret));
        Assert.Null(pending.Session);
        Assert.Null(pending.Keys);
        Assert.Equal(deletesAt.ToUnixTimeSeconds(), pending.DeletionScheduledUnixSeconds);
        Assert.StartsWith(SignIn.KeepTokenPrefix, pending.KeepAccountToken, StringComparison.Ordinal);
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Client.KeepAccountAsync(new KeepAccountRequest { KeepAccountToken = SignIn.KeepTokenPrefix + "AAAA" }, cancellationToken: Ct).ResponseAsync));

        // Keeping it cancels the deletion and finishes signing in; the token is single use.
        var kept = await Client.KeepAccountAsync(new KeepAccountRequest { KeepAccountToken = pending.KeepAccountToken }, cancellationToken: Ct);
        Assert.NotNull(kept.Keys);
        Assert.Equal(owner.Email, (await WhoAmI(kept.Session.AccessToken)).Email);
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Client.KeepAccountAsync(new KeepAccountRequest { KeepAccountToken = pending.KeepAccountToken }, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(0L, await Count("SELECT count(*) FROM accounts WHERE deletion_requested_at IS NOT NULL"));
        Assert.Equal(1L, await Events(owner.AccountId, AuditEvent.AccountKept));

        // Everything is back as it was, and both are told (the recipient signs in again: days have passed).
        var recipientAuth = Bearer((await LoginAsync(shared.Recipient, NewDevice())).Session.AccessToken);
        await ThroughShareAsync(recipientAuth, shared.Share);
        Assert.Equal(0L, (await OneAsync(recipientAuth, ShareDirection.Received, shared.Share)).AccountDeletionUnixSeconds);
        await OpenAsync(shared.Link, shared.LinkAuth);
        Assert.Equal(1L, await Mails(EmailKind.AccountKept, owner.Email));
        Assert.Equal(1L, await Mails(EmailKind.SharedWithYouStaying, shared.Recipient.Email));
    }

    /// <summary>Signs in with password and code, as the app does.</summary>
    private async Task<Session> CompleteLoginAsync(TestAccount a, TestDevice d, SecretBytes secret)
    {
        var challenge = await ChallengeAsync(a, d);
        var session = (await Complete(challenge, CodeAt(secret))).Session;
        _time.Advance(TimeSpan.FromSeconds(Totp.StepSeconds)); // that code's step is spent
        return session;
    }

    [Fact]
    public async Task A_paused_share_can_not_be_shared_onward_or_linked_and_support_can_cancel_a_deletion_only_with_a_reason()
    {
        var (owner, ownerAuth, ownerRoot) = await NamespaceUserAsync("going@example.com");
        var (resharer, resharerAuth, resharerRoot) = await NamespaceUserAsync("middle@example.com");
        var (end, _, _) = await NamespaceUserAsync("end@example.com");
        var folder = await TestNamespace.AddFolderAsync(_db.DataSource, owner.AccountId, ownerRoot);
        var shareId = Guid.CreateVersion7();
        await ShareAsync(ownerAuth, folder, WithGrant(shareId, GrantFor(owner, resharer, shareId, folder, reshare: true)));
        await AcceptAsync(resharerAuth, shareId, resharerRoot);
        var asked = _time.GetUtcNow();
        await DeleteAsync(ownerAuth, owner);

        // Through a paused share: no re-share and no link.
        var onward = Guid.CreateVersion7();
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => ShareAsync(resharerAuth, folder, WithGrant(onward, GrantFor(resharer, end, onward, folder)), via: shareId)));
        var (create, _, _) = NewLink(folder, true);
        create.Scope = new NamespaceScope { ShareId = IdOf(shareId) };
        Assert.NotEqual(StatusCode.OK, (await Assert.ThrowsAsync<RpcException>(() => Links.CreateLinkAsync(create, resharerAuth, cancellationToken: Ct).ResponseAsync)).StatusCode);

        // Support sees when it goes, and can cancel it (with a reason) when the user asks; it's recorded.
        var support = await NewAdminAsync(AdminRole.Support);
        var details = await Admin.GetUserAsync(new UserRequest { AccountId = Id(owner.AccountId) }, AdminBearer(support.Session), cancellationToken: Ct);
        Assert.Equal(asked.ToUnixTimeSeconds(), details.DeletionRequestedUnixSeconds);
        Assert.Equal((asked + AccountDeletionPolicy.GracePeriod).ToUnixTimeSeconds(), details.Summary.DeletionUnixSeconds);
        Assert.Equal(1u, details.SharesPaused);
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Admin.CancelUserDeletionAsync(new CancelUserDeletionRequest { AccountId = Id(owner.AccountId), Reason = " " }, AdminBearer(support.Session), cancellationToken: Ct).ResponseAsync));
        await Admin.CancelUserDeletionAsync(new CancelUserDeletionRequest { AccountId = Id(owner.AccountId), Reason = "ticket 4821: can't sign in" }, AdminBearer(support.Session), cancellationToken: Ct);
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => Admin.CancelUserDeletionAsync(new CancelUserDeletionRequest { AccountId = Id(owner.AccountId), Reason = "again" }, AdminBearer(support.Session), cancellationToken: Ct).ResponseAsync));
        Assert.Equal(1L, await AuditCount("users.cancel_deletion"));
        Assert.Equal(1L, await Mails(EmailKind.AccountKept, owner.Email));
        Assert.Equal(0L, (await Admin.GetUserAsync(new UserRequest { AccountId = Id(owner.AccountId) }, AdminBearer(support.Session), cancellationToken: Ct)).Summary.DeletionUnixSeconds);

        // The share works again: the re-share goes through.
        await ShareAsync(resharerAuth, folder, WithGrant(onward, GrantFor(resharer, end, onward, folder)), via: shareId);
    }

    [Fact]
    public async Task After_seven_days_the_account_its_shares_and_every_stored_object_go_and_the_check_finds_nothing_left()
    {
        var store = await AddFileSystemStoreAsync("fs-deleted");
        var (owner, ownerAuth, ownerRoot, builder) = await UploaderAsync("purged@example.com", store);
        await UploadFileAsync(ownerAuth, builder, ownerRoot, [NewChunk(2000), NewChunk(30_000)]);
        var shared = await SharedAndLinkedAsync(owner, ownerAuth, ownerRoot, "keeps-theirs@example.com");
        var (theirs, theirsAuth, theirsRoot) = await NamespaceUserAsync("shares-with-purged@example.com");
        var theirFolder = await TestNamespace.AddFolderAsync(_db.DataSource, theirs.AccountId, theirsRoot);
        var received = Guid.CreateVersion7();
        await ShareAsync(theirsAuth, theirFolder, WithGrant(received, GrantFor(theirs, owner, received, theirFolder)));
        Assert.True(await Count("SELECT count(*) FROM pack_locations WHERE account_id = @a", ("a", owner.AccountId)) > 0);

        // A disaster-recovery export of it (F-4.10), in the store: it goes too.
        var storeDir = await ScalarOf<string>("SELECT settings->>'root' FROM stores WHERE id = @s", ("s", store));
        var exportFile = Path.Combine(storeDir, "objects", "d_exports_", $"d_{owner.AccountId:N}_", "o_20261128-000000-1.dsxe_");
        Directory.CreateDirectory(Path.GetDirectoryName(exportFile)!);
        await File.WriteAllBytesAsync(exportFile, [1, 2, 3, 4], Ct);
        await Exec("INSERT INTO namespace_exports (account_id, export_id, store_id, object_key, seq, schema, rows, size_bytes, created_at) VALUES (@a, @e, @s, @k, 1, 1, 1, 4, now())",
            ("a", owner.AccountId), ("e", Guid.CreateVersion7()), ("s", store), ("k", $"exports/{owner.AccountId:N}/20261128-000000-1.dsxe"));

        await DeleteAsync(ownerAuth, owner);
        var maintenance = new MaintenanceService(_db.DataSource,
            new RegistryMaintenanceStores(_factory.Services.GetRequiredService<StoreRegistry>()), _factory.Services.GetRequiredService<ServerSecretProtector>(),
            new MaintenanceOptions { ScrubBatchSize = 0, ExportBatchSize = 0 },
            new DeletionEmails(_factory.Services.GetRequiredService<IOptions<AppOptions>>().Value.PublicBaseUrl), _time, NullLogger<MaintenanceService>.Instance);

        // Day 6: the reminder, once; nothing is deleted yet.
        _time.Advance(TimeSpan.FromDays(6) + TimeSpan.FromMinutes(1));
        var pass = await maintenance.RunOnceAsync(Ct);
        await maintenance.RunOnceAsync(Ct);
        Assert.Equal((1, 0), (pass.AccountsReminded, pass.AccountsPurged));
        Assert.Equal(1L, await Mails(EmailKind.AccountDeletionReminder, owner.Email));
        Assert.Equal(1L, await Count("SELECT count(*) FROM accounts WHERE id = @a", ("a", owner.AccountId)));

        // Day 7: gone. Its shares end as a revoke ends them (the recipient's mount goes to their trash); what it received
        // goes too; its objects are deleted from the store; the check finds nothing left and the last email goes.
        _time.Advance(TimeSpan.FromDays(1));
        pass = await maintenance.RunOnceAsync(Ct);
        Assert.Equal((1, 1), (pass.AccountsPurged, pass.AccountsConfirmedGone));
        Assert.Equal(0L, await Count("SELECT count(*) FROM accounts WHERE id = @a", ("a", owner.AccountId)));
        Assert.Equal(0L, await Count("SELECT count(*) FROM shares WHERE @a IN (owner_account_id, granter_account_id, recipient_account_id)", ("a", owner.AccountId)));
        Assert.True(await TrashedAsync(shared.Recipient.AccountId, shared.Mount));
        Assert.Equal(0L, await Count("SELECT count(*) FROM object_deletions"));
        Assert.Equal(0L, await Count("SELECT count(*) FROM namespace_exports WHERE account_id = @a", ("a", owner.AccountId)));
        Assert.False(File.Exists(exportFile));
        var storeRoot = await ScalarOf<string>("SELECT settings->>'root' FROM stores WHERE id = @s", ("s", store));
        Assert.DoesNotContain(Directory.EnumerateFiles(storeRoot, "*", SearchOption.AllDirectories), f => f.Contains(owner.AccountId.ToString("N"), StringComparison.Ordinal));
        Assert.Equal(1L, await Count("SELECT count(*) FROM account_deletions WHERE account_id = @a AND verified_at IS NOT NULL AND email IS NULL", ("a", owner.AccountId)));
        Assert.Equal(1L, await Mails(EmailKind.AccountDeleted, owner.Email));
        Assert.Equal(1L, await AuditCount("users.deleted"));
        Assert.True(await Count("SELECT count(*) FROM usage_daily WHERE account_id = @a", ("a", owner.AccountId)) > 0); // billing records stay, by ID only
        Assert.Equal(StatusCode.NotFound, await Status(() => OpenAsync(shared.Link, shared.LinkAuth)));

        // Nothing happens twice, and the address can sign up again as a new account.
        pass = await maintenance.RunOnceAsync(Ct);
        Assert.Equal((0, 0, 0), (pass.AccountsReminded, pass.AccountsPurged, pass.AccountsConfirmedGone));
        Assert.Equal(1L, await Mails(EmailKind.AccountDeleted, owner.Email));
        await RegisterAsync("purged@example.com");
    }

    [Fact]
    public async Task The_check_waits_while_anything_of_the_account_is_left_in_a_store()
    {
        var store = await AddFileSystemStoreAsync("fs-leftover");
        var (owner, ownerAuth, ownerRoot, builder) = await UploaderAsync("leftover@example.com", store);
        await UploadFileAsync(ownerAuth, builder, ownerRoot, [NewChunk(2000), NewChunk(30_000)]);
        Assert.True(await Count("SELECT count(*) FROM pack_locations WHERE account_id = @a", ("a", owner.AccountId)) > 0);
        var root = await ScalarOf<string>("SELECT settings->>'root' FROM stores WHERE id = @s", ("s", store));
        await DeleteAsync(ownerAuth, owner);
        _time.Advance(AccountDeletionPolicy.GracePeriod + TimeSpan.FromMinutes(1));
        var emails = new DeletionEmails(new Uri("https://datasynx.test"));
        var stores = new RegistryMaintenanceStores(_factory.Services.GetRequiredService<StoreRegistry>());
        Assert.Equal(owner.AccountId, await AccountPurger.PurgeNextAsync(_db.DataSource, _time.GetUtcNow(), Ct));

        // Queued but not yet deleted: not gone.
        Assert.Equal(0, await AccountPurger.VerifyAsync(_db.DataSource, stores, emails, _time.GetUtcNow(), 10, NullLogger.Instance, Ct));
        Assert.Contains("queued", await ScalarOf<string>("SELECT last_check_problem FROM account_deletions"), StringComparison.Ordinal);

        // Deleted from the queue's view, but an object of the account still in the store (written by something else): not gone.
        await StorageCollector.DeleteQueuedObjectsAsync(_db.DataSource, stores, 100, NullLogger.Instance, Ct);
        var stray = Path.Combine(root, "objects", "d_packs_", $"d_{owner.AccountId:N}_", "o_stray_"); // FileSystemBlobStore's layout for packs/<account>/stray
        Directory.CreateDirectory(Path.GetDirectoryName(stray)!);
        await File.WriteAllBytesAsync(stray, [1, 2, 3], Ct);
        Assert.Equal(0, await AccountPurger.VerifyAsync(_db.DataSource, stores, emails, _time.GetUtcNow(), 10, NullLogger.Instance, Ct));
        Assert.Contains($"store {store}", await ScalarOf<string>("SELECT last_check_problem FROM account_deletions"), StringComparison.Ordinal);
        Assert.Equal(0L, await Mails(EmailKind.AccountDeleted, owner.Email));

        File.Delete(stray);
        Assert.Equal(1, await AccountPurger.VerifyAsync(_db.DataSource, stores, emails, _time.GetUtcNow(), 10, NullLogger.Instance, Ct));
        Assert.Equal(1L, await Mails(EmailKind.AccountDeleted, owner.Email));
    }
}
