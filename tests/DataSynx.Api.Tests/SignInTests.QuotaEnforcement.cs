using DataSynx.Protocol.Account.V1;
using DataSynx.Protocol.Namespace.V1;
using DataSynx.Protocol.Transfer.V1;
using Google.Protobuf;
using Grpc.Core;
using static DataSynx.Testing.CommitBuilder;

namespace DataSynx.Api.Tests;

/// <summary>Quota accounting through the API (F-4.8): usage follows uploads; limits apply at tickets and at commit.</summary>
public sealed partial class SignInTests
{
    [Fact]
    public async Task Uploads_count_toward_usage_and_the_quota_is_enforced_at_tickets_and_at_commit()
    {
        var store = await AddFileSystemStoreAsync("fs-quota");
        var (a, auth, root, builder) = await UploaderAsync("quota-user@example.com", store);
        TestChunk[] firstChunks = [NewChunk(4000), NewChunk(3000)];

        // Usage follows a committed upload: its stored chunk bytes and its stated size.
        await UploadFileAsync(auth, builder, root, firstChunks);
        var usage = await Quota.GetUsageAsync(new GetUsageRequest(), auth, cancellationToken: Ct);
        var stored = (ulong)firstChunks.Sum(c => c.Envelope.Length);
        Assert.Equal((stored, 100UL, stored), (usage.PhysicalBytes, usage.LogicalBytes, usage.UsedBytes));

        // Nearly full: a pack that doesn't fit gets no ticket.
        await Exec("UPDATE accounts SET quota_bytes_override = @q WHERE id = @a", ("q", (long)stored + 1000), ("a", a.AccountId));
        TestChunk[] big = [NewChunk(5000)];
        var node = Guid.CreateVersion7();
        var version = Guid.CreateVersion7();
        var begun = await Transfer.BeginUploadAsync(new BeginUploadRequest { NodeId = IdOf(node), VersionId = IdOf(version) }, auth, cancellationToken: Ct);
        var (pack, index) = await BuildPackAsync(big);
        var packId = Guid.CreateVersion7();
        var prepare = new PrepareUploadRequest { UploadId = begun.UploadId };
        prepare.ChunkIds.Add(ByteString.CopyFrom(big[0].Id));
        var plan = new PackPlan { PackId = IdOf(packId), Length = (ulong)pack.Length, Checksum = ChecksumOf(pack) };
        plan.ChunkIds.Add(ByteString.CopyFrom(big[0].Id));
        prepare.Packs.Add(plan);
        Assert.Equal(StatusCode.ResourceExhausted, await Status(() => Transfer.PrepareUploadAsync(prepare, auth, cancellationToken: Ct).ResponseAsync));

        // With room it gets one; but if the quota shrinks before the commit, the commit is refused and applies nothing.
        await Exec("UPDATE accounts SET quota_bytes_override = NULL WHERE id = @a", ("a", a.AccountId));
        var ticket = Assert.Single((await Transfer.PrepareUploadAsync(prepare, auth, cancellationToken: Ct)).PackTickets).Ticket;
        using (var put = await SendTicketAsync(ticket, pack))
        {
            Assert.True(put.IsSuccessStatusCode);
        }

        var confirm = new ConfirmPackRequest { UploadId = begun.UploadId, PackId = IdOf(packId), IndexHash = IndexHash(pack) };
        confirm.Entries.AddRange(index.Entries.Select(e => new Protocol.Transfer.V1.PackEntry { ChunkId = ByteString.CopyFrom(e.ChunkId.AsSpan()), Offset = (ulong)e.Offset, Length = (uint)e.Length }));
        await Transfer.ConfirmPackAsync(confirm, auth, cancellationToken: Ct);
        await Exec("UPDATE accounts SET quota_bytes_override = @q WHERE id = @a", ("q", (long)stored + 1000), ("a", a.AccountId));
        var create = Request(new Operation
        {
            CreateFile = new CreateFile { NodeId = IdOf(node), ParentId = IdOf(root), EncName = B(Name()), NameIndex = B(Index()), WrappedKey = B(Key()), NewVersion = UploadedVersion(builder, node, version, begun.UploadId, big) },
        });
        var refused = await Namespace.CommitAsync(create, auth, cancellationToken: Ct);
        Assert.Equal(ConflictReason.QuotaExceeded, Assert.Single(refused.Conflicted.Conflicts).Reason);
        Assert.Equal(stored, (await Quota.GetUsageAsync(new GetUsageRequest(), auth, cancellationToken: Ct)).PhysicalBytes);

        // Room again: the same commit goes through (a refused commit is evaluated afresh), and usage grows by the new bytes.
        await Exec("UPDATE accounts SET quota_bytes_override = NULL WHERE id = @a", ("a", a.AccountId));
        Assert.Equal(CommitResponse.OutcomeOneofCase.Committed, (await Namespace.CommitAsync(create, auth, cancellationToken: Ct)).OutcomeCase);
        Assert.Equal(stored + (ulong)big[0].Envelope.Length, (await Quota.GetUsageAsync(new GetUsageRequest(), auth, cancellationToken: Ct)).PhysicalBytes);
    }
}
