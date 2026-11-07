using DataSynx.Api.Accounts;
using DataSynx.Core.Accounts;
using DataSynx.Core.Crypto;
using DataSynx.Keys;
using DataSynx.Protocol.Account.V1;
using DataSynx.Testing;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Testing;
using ApprovalState = DataSynx.Protocol.Account.V1.ApprovalState;

namespace DataSynx.Api.Tests;

/// <summary>Device management and password-less approval (F-3.6).</summary>
public sealed partial class SignInTests
{
    private DeviceService.DeviceServiceClient Devices => new(_channel);

    private async Task<RequestDeviceApprovalResponse> AskApprovalAsync(string email, TestDevice d)
    {
        var device = LoginRequest(new TestAccount(email, Guid.Empty, null!), d, authKey: new byte[32]).Device;
        device.EncName = ByteString.Empty; // a device without the AMK can't seal a name
        return await Devices.RequestDeviceApprovalAsync(new RequestDeviceApprovalRequest { Email = email, Device = device }, cancellationToken: Ct);
    }

    private GetDeviceApprovalRequest PollRequest(RequestDeviceApprovalResponse r, TestDevice d, Ed25519KeyPair? signer = null) => new()
    {
        RequestId = r.RequestId,
        PollToken = r.PollToken,
        ProofUnixSeconds = Now,
        ProofSignature = ByteString.CopyFrom(DeviceProof.SignApprovalPoll(signer ?? d.Keys.Signing, r.PollToken, d.Id, Now)),
    };

    private async Task<GetDeviceApprovalResponse> PollAsync(RequestDeviceApprovalResponse r, TestDevice d) =>
        await Devices.GetDeviceApprovalAsync(PollRequest(r, d), cancellationToken: Ct);

    private async Task<IReadOnlyList<Protocol.Account.V1.PendingApproval>> PendingAsync(string accessToken) =>
        (await Devices.ListPendingApprovalsAsync(new ListPendingApprovalsRequest(), Bearer(accessToken), cancellationToken: Ct)).Requests;

    private async Task<IReadOnlyList<Device>> ListDevicesAsync(string accessToken) =>
        (await Devices.ListDevicesAsync(new ListDevicesRequest(), Bearer(accessToken), cancellationToken: Ct)).Devices;

    // ---- List, rename, revoke ----

    [Fact]
    public async Task Devices_can_be_listed_renamed_and_revoked_with_immediate_effect()
    {
        var a = await RegisterAsync("devices@example.com");
        var laptop = NewDevice();
        var phone = NewDevice();
        var onLaptop = (await LoginAsync(a, laptop)).Session;
        var onPhone = (await LoginAsync(a, phone)).Session;

        var list = await ListDevicesAsync(onLaptop.AccessToken);
        Assert.Equal(2, list.Count);
        Assert.True(list.Single(d => d.DeviceId == Id(laptop.Id)).Current);
        Assert.False(list.Single(d => d.DeviceId == Id(phone.Id)).Current);
        Assert.Equal(phone.Keys.Signing.PublicKey, list.Single(d => d.DeviceId == Id(phone.Id)).Ed25519Public.ToByteArray());

        var newName = SecureRandom.GetBytes(48);
        await Devices.RenameDeviceAsync(new RenameDeviceRequest { DeviceId = Id(phone.Id), EncName = ByteString.CopyFrom(newName) }, Bearer(onLaptop.AccessToken), cancellationToken: Ct);
        Assert.Equal(newName, (await ListDevicesAsync(onLaptop.AccessToken)).Single(d => d.DeviceId == Id(phone.Id)).EncName.ToByteArray());

        await Devices.RevokeDeviceAsync(new RevokeDeviceRequest { DeviceId = Id(phone.Id) }, Bearer(onLaptop.AccessToken), cancellationToken: Ct);
        Assert.Equal(StatusCode.Unauthenticated, await WhoAmIStatus(onPhone.AccessToken)); // at once, not when the token expires
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => RefreshAsync(onPhone.RefreshToken, phone)));
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => LoginAsync(a, phone)));
        Assert.Equal(0L, await Count("SELECT count(*) FROM sessions WHERE device_id = @d AND revoked_at IS NULL", ("d", phone.Id))); // ended, not just blocked
        Assert.NotEqual(0, (await ListDevicesAsync(onLaptop.AccessToken)).Single(d => d.DeviceId == Id(phone.Id)).RevokedUnixSeconds);
        Assert.NotNull(await WhoAmI(onLaptop.AccessToken));

        Assert.Equal(StatusCode.NotFound, await Status(() => Devices.RenameDeviceAsync(new RenameDeviceRequest { DeviceId = Id(phone.Id), EncName = ByteString.CopyFrom(newName) }, Bearer(onLaptop.AccessToken), cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.NotFound, await Status(() => Devices.RevokeDeviceAsync(new RevokeDeviceRequest { DeviceId = Id(phone.Id) }, Bearer(onLaptop.AccessToken), cancellationToken: Ct).ResponseAsync));
        Assert.Equal(1L, await Count("SELECT count(*) FROM audit_log WHERE account_id = @a AND event = 15", ("a", a.AccountId)));
        Assert.Equal(1L, await Count("SELECT count(*) FROM audit_log WHERE account_id = @a AND event = 18", ("a", a.AccountId)));
    }

    [Fact]
    public async Task One_account_cannot_see_or_touch_another_accounts_devices()
    {
        var alice = await RegisterAsync("alice-dev@example.com");
        var bob = await RegisterAsync("bob-dev@example.com");
        var bobDevice = NewDevice();
        var aliceSession = (await LoginAsync(alice, NewDevice())).Session;
        _ = await LoginAsync(bob, bobDevice);
        var request = await AskApprovalAsync(bob.Email, NewDevice());

        Assert.DoesNotContain(await ListDevicesAsync(aliceSession.AccessToken), d => d.DeviceId == Id(bobDevice.Id));
        Assert.Empty(await PendingAsync(aliceSession.AccessToken));
        Assert.Equal(StatusCode.NotFound, await Status(() => Devices.RevokeDeviceAsync(new RevokeDeviceRequest { DeviceId = Id(bobDevice.Id) }, Bearer(aliceSession.AccessToken), cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.NotFound, await Status(() => Devices.RenameDeviceAsync(new RenameDeviceRequest { DeviceId = Id(bobDevice.Id), EncName = ByteString.CopyFrom([1]) }, Bearer(aliceSession.AccessToken), cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.NotFound, await Status(() => Devices.ApproveDeviceAsync(new ApproveDeviceRequest { RequestId = request.RequestId, SealedAmk = ByteString.CopyFrom(alice.Keys.Keys.ApproveDevice(new byte[32].Select((_, i) => (byte)(i + 1)).ToArray())), EncName = ByteString.CopyFrom([1]) }, Bearer(aliceSession.AccessToken), cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.NotFound, await Status(() => Devices.DenyDeviceAsync(new DenyDeviceRequest { RequestId = request.RequestId }, Bearer(aliceSession.AccessToken), cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Devices.ListDevicesAsync(new ListDevicesRequest(), cancellationToken: Ct).ResponseAsync));
    }

    // ---- Approval ----

    [Fact]
    public async Task A_signed_in_device_approves_a_new_one_which_then_opens_everything_without_the_password()
    {
        var bob = await RegisterAsync("bob-approve@example.com");
        var alice = await RegisterAsync("alice-approve@example.com");
        var prior = CreatePriorData(bob, alice);
        var laptop = NewDevice();
        var onLaptop = (await LoginAsync(bob, laptop)).Session;

        // 1. The new device asks, and shows its phrase.
        var desktop = NewDevice();
        var request = await AskApprovalAsync(bob.Email, desktop);
        Assert.Equal(ApprovalState.Pending, (await PollAsync(request, desktop)).State);

        // 2. The laptop sees the request and computes the phrase from the keys the server relayed: it must match.
        var pending = Assert.Single(await PendingAsync(onLaptop.AccessToken));
        Assert.Equal(desktop.Keys.ComparisonPhrase(), DeviceKeys.ComparisonPhrase(pending.X25519Public.Span, pending.Ed25519Public.Span));
        var sealedAmk = bob.Keys.Keys.ApproveDevice(pending.X25519Public.Span);
        var name = SecureRandom.GetBytes(40);
        await Devices.ApproveDeviceAsync(new ApproveDeviceRequest { RequestId = pending.RequestId, SealedAmk = ByteString.CopyFrom(sealedAmk), EncName = ByteString.CopyFrom(name) }, Bearer(onLaptop.AccessToken), cancellationToken: Ct);

        // 3. The new device collects: a session, the wrapped material and the sealed AMK; it unlocks and reads old data.
        var collected = await PollAsync(request, desktop);
        Assert.Equal(ApprovalState.Approved, collected.State);
        Assert.Equal(desktop.Id, new Guid((await WhoAmI(collected.Login.Session.AccessToken)).DeviceId.ToByteArray(), bigEndian: true));
        var amk = desktop.Keys.OpenApproval(bob.AccountId, collected.SealedAmk.Span);
        using (var unlocked = AccountKeys.UnlockWithAmk(ToMaterial(collected.Login.Keys, []), amk))
        {
            AssertStillReadable(unlocked, prior);
        }

        Assert.NotNull(await RefreshAsync(collected.Login.Session.RefreshToken, desktop)); // a normal device-bound session

        // Collected once; the seal is gone from the server; the device is registered, named and attributed.
        Assert.Equal(ApprovalState.Expired, (await PollAsync(request, desktop)).State);
        Assert.Equal(0L, await Count("SELECT count(*) FROM device_approvals WHERE sealed_amk IS NOT NULL"));
        Assert.Equal(1L, await Count("SELECT count(*) FROM devices WHERE id = @d AND approved_by_device = @by AND enc_name = @n AND approved_at IS NOT NULL",
            ("d", desktop.Id), ("by", laptop.Id), ("n", name)));
        Assert.Empty(await PendingAsync(onLaptop.AccessToken));
        Assert.Equal(1L, await Count("SELECT count(*) FROM audit_log WHERE account_id = @a AND event = 16 AND device_id = @by", ("a", bob.AccountId), ("by", laptop.Id)));
    }

    [Fact]
    public async Task A_key_swapped_by_the_server_shows_a_different_phrase()
    {
        // The new device's own phrase vs. the phrase the approver would compute if a server relayed a substituted key.
        var genuine = NewDevice();
        var substitute = NewDevice();
        Assert.NotEqual(genuine.Keys.ComparisonPhrase(), DeviceKeys.ComparisonPhrase(substitute.Keys.Agreement.PublicKey, genuine.Keys.Signing.PublicKey));
        Assert.NotEqual(genuine.Keys.ComparisonPhrase(), DeviceKeys.ComparisonPhrase(genuine.Keys.Agreement.PublicKey, substitute.Keys.Signing.PublicKey));

        // And an AMK sealed to the substitute can't be opened by the genuine device (nor vice versa).
        var a = await RegisterAsync("swap@example.com");
        var sealedToSubstitute = a.Keys.Keys.ApproveDevice(substitute.Keys.Agreement.PublicKey);
        Assert.ThrowsAny<Exception>(() => genuine.Keys.OpenApproval(a.AccountId, sealedToSubstitute));
    }

    [Fact]
    public async Task Denied_expired_and_revoked_requests_never_yield_a_session()
    {
        var a = await RegisterAsync("deny@example.com");
        var session = (await LoginAsync(a, NewDevice())).Session;
        Task Approve(RequestDeviceApprovalResponse r, TestDevice d) => Devices.ApproveDeviceAsync(new ApproveDeviceRequest
        {
            RequestId = r.RequestId,
            SealedAmk = ByteString.CopyFrom(a.Keys.Keys.ApproveDevice(d.Keys.Agreement.PublicKey)),
            EncName = ByteString.CopyFrom([1, 2, 3]),
        }, Bearer(session.AccessToken), cancellationToken: Ct).ResponseAsync;

        var denied = NewDevice();
        var r1 = await AskApprovalAsync(a.Email, denied);
        await Devices.DenyDeviceAsync(new DenyDeviceRequest { RequestId = r1.RequestId }, Bearer(session.AccessToken), cancellationToken: Ct);
        Assert.Equal(ApprovalState.Denied, (await PollAsync(r1, denied)).State);
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => Approve(r1, denied)));

        var revoked = NewDevice();
        var r2 = await AskApprovalAsync(a.Email, revoked);
        await Approve(r2, revoked);
        await Devices.RevokeDeviceAsync(new RevokeDeviceRequest { DeviceId = Id(revoked.Id) }, Bearer(session.AccessToken), cancellationToken: Ct);
        var poll = await PollAsync(r2, revoked);
        Assert.Equal(ApprovalState.Denied, poll.State); // approved, then revoked before collecting
        Assert.True(poll.SealedAmk.IsEmpty);

        var slow = NewDevice();
        var r3 = await AskApprovalAsync(a.Email, slow);
        _time.Advance(DeviceManagement.ApprovalLifetime + TimeSpan.FromSeconds(1));
        Assert.Empty(await PendingAsync((await LoginAsync(a, NewDevice())).Session.AccessToken));
        Assert.Equal(ApprovalState.Expired, (await PollAsync(r3, slow)).State);
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => Approve(r3, slow)));
        Assert.Equal(0L, await Count("SELECT count(*) FROM device_approvals WHERE sealed_amk IS NOT NULL"));
    }

    [Fact]
    public async Task Only_the_requesting_device_can_collect_its_approval()
    {
        var a = await RegisterAsync("collect@example.com");
        var session = (await LoginAsync(a, NewDevice())).Session;
        var device = NewDevice();
        var thief = NewDevice();
        var request = await AskApprovalAsync(a.Email, device);
        await Devices.ApproveDeviceAsync(new ApproveDeviceRequest
        {
            RequestId = request.RequestId,
            SealedAmk = ByteString.CopyFrom(a.Keys.Keys.ApproveDevice(device.Keys.Agreement.PublicKey)),
            EncName = ByteString.CopyFrom([9]),
        }, Bearer(session.AccessToken), cancellationToken: Ct);

        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Devices.GetDeviceApprovalAsync(PollRequest(request, device, signer: thief.Keys.Signing), cancellationToken: Ct).ResponseAsync));
        var wrongToken = PollRequest(request, device);
        wrongToken.PollToken = DeviceManagement.PollTokenPrefix + Base64Url.Encode(SecureRandom.GetBytes(32));
        Assert.Equal(StatusCode.NotFound, await Status(() => Devices.GetDeviceApprovalAsync(wrongToken, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(ApprovalState.Approved, (await PollAsync(request, device)).State); // still collectable by the real device
    }

    [Fact]
    public async Task Approval_requests_do_not_reveal_whether_an_account_exists()
    {
        var a = await RegisterAsync("busy@example.com");
        var session = (await LoginAsync(a, NewDevice())).Session;

        // Unknown address: accepted, pending, then expired, exactly like a real request nobody approves.
        var ghost = NewDevice();
        var decoy = await AskApprovalAsync("ghost-device@example.com", ghost);
        Assert.StartsWith(DeviceManagement.PollTokenPrefix, decoy.PollToken, StringComparison.Ordinal);
        Assert.Equal(ApprovalState.Pending, (await PollAsync(decoy, ghost)).State);

        // A real account accepts a few open requests; beyond that, requests behave like decoys (never shown).
        var real = new List<(RequestDeviceApprovalResponse, TestDevice)>();
        for (var i = 0; i < DeviceManagement.MaxPendingPerAccount + 2; i++)
        {
            var d = NewDevice();
            real.Add((await AskApprovalAsync(a.Email, d), d));
        }

        Assert.Equal(DeviceManagement.MaxPendingPerAccount, (await PendingAsync(session.AccessToken)).Count);
        var (overflow, overflowDevice) = real[^1];
        Assert.Equal(ApprovalState.Pending, (await PollAsync(overflow, overflowDevice)).State);
        Assert.InRange(decoy.ExpiresUnixSeconds - overflow.ExpiresUnixSeconds, -2, 2); // same lifetime as any request

        _time.Advance(DeviceManagement.ApprovalLifetime + TimeSpan.FromSeconds(1));
        Assert.Equal(ApprovalState.Expired, (await PollAsync(decoy, ghost)).State);
        Assert.Equal(ApprovalState.Expired, (await PollAsync(overflow, overflowDevice)).State);
    }

    [Fact]
    public async Task A_request_needs_a_fresh_device_id_and_a_valid_device_proof()
    {
        var a = await RegisterAsync("devproof@example.com");
        var existing = NewDevice();
        _ = await LoginAsync(a, existing);
        Assert.Equal(StatusCode.AlreadyExists, await Status(() => AskApprovalAsync(a.Email, existing)));
        var pending = NewDevice();
        _ = await AskApprovalAsync(a.Email, pending);
        Assert.Equal(StatusCode.AlreadyExists, await Status(() => AskApprovalAsync(a.Email, pending)));

        var device = LoginRequest(a, NewDevice()).Device;
        device.ProofSignature = ByteString.CopyFrom(new byte[64]);
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Devices.RequestDeviceApprovalAsync(new RequestDeviceApprovalRequest { Email = a.Email, Device = device }, cancellationToken: Ct).ResponseAsync));
        var late = LoginRequest(a, NewDevice(), proofTime: Now - 900).Device;
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Devices.RequestDeviceApprovalAsync(new RequestDeviceApprovalRequest { Email = a.Email, Device = late }, cancellationToken: Ct).ResponseAsync));
    }

    [Fact]
    public async Task Device_approval_leaves_nothing_secret_in_the_logs()
    {
        var a = await RegisterAsync("devquiet@example.com");
        var session = (await LoginAsync(a, NewDevice())).Session;
        var device = NewDevice();
        var request = await AskApprovalAsync(a.Email, device);
        var sealedAmk = a.Keys.Keys.ApproveDevice(device.Keys.Agreement.PublicKey);
        await Devices.ApproveDeviceAsync(new ApproveDeviceRequest { RequestId = request.RequestId, SealedAmk = ByteString.CopyFrom(sealedAmk), EncName = ByteString.CopyFrom([7]) }, Bearer(session.AccessToken), cancellationToken: Ct);
        var collected = await PollAsync(request, device);

        var records = _factory.Services.GetFakeLogCollector().GetSnapshot();
        Assert.Contains(records, r => r.Category == "Microsoft.AspNetCore.Hosting.Diagnostics");
        LogLeakDetector.AssertNoLeaks(records,
        [
            request.PollToken, request.PollToken[DeviceManagement.PollTokenPrefix.Length..], Convert.ToBase64String(sealedAmk), Convert.ToHexString(sealedAmk),
            collected.Login.Session.AccessToken, collected.Login.Session.RefreshToken, "devquiet@example.com",
        ]);
    }
}
