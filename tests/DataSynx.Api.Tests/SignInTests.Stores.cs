using System.Text.Json.Nodes;
using DataSynx.Core.Crypto;
using DataSynx.Data.Admin;
using DataSynx.Protocol.Admin.V1;
using DataSynx.Storage.Registry;
using DataSynx.Testing;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Testing;
using Empty = DataSynx.Protocol.Admin.V1.Empty;
using ProtoProvider = DataSynx.Protocol.Admin.V1.StoreProvider;

namespace DataSynx.Api.Tests;

/// <summary>Stores and storage profiles through the admin API (F-2.7).</summary>
public sealed partial class SignInTests
{
    private string NewStoreDirectory()
    {
        var d = Path.Combine(Path.GetTempPath(), "dsx-api-store-" + Guid.NewGuid().ToString("N"));
        _cleanupDirectories.Add(d);
        return d;
    }

    private AddStoreRequest FileSystemStore(string id, string signingKey, string? root = null) => new()
    {
        Id = id,
        Provider = ProtoProvider.FileSystem,
        DisplayName = "Local " + id,
        SettingsJson = new JsonObject { ["root"] = root ?? NewStoreDirectory(), ["public_base_url"] = "http://127.0.0.1:9/" }.ToJsonString(),
        CredentialsJson = new JsonObject { ["signing_key"] = signingKey }.ToJsonString(),
    };

    [Fact]
    public async Task Operators_add_probe_and_assign_stores_and_secrets_never_come_back()
    {
        var op = await NewAdminAsync(AdminRole.Operator);
        var auth = AdminBearer(op.Session);
        var key = Convert.ToBase64String(SecureRandom.GetBytes(32));

        var added = await Admin.AddStoreAsync(FileSystemStore("fs-main", key), auth, cancellationToken: Ct);
        Assert.True(added.Saved);
        Assert.True(added.Probe.Ok);
        Assert.Equal(["write", "head", "read", "list", "tickets", "delete"], added.Probe.Steps.Select(s => s.Name));

        var listed = Assert.Single((await Admin.ListStoresAsync(new Empty(), auth, cancellationToken: Ct)).Stores);
        Assert.Equal(("fs-main", ProtoProvider.FileSystem, "Local fs-main", 1u, false, true, ""), (listed.Id, listed.Provider, listed.DisplayName, listed.Version, listed.Disabled, listed.LastProbeOk, listed.LoadError));
        Assert.Equal(["signing_key"], listed.CredentialKeys);
        Assert.DoesNotContain(key, listed.ToString(), StringComparison.Ordinal);
        Assert.True((await Admin.ProbeStoreAsync(new StoreRequest { Id = "fs-main" }, auth, cancellationToken: Ct)).Ok);

        // A failing definition: saved = false, with the steps; nothing is stored.
        var file = Path.Combine(NewStoreDirectory(), "f");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, "x", Ct);
        var failed = await Admin.AddStoreAsync(FileSystemStore("fs-broken", key, file), auth, cancellationToken: Ct);
        Assert.False(failed.Saved);
        Assert.False(failed.Probe.Ok);
        Assert.Equal("open", failed.Probe.Steps.Single().Name);
        Assert.Single((await Admin.ListStoresAsync(new Empty(), auth, cancellationToken: Ct)).Stores);

        // Invalid input is InvalidArgument, and the error never quotes what was sent.
        var badJson = await Assert.ThrowsAsync<RpcException>(() => Admin.AddStoreAsync(new AddStoreRequest { Id = "fs-x", Provider = ProtoProvider.FileSystem, DisplayName = "X", SettingsJson = "{\"root\": \"" + key, CredentialsJson = "{}" }, auth, cancellationToken: Ct).ResponseAsync);
        Assert.Equal(StatusCode.InvalidArgument, badJson.StatusCode);
        Assert.DoesNotContain(key, badJson.Status.Detail, StringComparison.Ordinal);
        var secretInSettings = await Assert.ThrowsAsync<RpcException>(() => Admin.AddStoreAsync(new AddStoreRequest { Id = "fs-x", Provider = ProtoProvider.FileSystem, DisplayName = "X", SettingsJson = new JsonObject { ["root"] = "/tmp/x", ["public_base_url"] = "http://127.0.0.1:9/", ["signing_key"] = key }.ToJsonString() }, auth, cancellationToken: Ct).ResponseAsync);
        Assert.Equal(StatusCode.InvalidArgument, secretInSettings.StatusCode);
        Assert.DoesNotContain(key, secretInSettings.Status.Detail, StringComparison.Ordinal);
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Admin.AddStoreAsync(new AddStoreRequest { Id = "fs-x", DisplayName = "X", SettingsJson = "{}" }, auth, cancellationToken: Ct).ResponseAsync)); // no provider
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => Admin.AddStoreAsync(FileSystemStore("fs-main", key), auth, cancellationToken: Ct).ResponseAsync)); // duplicate

        // Updates: a rename needs no probe; credentials are replaced only when given.
        var renamed = await Admin.UpdateStoreAsync(new UpdateStoreRequest { Id = "fs-main", DisplayName = "Main" }, auth, cancellationToken: Ct);
        Assert.True(renamed.Saved);
        Assert.Null(renamed.Probe);
        var rekeyed = await Admin.UpdateStoreAsync(new UpdateStoreRequest { Id = "fs-main", CredentialsJson = new JsonObject { ["signing_key"] = Convert.ToBase64String(SecureRandom.GetBytes(32)) }.ToJsonString() }, auth, cancellationToken: Ct);
        Assert.True(rekeyed.Saved && rekeyed.Probe.Ok);
        Assert.Equal(StatusCode.NotFound, await Status(() => Admin.UpdateStoreAsync(new UpdateStoreRequest { Id = "nope", DisplayName = "N" }, auth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.NotFound, await Status(() => Admin.ProbeStoreAsync(new StoreRequest { Id = "nope" }, auth, cancellationToken: Ct).ResponseAsync));

        // Profiles: a default, a tier's, a user's; GetUser says which applies and why.
        var user = await RegisterAsync("stores-user@example.com");
        var uid = Id(user.AccountId);
        Assert.Equal(("", "", ""), await ProfileOf(uid, auth));
        await Admin.AddStoreAsync(FileSystemStore("fs-eu", key), auth, cancellationToken: Ct);
        await Admin.UpsertStorageProfileAsync(new StorageProfile { Id = "standard", DisplayName = "Standard", WriteStoreId = "fs-main", IsDefault = true }, auth, cancellationToken: Ct);
        await Admin.UpsertStorageProfileAsync(new StorageProfile { Id = "eu", DisplayName = "EU residency", WriteStoreId = "fs-eu" }, auth, cancellationToken: Ct);
        Assert.Equal(("standard", "default", "fs-main"), await ProfileOf(uid, auth));
        await Admin.SetTierStorageProfileAsync(new SetTierStorageProfileRequest { TierId = "default", ProfileId = "eu" }, auth, cancellationToken: Ct);
        Assert.Equal(("eu", "tier", "fs-eu"), await ProfileOf(uid, auth));
        Assert.Equal("eu", (await Admin.ListTiersAsync(new Empty(), auth, cancellationToken: Ct)).Tiers.Single(t => t.Id == "default").StorageProfileId);
        await Admin.SetTierStorageProfileAsync(new SetTierStorageProfileRequest { TierId = "default" }, auth, cancellationToken: Ct);
        await Admin.SetUserStorageProfileAsync(new SetUserStorageProfileRequest { AccountId = uid, ProfileId = "eu" }, auth, cancellationToken: Ct);
        Assert.Equal(("eu", "account", "fs-eu"), await ProfileOf(uid, auth));
        var profiles = (await Admin.ListStorageProfilesAsync(new Empty(), auth, cancellationToken: Ct)).Profiles.ToDictionary(p => p.Id);
        Assert.Equal((true, 0UL, 0UL), (profiles["standard"].IsDefault, profiles["standard"].Tiers, profiles["standard"].Accounts));
        Assert.Equal(("fs-eu", 1UL), (profiles["eu"].WriteStoreId, profiles["eu"].Accounts));

        // The registry really resolves that store for the user's new data.
        var registry = _factory.Services.GetRequiredService<StoreRegistry>();
        Assert.Equal("fs-eu", (await registry.ResolveWriteStoreAsync(user.AccountId, Ct)).Id.Value);

        // Refusals map to the right codes.
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => Admin.SetStoreDisabledAsync(new SetStoreDisabledRequest { Id = "fs-eu", Disabled = true }, auth, cancellationToken: Ct).ResponseAsync)); // a profile writes there
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => Admin.DeleteStorageProfileAsync(new StorageProfileRequest { Id = "eu" }, auth, cancellationToken: Ct).ResponseAsync));      // a user has it
        Assert.Equal(StatusCode.NotFound, await Status(() => Admin.SetUserStorageProfileAsync(new SetUserStorageProfileRequest { AccountId = uid, ProfileId = "nope" }, auth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.NotFound, await Status(() => Admin.SetTierStorageProfileAsync(new SetTierStorageProfileRequest { TierId = "nope", ProfileId = "eu" }, auth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.NotFound, await Status(() => Admin.UpsertStorageProfileAsync(new StorageProfile { Id = "x", DisplayName = "X", WriteStoreId = "nope" }, auth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Admin.UpsertStorageProfileAsync(new StorageProfile { Id = "Bad Id", DisplayName = "X", WriteStoreId = "fs-eu" }, auth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Admin.SetUserStorageProfileAsync(new SetUserStorageProfileRequest { AccountId = Google.Protobuf.ByteString.CopyFrom(1, 2, 3), ProfileId = "eu" }, auth, cancellationToken: Ct).ResponseAsync));

        // Moving the user off the store lets it be disabled; disabling twice is fine; re-enabling works.
        await Admin.SetUserStorageProfileAsync(new SetUserStorageProfileRequest { AccountId = uid }, auth, cancellationToken: Ct);
        await Admin.DeleteStorageProfileAsync(new StorageProfileRequest { Id = "eu" }, auth, cancellationToken: Ct);
        await Admin.SetStoreDisabledAsync(new SetStoreDisabledRequest { Id = "fs-eu", Disabled = true }, auth, cancellationToken: Ct);
        Assert.True((await Admin.ListStoresAsync(new Empty(), auth, cancellationToken: Ct)).Stores.Single(s => s.Id == "fs-eu").Disabled);
        await Admin.SetStoreDisabledAsync(new SetStoreDisabledRequest { Id = "fs-eu", Disabled = false }, auth, cancellationToken: Ct);
        Assert.Equal(StatusCode.NotFound, await Status(() => Admin.SetStoreDisabledAsync(new SetStoreDisabledRequest { Id = "nope", Disabled = true }, auth, cancellationToken: Ct).ResponseAsync));

        // Each change is in the admin trail, attributed; a failed add is recorded as failed, with the step but no secret.
        Assert.Equal(2L, await AuditCount("stores.add"));
        Assert.Equal(1L, await Count("SELECT count(*) FROM admin_audit WHERE action = 'stores.add' AND outcome = 3 AND target = 'store:fs-broken' AND details->>'probe' LIKE 'open:%'"));
        Assert.Equal(1L, await AuditCount("stores.disable"));
        Assert.Equal(1L, await AuditCount("stores.enable"));
        Assert.Equal(2L, await AuditCount("users.set_profile"));
        Assert.Equal(1L, await Count("SELECT count(*) FROM admin_audit WHERE action = 'profiles.upsert' AND target = 'profile:standard' AND admin_id = @a", ("a", op.Id)));
        Assert.Equal(0L, await Count("SELECT count(*) FROM admin_audit WHERE position(@k in coalesce(details::text, '')) > 0", ("k", key)));
        Assert.Equal(1L, await Count("SELECT count(*) FROM admin_audit WHERE action = 'stores.update' AND target = 'store:fs-main' AND details->>'credentials_replaced' = 'true'"));
        LogLeakDetector.AssertNoLeaks(_factory.Services.GetFakeLogCollector().GetSnapshot(), [key]);
    }

    [Fact]
    public async Task Support_admins_cannot_see_or_change_stores()
    {
        var support = await NewAdminAsync(AdminRole.Support);
        var auth = AdminBearer(support.Session);
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Admin.ListStoresAsync(new Empty(), auth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Admin.AddStoreAsync(FileSystemStore("fs-x", Convert.ToBase64String(SecureRandom.GetBytes(32))), auth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Admin.ListStorageProfilesAsync(new Empty(), auth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Admin.SetUserStorageProfileAsync(new SetUserStorageProfileRequest { AccountId = Id(Guid.NewGuid()), ProfileId = "x" }, auth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(0L, await Count("SELECT count(*) FROM stores"));
        Assert.Equal(1L, await Count("SELECT count(*) FROM admin_audit WHERE action = 'denied.add_store' AND admin_id = @a AND outcome = 2", ("a", support.Id)));
    }

    private async Task<(string Profile, string Source, string Store)> ProfileOf(Google.Protobuf.ByteString accountId, Metadata auth)
    {
        var u = await Admin.GetUserAsync(new UserRequest { AccountId = accountId }, auth, cancellationToken: Ct);
        return (u.StorageProfileId, u.StorageProfileSource, u.WriteStoreId);
    }
}
