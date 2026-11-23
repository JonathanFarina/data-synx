using System.Text.Json.Nodes;
using Azure.Storage.Blobs;
using DataSynx.Core.Crypto;
using DataSynx.Core.Formats;
using DataSynx.Data.Nodes;
using DataSynx.Protocol.Namespace.V1;
using DataSynx.Protocol.Transfer.V1;
using DataSynx.Storage.Registry;
using DataSynx.Testing;
using Google.Cloud.Storage.V1;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using static DataSynx.Testing.CommitBuilder;
using CoreEnvelope = DataSynx.Core.Formats.ChunkEnvelope;
using ProtoChecksum = DataSynx.Protocol.Transfer.V1.Checksum;

namespace DataSynx.Api.Tests;

/// <summary>
/// TransferService (F-4.4): the whole upload and download path over gRPC and real stores, the way a client will use it:
/// begin a session, ask which chunks are missing and get pack tickets, PUT the pack straight to the store, confirm it,
/// commit the version, then download ranges straight from the store.
/// </summary>
public sealed partial class SignInTests
{
    private TransferService.TransferServiceClient Transfer => new(_channel);

    /// <summary>A client-side chunk: ID and envelope (opaque to the server; only its envelope header is checked).</summary>
    private sealed record TestChunk(byte[] Id, byte[] Envelope);

    private static TestChunk NewChunk(int size)
    {
        var envelope = new byte[CoreEnvelope.Overhead + size];
        "DSXC"u8.CopyTo(envelope);
        envelope[4] = 1; // format version
        envelope[5] = 1; // AES-256-GCM
        SecureRandom.Fill(envelope.AsSpan(8));
        return new TestChunk(SecureRandom.GetBytes(32), envelope);
    }

    private static async Task<(byte[] Bytes, PackIndex Index)> BuildPackAsync(IEnumerable<TestChunk> chunks)
    {
        using var ms = new MemoryStream();
        var writer = new PackWriter(ms);
        foreach (var c in chunks)
        {
            await writer.AddAsync(new Hash256(c.Id), c.Envelope);
        }

        var index = await writer.FinishAsync();
        return (ms.ToArray(), index);
    }

    private static ByteString IndexHash(byte[] pack) => ByteString.CopyFrom(pack.AsSpan(pack.Length - PackFormat.TrailerSize + 4, 32));

    private static ProtoChecksum ChecksumOf(byte[] data)
    {
        var c = BlobChecksum.Compute(data);
        return new ProtoChecksum { Sha256 = ByteString.CopyFrom(c.Sha256), Md5 = ByteString.CopyFrom(c.Md5) };
    }

    /// <summary>
    /// Sends a ticket's request exactly as given (straight to the store; the API host for file-system stores). Like the
    /// real transfer engine, it retries a store's transient 5xx a few times; our own file-system endpoint gets no retries,
    /// so an error there always fails the test.
    /// </summary>
    private async Task<HttpResponseMessage> SendTicketAsync(Protocol.Transfer.V1.Ticket ticket, byte[]? body = null)
    {
        var uri = new Uri(ticket.Url);
        var ours = uri.Host == _factory.Server.BaseAddress.Host && uri.Port == _factory.Server.BaseAddress.Port;
        for (var attempt = 1; ; attempt++)
        {
            var response = await SendTicketOnceAsync(ticket, uri, ours, body);
            if (ours || attempt == 4 || (int)response.StatusCode < 500)
            {
                return response;
            }

            response.Dispose();
            await Task.Delay(200 * attempt, Ct);
        }
    }

    private async Task<HttpResponseMessage> SendTicketOnceAsync(Protocol.Transfer.V1.Ticket ticket, Uri uri, bool ours, byte[]? body)
    {
        using var http = ours
            ? new HttpClient(_factory.Server.CreateHandler(), disposeHandler: true)
            : new HttpClient(new SocketsHttpHandler { UseProxy = !uri.IsLoopback });
        using var request = new HttpRequestMessage(new HttpMethod(ticket.Method), uri);
        if (body is not null)
        {
            request.Content = new ByteArrayContent(body);
        }

        foreach (var (k, v) in ticket.Headers)
        {
            if (!request.Headers.TryAddWithoutValidation(k, v))
            {
                request.Content ??= new ByteArrayContent([]);
                request.Content.Headers.Remove(k);
                request.Content.Headers.TryAddWithoutValidation(k, v);
            }
        }

        var response = await http.SendAsync(request, Ct);
        return response;
    }

    private async Task<T> ScalarOf<T>(string sql, params (string, object)[] p)
    {
        await using var cmd = _db.DataSource.CreateCommand(sql);
        foreach (var (n, v) in p)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        return (T)(await cmd.ExecuteScalarAsync(Ct))!;
    }

    private async Task VerifyEmailAsync(Guid account) => await Exec("UPDATE accounts SET email_verified_at = now() WHERE id = @a", ("a", account));

    /// <summary>A file-system store served by this API host (its tickets come back to the test server).</summary>
    private async Task<string> AddFileSystemStoreAsync(string id)
    {
        var spec = new StoreSpec(id, StoreProvider.FileSystem,
            new JsonObject { ["root"] = NewStoreDirectory(), ["public_base_url"] = _factory.Server.BaseAddress.ToString() },
            new JsonObject { ["signing_key"] = Convert.ToBase64String(SecureRandom.GetBytes(32)) });
        await AddStoreAsync(spec);
        return id;
    }

    private async Task AddStoreAsync(StoreSpec spec)
    {
        var (probe, saved) = await _factory.Services.GetRequiredService<StoreAdministration>().AddAsync(spec, spec.Id, null, Ct);
        Assert.True(saved, probe.FirstError);
    }

    private async Task UseStoreAsync(Guid account, string storeId)
    {
        var admin = _factory.Services.GetRequiredService<StoreAdministration>();
        await admin.UpsertProfileAsync("p-" + storeId, "Profile " + storeId, storeId, isDefault: false, Ct);
        await admin.SetAccountProfileAsync(account, "p-" + storeId, Ct);
    }

    private sealed record UploadResult(Guid Node, Guid Version, Guid UploadId, IReadOnlyList<TestChunk> Chunks, long PackBytes);

    /// <summary>The full upload path for a new file whose content is <paramref name="chunks"/>, in one pack.</summary>
    private async Task<UploadResult> UploadFileAsync(Metadata auth, CommitBuilder builder, Guid parent, IReadOnlyList<TestChunk> chunks, NamespaceScope? scope = null)
    {
        var node = Guid.CreateVersion7();
        var version = Guid.CreateVersion7();
        var begun = await Transfer.BeginUploadAsync(new BeginUploadRequest { Scope = scope, NodeId = IdOf(node), VersionId = IdOf(version) }, auth, cancellationToken: Ct);
        Assert.True(begun.MaxPackBytes > 0);
        var (pack, index) = await BuildPackAsync(chunks);
        var packId = Guid.CreateVersion7();
        var prepare = new PrepareUploadRequest { UploadId = begun.UploadId };
        prepare.ChunkIds.AddRange(chunks.Select(c => ByteString.CopyFrom(c.Id)));
        var plan = new PackPlan { PackId = IdOf(packId), Length = (ulong)pack.Length, Checksum = ChecksumOf(pack) };
        plan.ChunkIds.AddRange(chunks.Select(c => ByteString.CopyFrom(c.Id)));
        prepare.Packs.Add(plan);
        var prepared = await Transfer.PrepareUploadAsync(prepare, auth, cancellationToken: Ct);
        Assert.Equal(chunks.Count, prepared.MissingChunkIds.Count);
        var ticket = Assert.Single(prepared.PackTickets);
        Assert.Equal("PUT", ticket.Ticket.Method);
        using (var put = await SendTicketAsync(ticket.Ticket, pack))
        {
            Assert.True(put.IsSuccessStatusCode, $"{put.StatusCode} from {new Uri(ticket.Ticket.Url).GetLeftPart(UriPartial.Authority)}: {await put.Content.ReadAsStringAsync(Ct)}");
        }

        var confirm = new ConfirmPackRequest { UploadId = begun.UploadId, PackId = IdOf(packId), IndexHash = IndexHash(pack) };
        confirm.Entries.AddRange(index.Entries.Select(e => new Protocol.Transfer.V1.PackEntry { ChunkId = ByteString.CopyFrom(e.ChunkId.AsSpan()), Offset = (ulong)e.Offset, Length = (uint)e.Length }));
        await Transfer.ConfirmPackAsync(confirm, auth, cancellationToken: Ct);

        var v = UploadedVersion(builder, node, version, begun.UploadId, chunks);
        var request = Request(new Operation
        {
            CreateFile = new CreateFile { NodeId = IdOf(node), ParentId = IdOf(parent), EncName = B(Name()), NameIndex = B(Index()), WrappedKey = B(Key()), NewVersion = v },
        });
        request.Scope = scope;
        var commit = await Namespace.CommitAsync(request, auth, cancellationToken: Ct);
        Assert.Equal(CommitResponse.OutcomeOneofCase.Committed, commit.OutcomeCase);
        return new UploadResult(node, version, new Guid(begun.UploadId.Span, bigEndian: true), chunks, pack.Length);
    }

    private static NewVersion UploadedVersion(CommitBuilder builder, Guid node, Guid version, ByteString uploadId, IReadOnlyList<TestChunk> chunks, uint manifestPages = 0, Guid? baseVersion = null)
    {
        var spec = builder.Version(node, Guid.Empty, versionId: version, baseVersion: baseVersion, chunkCount: chunks.Count, digest: NamespaceCommitter.ChunkSetDigest(chunks.Select(c => c.Id)));
        var proto = ProtoVersion(spec with { FromVersionId = Guid.NewGuid() });
        proto.UploadId = uploadId; // replaces from_version_id (oneof)
        proto.ManifestPages = manifestPages;
        return proto;
    }

    /// <summary>Downloads the given chunks of a version through tickets and returns each chunk's envelope.</summary>
    private async Task<Dictionary<string, byte[]>> DownloadAsync(Metadata auth, Guid version, IEnumerable<TestChunk> chunks)
    {
        var request = new GetDownloadTicketsRequest { VersionId = IdOf(version) };
        request.ChunkIds.AddRange(chunks.Select(c => ByteString.CopyFrom(c.Id)));
        var reply = await Transfer.GetDownloadTicketsAsync(request, auth, cancellationToken: Ct);
        return await FetchRangesAsync(reply.Ranges);
    }

    private async Task<Dictionary<string, byte[]>> FetchRangesAsync(IEnumerable<DownloadRange> ranges)
    {
        var got = new Dictionary<string, byte[]>();
        foreach (var range in ranges)
        {
            Assert.Equal("GET", range.Ticket.Method);
            using var response = await SendTicketAsync(range.Ticket);
            Assert.True(response.IsSuccessStatusCode, response.StatusCode.ToString());
            var bytes = await response.Content.ReadAsByteArrayAsync(Ct);
            Assert.Equal((long)range.Length, bytes.Length);
            foreach (var c in range.Chunks)
            {
                got[Convert.ToHexString(c.ChunkId.Span)] = bytes.AsSpan((int)c.Offset, (int)c.Length).ToArray();
            }
        }

        return got;
    }

    private async Task<(TestAccount Account, Metadata Auth, Guid Root, CommitBuilder Builder)> UploaderAsync(string email, string store)
    {
        var (a, auth, root) = await NamespaceUserAsync(email);
        await VerifyEmailAsync(a.AccountId);
        await UseStoreAsync(a.AccountId, store);
        return (a, auth, root, new CommitBuilder(a.AccountId, a.Keys.Keys.IdentitySigning));
    }

    [Fact]
    public async Task A_file_uploads_straight_to_the_store_commits_and_downloads_back_byte_for_byte()
    {
        var store = await AddFileSystemStoreAsync("fs-transfer");
        var (a, auth, root, builder) = await UploaderAsync("uploader@example.com", store);
        TestChunk[] chunks = [NewChunk(1000), NewChunk(70_000), NewChunk(10)];

        var up = await UploadFileAsync(auth, builder, root, chunks);

        // The server recorded where the pack went (the account's write store), each chunk once, referenced once.
        Assert.Equal(store, await ScalarOf<string>("SELECT store_id FROM pack_locations WHERE account_id = @a", ("a", a.AccountId)));
        Assert.Equal(3L, await Count("SELECT count(*) FROM chunks WHERE account_id = @a AND refcount = 1", ("a", a.AccountId)));
        Assert.Equal(3L, await Count("SELECT count(*) FROM version_chunks WHERE account_id = @a AND version_id = @v", ("a", a.AccountId), ("v", up.Version)));
        Assert.Equal(chunks.Sum(c => (long)c.Envelope.Length), await ScalarOf<long>("SELECT stored_bytes FROM versions WHERE account_id = @a AND version_id = @v", ("a", a.AccountId), ("v", up.Version)));

        // Downloading gives back exactly the envelopes, and neighbouring chunks share one range.
        var request = new GetDownloadTicketsRequest { VersionId = IdOf(up.Version) };
        request.ChunkIds.AddRange(chunks.Select(c => ByteString.CopyFrom(c.Id)));
        var tickets = await Transfer.GetDownloadTicketsAsync(request, auth, cancellationToken: Ct);
        var range = Assert.Single(tickets.Ranges);
        Assert.Equal(3, range.Chunks.Count);
        var got = await FetchRangesAsync(tickets.Ranges);
        Assert.All(chunks, c => Assert.Equal(c.Envelope, got[Convert.ToHexString(c.Id)]));

        // Transfers are metered: the pack up, the range down.
        Assert.Equal(up.PackBytes, await ScalarOf<long>("SELECT upload_bytes FROM usage_daily WHERE account_id = @a", ("a", a.AccountId)));
        Assert.Equal((long)range.Length, await ScalarOf<long>("SELECT download_bytes FROM usage_daily WHERE account_id = @a", ("a", a.AccountId)));

        // Small files come with their tickets in the change feed; big manifests are fetched on their own.
        var changes = await Namespace.ListChangesAsync(new ListChangesRequest { Cursor = "c1.0", IncludeSmallFileTickets = true }, auth, cancellationToken: Ct);
        var inline = Assert.Single(changes.SmallFileDownloads);
        Assert.Equal(up.Version, new Guid(inline.VersionId.Span, bigEndian: true));
        Assert.All(chunks, c => Assert.Equal(c.Envelope, got[Convert.ToHexString(c.Id)]));
        Assert.Empty((await Namespace.ListChangesAsync(new ListChangesRequest { Cursor = "c1.0" }, auth, cancellationToken: Ct)).SmallFileDownloads);
        var root2 = await Namespace.GetManifestAsync(new GetManifestRequest { VersionId = IdOf(up.Version) }, auth, cancellationToken: Ct);
        Assert.Equal(80, root2.ManifestRoot.Length);
        Assert.Equal(StatusCode.NotFound, await Status(() => Namespace.GetManifestAsync(new GetManifestRequest { VersionId = IdOf(Guid.CreateVersion7()) }, auth, cancellationToken: Ct).ResponseAsync));
    }

    [Fact]
    public async Task Chunks_already_stored_are_never_uploaded_again()
    {
        var store = await AddFileSystemStoreAsync("fs-dedup");
        var (a, auth, root, builder) = await UploaderAsync("dedup@example.com", store);
        TestChunk[] shared = [NewChunk(500), NewChunk(600)];
        var first = await UploadFileAsync(auth, builder, root, shared);

        // A new version of the same file reusing both chunks plus one new one: only the new one is missing, and a
        // planned pack of only stored chunks gets no ticket.
        var version = Guid.CreateVersion7();
        var begun = await Transfer.BeginUploadAsync(new BeginUploadRequest { NodeId = IdOf(first.Node), VersionId = IdOf(version) }, auth, cancellationToken: Ct);
        var fresh = NewChunk(700);
        var prepare = new PrepareUploadRequest { UploadId = begun.UploadId };
        prepare.ChunkIds.AddRange(shared.Append(fresh).Select(c => ByteString.CopyFrom(c.Id)));
        var (oldPack, _) = await BuildPackAsync(shared);
        var stalePlan = new PackPlan { PackId = IdOf(Guid.CreateVersion7()), Length = (ulong)oldPack.Length, Checksum = ChecksumOf(oldPack) };
        stalePlan.ChunkIds.AddRange(shared.Select(c => ByteString.CopyFrom(c.Id)));
        prepare.Packs.Add(stalePlan);
        var prepared = await Transfer.PrepareUploadAsync(prepare, auth, cancellationToken: Ct);
        Assert.Equal([Convert.ToHexString(fresh.Id)], prepared.MissingChunkIds.Select(id => Convert.ToHexString(id.Span)));
        Assert.Empty(prepared.PackTickets);

        // Commit before the new chunk is stored: incomplete. Then upload it and commit.
        var current = (await Namespace.GetSnapshotAsync(new GetSnapshotRequest(), auth, cancellationToken: Ct)).Nodes.Single(n => FromId(n.NodeId) == first.Node);
        var update = new Operation { UpdateFile = new UpdateFile { NodeId = IdOf(first.Node), BaseSeq = current.Seq, NewVersion = UploadedVersion(builder, first.Node, version, begun.UploadId, [.. shared, fresh], baseVersion: first.Version) } };
        Assert.Equal(ConflictReason.UploadIncomplete, (await Namespace.CommitAsync(Request(update), auth, cancellationToken: Ct)).Conflicted.Conflicts[0].Reason);

        var (pack, index) = await BuildPackAsync([fresh]);
        _ = index;
        var plan = new PackPlan { PackId = IdOf(Guid.CreateVersion7()), Length = (ulong)pack.Length, Checksum = ChecksumOf(pack) };
        plan.ChunkIds.Add(ByteString.CopyFrom(fresh.Id));
        var withTicket = new PrepareUploadRequest { UploadId = begun.UploadId };
        withTicket.Packs.Add(plan);
        var t = Assert.Single((await Transfer.PrepareUploadAsync(withTicket, auth, cancellationToken: Ct)).PackTickets);
        using (var put = await SendTicketAsync(t.Ticket, pack))
        {
            Assert.True(put.IsSuccessStatusCode);
        }

        var confirm = new ConfirmPackRequest { UploadId = begun.UploadId, PackId = plan.PackId, IndexHash = IndexHash(pack) };
        confirm.Entries.Add(new Protocol.Transfer.V1.PackEntry { ChunkId = ByteString.CopyFrom(fresh.Id), Offset = 0, Length = (uint)fresh.Envelope.Length });
        await Transfer.ConfirmPackAsync(confirm, auth, cancellationToken: Ct);
        await Transfer.ConfirmPackAsync(confirm, auth, cancellationToken: Ct); // a retry is fine

        // A version declaring the right number of chunks but a different set doesn't match the session.
        var wrongSet = update.Clone();
        wrongSet.UpdateFile.NewVersion = UploadedVersion(builder, first.Node, version, begun.UploadId, [.. shared, NewChunk(1)], baseVersion: first.Version);
        Assert.Equal(ConflictReason.UploadIncomplete, (await Namespace.CommitAsync(Request(wrongSet), auth, cancellationToken: Ct)).Conflicted.Conflicts[0].Reason);
        Assert.Equal(CommitResponse.OutcomeOneofCase.Committed, (await Namespace.CommitAsync(Request(update), auth, cancellationToken: Ct)).OutcomeCase);

        // The shared chunks are referenced twice and stored once; the new version added only the new chunk's bytes.
        Assert.Equal(2L, await Count("SELECT count(*) FROM chunks WHERE account_id = @a AND refcount = 2", ("a", a.AccountId)));
        Assert.Equal((long)fresh.Envelope.Length, await ScalarOf<long>("SELECT stored_bytes FROM versions WHERE account_id = @a AND version_id = @v", ("a", a.AccountId), ("v", version)));
        var got = await DownloadAsync(auth, version, [.. shared, fresh]);
        Assert.Equal(3, got.Count);
        Assert.Equal(fresh.Envelope, got[Convert.ToHexString(fresh.Id)]);

        // The session is spent: more planning is refused, and it can't carry another version.
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => Transfer.PrepareUploadAsync(new PrepareUploadRequest { UploadId = begun.UploadId }, auth, cancellationToken: Ct).ResponseAsync));
        var otherNode = Guid.CreateVersion7();
        var reuse = new Operation { CreateFile = new CreateFile { NodeId = IdOf(otherNode), ParentId = IdOf(root), EncName = B(Name()), NameIndex = B(Index()), WrappedKey = B(Key()), NewVersion = UploadedVersion(builder, otherNode, Guid.CreateVersion7(), begun.UploadId, [.. shared, fresh]) } };
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Namespace.CommitAsync(Request(reuse), auth, cancellationToken: Ct).ResponseAsync));
    }

    [Fact]
    public async Task The_server_checks_each_pack_against_the_store_before_trusting_it()
    {
        var store = await AddFileSystemStoreAsync("fs-check");
        var (_, auth, _, _) = await UploaderAsync("checker@example.com", store);
        TestChunk[] chunks = [NewChunk(300), NewChunk(400)];
        var begun = await Transfer.BeginUploadAsync(new BeginUploadRequest { NodeId = IdOf(Guid.CreateVersion7()), VersionId = IdOf(Guid.CreateVersion7()) }, auth, cancellationToken: Ct);
        var (pack, index) = await BuildPackAsync(chunks);
        var packId = IdOf(Guid.CreateVersion7());
        var prepare = new PrepareUploadRequest { UploadId = begun.UploadId };
        prepare.ChunkIds.AddRange(chunks.Select(c => ByteString.CopyFrom(c.Id)));
        var plan = new PackPlan { PackId = packId, Length = (ulong)pack.Length, Checksum = ChecksumOf(pack) };
        plan.ChunkIds.AddRange(chunks.Select(c => ByteString.CopyFrom(c.Id)));
        prepare.Packs.Add(plan);
        var ticket = Assert.Single((await Transfer.PrepareUploadAsync(prepare, auth, cancellationToken: Ct)).PackTickets).Ticket;

        ConfirmPackRequest Confirm(Action<ConfirmPackRequest>? change = null)
        {
            var c = new ConfirmPackRequest { UploadId = begun.UploadId, PackId = packId, IndexHash = IndexHash(pack) };
            c.Entries.AddRange(index.Entries.Select(e => new Protocol.Transfer.V1.PackEntry { ChunkId = ByteString.CopyFrom(e.ChunkId.AsSpan()), Offset = (ulong)e.Offset, Length = (uint)e.Length }));
            change?.Invoke(c);
            return c;
        }

        // Not uploaded yet.
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => Transfer.ConfirmPackAsync(Confirm(), auth, cancellationToken: Ct).ResponseAsync));

        // The store refuses bytes that don't match the ticket's checksum.
        var corrupted = pack.ToArray();
        corrupted[10] ^= 1;
        using (var bad = await SendTicketAsync(ticket, corrupted))
        {
            Assert.False(bad.IsSuccessStatusCode);
        }

        using (var put = await SendTicketAsync(ticket, pack))
        {
            Assert.True(put.IsSuccessStatusCode);
        }

        // Entries or an index hash that don't match what's in the store are refused.
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Transfer.ConfirmPackAsync(Confirm(c => c.IndexHash = ByteString.CopyFrom(new byte[32])), auth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Transfer.ConfirmPackAsync(Confirm(c => c.Entries.RemoveAt(1)), auth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Transfer.ConfirmPackAsync(Confirm(c => c.Entries[1].Offset += 1), auth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.NotFound, await Status(() => Transfer.ConfirmPackAsync(Confirm(c => c.PackId = IdOf(Guid.CreateVersion7())), auth, cancellationToken: Ct).ResponseAsync));
        await Transfer.ConfirmPackAsync(Confirm(), auth, cancellationToken: Ct);

        // Planning refuses chunks the session never declared, oversized packs and malformed checksums.
        var stray = new PackPlan { PackId = IdOf(Guid.CreateVersion7()), Length = 100, Checksum = ChecksumOf(new byte[100]) };
        stray.ChunkIds.Add(ByteString.CopyFrom(SecureRandom.GetBytes(32)));
        var strayRequest = new PrepareUploadRequest { UploadId = begun.UploadId };
        strayRequest.Packs.Add(stray);
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Transfer.PrepareUploadAsync(strayRequest, auth, cancellationToken: Ct).ResponseAsync));
        var fresh = NewChunk(10);
        var big = new PrepareUploadRequest { UploadId = begun.UploadId };
        big.ChunkIds.Add(ByteString.CopyFrom(fresh.Id));
        var bigPlan = new PackPlan { PackId = IdOf(Guid.CreateVersion7()), Length = ulong.MaxValue, Checksum = ChecksumOf(new byte[1]) };
        bigPlan.ChunkIds.Add(ByteString.CopyFrom(fresh.Id));
        big.Packs.Add(bigPlan);
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Transfer.PrepareUploadAsync(big, auth, cancellationToken: Ct).ResponseAsync));
        bigPlan.Length = 100;
        bigPlan.Checksum = new ProtoChecksum { Sha256 = ByteString.CopyFrom(new byte[31]), Md5 = ByteString.CopyFrom(new byte[16]) };
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Transfer.PrepareUploadAsync(big, auth, cancellationToken: Ct).ResponseAsync));

        // A pack whose plan named only declared chunks but which holds another one is refused at confirmation.
        var sneaky = new[] { NewChunk(50), NewChunk(60) };
        var sneakyRequest = new PrepareUploadRequest { UploadId = begun.UploadId };
        sneakyRequest.ChunkIds.Add(ByteString.CopyFrom(sneaky[0].Id));
        var (sneakyPack, sneakyIndex) = await BuildPackAsync(sneaky);
        var sneakyPlan = new PackPlan { PackId = IdOf(Guid.CreateVersion7()), Length = (ulong)sneakyPack.Length, Checksum = ChecksumOf(sneakyPack) };
        sneakyPlan.ChunkIds.Add(ByteString.CopyFrom(sneaky[0].Id));
        sneakyRequest.Packs.Add(sneakyPlan);
        var sneakyTicket = Assert.Single((await Transfer.PrepareUploadAsync(sneakyRequest, auth, cancellationToken: Ct)).PackTickets).Ticket;
        using (var put = await SendTicketAsync(sneakyTicket, sneakyPack))
        {
            Assert.True(put.IsSuccessStatusCode);
        }

        var sneakyConfirm = new ConfirmPackRequest { UploadId = begun.UploadId, PackId = sneakyPlan.PackId, IndexHash = IndexHash(sneakyPack) };
        sneakyConfirm.Entries.AddRange(sneakyIndex.Entries.Select(e => new Protocol.Transfer.V1.PackEntry { ChunkId = ByteString.CopyFrom(e.ChunkId.AsSpan()), Offset = (ulong)e.Offset, Length = (uint)e.Length }));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Transfer.ConfirmPackAsync(sneakyConfirm, auth, cancellationToken: Ct).ResponseAsync));

        // The same pack ID can't be reused for something else.
        bigPlan.PackId = packId;
        bigPlan.Checksum = ChecksumOf(new byte[100]);
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => Transfer.PrepareUploadAsync(big, auth, cancellationToken: Ct).ResponseAsync));
    }

    [Fact]
    public async Task Uploads_need_a_verified_address_and_downloads_stay_within_the_version()
    {
        var store = await AddFileSystemStoreAsync("fs-gate");
        var (a, auth, root) = await NamespaceUserAsync("unverified@example.com");
        await UseStoreAsync(a.AccountId, store);
        var begin = new BeginUploadRequest { NodeId = IdOf(Guid.CreateVersion7()), VersionId = IdOf(Guid.CreateVersion7()) };
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => Transfer.BeginUploadAsync(begin, auth, cancellationToken: Ct).ResponseAsync));
        await VerifyEmailAsync(a.AccountId);
        var begun = await Transfer.BeginUploadAsync(begin, auth, cancellationToken: Ct);
        Assert.Equal(begun.UploadId, (await Transfer.BeginUploadAsync(begin, auth, cancellationToken: Ct)).UploadId); // a retry
        var otherNode = new BeginUploadRequest { NodeId = IdOf(Guid.CreateVersion7()), VersionId = begin.VersionId };
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => Transfer.BeginUploadAsync(otherNode, auth, cancellationToken: Ct).ResponseAsync));

        // Suspension stops uploads mid-session too (the access token stops working at once).
        await Exec("UPDATE accounts SET suspended_at = now() WHERE id = @a", ("a", a.AccountId));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Transfer.PrepareUploadAsync(new PrepareUploadRequest { UploadId = begun.UploadId }, auth, cancellationToken: Ct).ResponseAsync));
        await Exec("UPDATE accounts SET suspended_at = NULL WHERE id = @a", ("a", a.AccountId));

        var builder = new CommitBuilder(a.AccountId, a.Keys.Keys.IdentitySigning);
        TestChunk[] mine = [NewChunk(100), NewChunk(200)];
        var up = await UploadFileAsync(auth, builder, root, mine);

        // A chunk of another of the account's versions isn't reachable through this one either.
        TestChunk[] other = [NewChunk(300)];
        var up2 = await UploadFileAsync(auth, builder, root, other);
        var cross = new GetDownloadTicketsRequest { VersionId = IdOf(up.Version) };
        cross.ChunkIds.Add(ByteString.CopyFrom(other[0].Id));
        Assert.Equal(StatusCode.NotFound, await Status(() => Transfer.GetDownloadTicketsAsync(cross, auth, cancellationToken: Ct).ResponseAsync));
        _ = up2;

        // An expired session can't be used.
        var late = await Transfer.BeginUploadAsync(new BeginUploadRequest { NodeId = IdOf(Guid.CreateVersion7()), VersionId = IdOf(Guid.CreateVersion7()) }, auth, cancellationToken: Ct);
        await Exec("UPDATE upload_sessions SET expires_at = @past WHERE upload_id = @u", ("past", _time.GetUtcNow().AddSeconds(-1)), ("u", new Guid(late.UploadId.Span, bigEndian: true)));
        Assert.Equal(StatusCode.FailedPrecondition, await Status(() => Transfer.PrepareUploadAsync(new PrepareUploadRequest { UploadId = late.UploadId }, auth, cancellationToken: Ct).ResponseAsync));

        // Chunks outside the version, unknown versions and other accounts' versions are all out of reach.
        var request = new GetDownloadTicketsRequest { VersionId = IdOf(up.Version) };
        request.ChunkIds.Add(ByteString.CopyFrom(SecureRandom.GetBytes(32)));
        Assert.Equal(StatusCode.NotFound, await Status(() => Transfer.GetDownloadTicketsAsync(request, auth, cancellationToken: Ct).ResponseAsync));
        request.VersionId = IdOf(Guid.CreateVersion7());
        request.ChunkIds.Clear();
        request.ChunkIds.Add(ByteString.CopyFrom(mine[0].Id));
        Assert.Equal(StatusCode.NotFound, await Status(() => Transfer.GetDownloadTicketsAsync(request, auth, cancellationToken: Ct).ResponseAsync));
        var (b, otherAuth, _) = await NamespaceUserAsync("prying@example.com");
        await VerifyEmailAsync(b.AccountId);
        request.VersionId = IdOf(up.Version);
        Assert.Equal(StatusCode.NotFound, await Status(() => Transfer.GetDownloadTicketsAsync(request, otherAuth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.NotFound, await Status(() => Transfer.PrepareUploadAsync(new PrepareUploadRequest { UploadId = IdOf(up.UploadId) }, otherAuth, cancellationToken: Ct).ResponseAsync));

        // Bad shapes, shared scopes and anonymous callers.
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Transfer.GetDownloadTicketsAsync(new GetDownloadTicketsRequest { VersionId = IdOf(up.Version) }, auth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.InvalidArgument, await Status(() => Transfer.BeginUploadAsync(new BeginUploadRequest { NodeId = ByteString.CopyFrom(new byte[3]), VersionId = begin.VersionId }, auth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.PermissionDenied, await Status(() => Transfer.BeginUploadAsync(new BeginUploadRequest { Scope = new NamespaceScope { ShareId = IdOf(Guid.CreateVersion7()) }, NodeId = begin.NodeId, VersionId = begin.VersionId }, auth, cancellationToken: Ct).ResponseAsync));
        Assert.Equal(StatusCode.Unauthenticated, await Status(() => Transfer.BeginUploadAsync(begin, cancellationToken: Ct).ResponseAsync));

        // With no store for the account, uploads wait (UNAVAILABLE) rather than fail for good.
        await Exec("UPDATE accounts SET storage_profile_id = NULL WHERE id = @a", ("a", a.AccountId));
        var noStore = new BeginUploadRequest { NodeId = IdOf(Guid.CreateVersion7()), VersionId = IdOf(Guid.CreateVersion7()) };
        Assert.Equal(StatusCode.Unavailable, await Status(() => Transfer.BeginUploadAsync(noStore, auth, cancellationToken: Ct).ResponseAsync));
    }

    [Fact]
    public async Task Paged_manifests_upload_as_pages_and_commit_only_when_every_page_is_stored()
    {
        var store = await AddFileSystemStoreAsync("fs-pages");
        var (_, auth, root, builder) = await UploaderAsync("pages@example.com", store);
        var node = Guid.CreateVersion7();
        var version = Guid.CreateVersion7();
        var begun = await Transfer.BeginUploadAsync(new BeginUploadRequest { NodeId = IdOf(node), VersionId = IdOf(version) }, auth, cancellationToken: Ct);
        byte[][] pages = [SecureRandom.GetBytes(5000), SecureRandom.GetBytes(3000)];
        var prepare = new PrepareUploadRequest { UploadId = begun.UploadId };
        prepare.ManifestPages.AddRange(pages.Select((p, i) => new ManifestPagePlan { Index = (uint)i, Length = (ulong)p.Length, Checksum = ChecksumOf(p) }));
        var tickets = (await Transfer.PrepareUploadAsync(prepare, auth, cancellationToken: Ct)).ManifestPageTickets.OrderBy(t => t.Index).ToList();
        Assert.Equal(2, tickets.Count);

        var create = new Operation
        {
            CreateFile = new CreateFile { NodeId = IdOf(node), ParentId = IdOf(root), EncName = B(Name()), NameIndex = B(Index()), WrappedKey = B(Key()), NewVersion = UploadedVersion(builder, node, version, begun.UploadId, [], manifestPages: 2) },
        };
        using (var put = await SendTicketAsync(tickets[0].Ticket, pages[0]))
        {
            Assert.True(put.IsSuccessStatusCode);
        }

        Assert.Equal(ConflictReason.UploadIncomplete, (await Namespace.CommitAsync(Request(create), auth, cancellationToken: Ct)).Conflicted.Conflicts[0].Reason); // page 1 missing
        using (var put = await SendTicketAsync(tickets[1].Ticket, pages[1]))
        {
            Assert.True(put.IsSuccessStatusCode);
        }

        create.CreateFile.NewVersion = UploadedVersion(builder, node, version, begun.UploadId, [], manifestPages: 3);
        Assert.Equal(ConflictReason.UploadIncomplete, (await Namespace.CommitAsync(Request(create), auth, cancellationToken: Ct)).Conflicted.Conflicts[0].Reason); // declares a third
        create.CreateFile.NewVersion = UploadedVersion(builder, node, version, begun.UploadId, [], manifestPages: 2);
        Assert.Equal(CommitResponse.OutcomeOneofCase.Committed, (await Namespace.CommitAsync(Request(create), auth, cancellationToken: Ct)).OutcomeCase);

        var request = new GetManifestPageTicketsRequest { VersionId = IdOf(version) };
        request.Indexes.AddRange([1, 0]);
        var download = await Transfer.GetManifestPageTicketsAsync(request, auth, cancellationToken: Ct);
        foreach (var t in download.Tickets)
        {
            using var get = await SendTicketAsync(t.Ticket);
            Assert.Equal(pages[(int)t.Index], await get.Content.ReadAsByteArrayAsync(Ct));
        }

        request.Indexes.Add(2);
        Assert.Equal(StatusCode.NotFound, await Status(() => Transfer.GetManifestPageTicketsAsync(request, auth, cancellationToken: Ct).ResponseAsync));
    }

    /// <summary>
    /// Switching an account's storage profile to another provider changes no client or API code: the same calls upload
    /// to whichever store the profile names, and everything uploaded earlier stays downloadable from where it went.
    /// Runs against the file system and every emulator that's configured (all of them in CI and the full local check).
    /// </summary>
    [Fact]
    public async Task The_same_calls_work_on_every_provider_by_switching_the_profile()
    {
        var stores = new List<string> { await AddFileSystemStoreAsync("fs-any") };
        foreach (var spec in await EmulatorStoresAsync())
        {
            await AddStoreAsync(spec);
            stores.Add(spec.Id);
        }

        var (a, auth, root) = await NamespaceUserAsync("everywhere@example.com");
        await VerifyEmailAsync(a.AccountId);
        var builder = new CommitBuilder(a.AccountId, a.Keys.Keys.IdentitySigning);
        var uploads = new List<(string Store, UploadResult Up)>();
        foreach (var store in stores)
        {
            await UseStoreAsync(a.AccountId, store);
            var up = await UploadFileAsync(auth, builder, root, [NewChunk(2000), NewChunk(50_000)]);
            Assert.Equal(store, await ScalarOf<string>("SELECT l.store_id FROM pack_locations l JOIN chunks k ON k.account_id = l.account_id AND k.pack_id = l.pack_id WHERE k.account_id = @a AND k.chunk_id = @c", ("a", a.AccountId), ("c", up.Chunks[0].Id)));
            uploads.Add((store, up));
        }

        // After all the switching, every file downloads from the store it went to.
        foreach (var (store, up) in uploads)
        {
            var got = await DownloadAsync(auth, up.Version, up.Chunks);
            Assert.All(up.Chunks, c => Assert.Equal(c.Envelope, got[Convert.ToHexString(c.Id)]));
        }

        Assert.Equal(stores.Count, uploads.Select(u => u.Store).Distinct().Count());
    }

    /// <summary>The S3, Azure and GCS emulators from the environment (the same variables as the conformance suites).</summary>
    private static async Task<List<StoreSpec>> EmulatorStoresAsync()
    {
        static string? Env(string n) => Environment.GetEnvironmentVariable(n) is { Length: > 0 } v ? v : null;
        static void Require(string? marker, string flag, string what)
        {
            if (marker is null && Env(flag) == "1")
            {
                throw new InvalidOperationException($"{flag}=1 but no {what} test endpoint is configured.");
            }
        }

        var specs = new List<StoreSpec>();
        var bucket = Env("DSX_TEST_S3_BUCKET");
        Require(bucket, "DSX_REQUIRE_S3", "S3");
        if (bucket is not null)
        {
            var s = new JsonObject { ["bucket"] = bucket, ["region"] = Env("DSX_TEST_S3_REGION") ?? "us-east-1" };
            if (Env("DSX_TEST_S3_ENDPOINT") is { } endpoint)
            {
                s["service_url"] = endpoint;
            }

            var c = Env("DSX_TEST_S3_ACCESS_KEY") is { } ak ? new JsonObject { ["access_key_id"] = ak, ["secret_access_key"] = Env("DSX_TEST_S3_SECRET_KEY") } : null;
            specs.Add(new StoreSpec("s3-any", StoreProvider.S3, s, c));
        }

        var url = Env("DSX_TEST_AZURE_URL");
        Require(url, "DSX_REQUIRE_AZURE", "Azure");
        if (url is not null)
        {
            var (account, key, container) = (Env("DSX_TEST_AZURE_ACCOUNT") ?? string.Empty, Env("DSX_TEST_AZURE_KEY") ?? string.Empty, Env("DSX_TEST_AZURE_CONTAINER") ?? "datasynx-test");
            await new BlobServiceClient(new Uri(url), new global::Azure.Storage.StorageSharedKeyCredential(account, key)).GetBlobContainerClient(container).CreateIfNotExistsAsync(cancellationToken: Ct);
            specs.Add(new StoreSpec("azure-any", StoreProvider.AzureBlob, new JsonObject { ["service_url"] = url, ["account_name"] = account, ["container"] = container }, new JsonObject { ["account_key"] = key }));
        }

        var gcs = Env("DSX_TEST_GCS_BUCKET");
        Require(gcs, "DSX_REQUIRE_GCS", "GCS");
        if (gcs is not null && Env("DSX_TEST_GCS_ENDPOINT") is { } gcsEndpoint)
        {
            var admin = new StorageClientBuilder { BaseUri = new Uri(gcsEndpoint).GetLeftPart(UriPartial.Authority) + "/storage/v1/", UnauthenticatedAccess = true }.Build();
            try
            {
                await admin.CreateBucketAsync("datasynx-test", gcs, cancellationToken: Ct);
            }
            catch (Google.GoogleApiException e) when (e.HttpStatusCode == System.Net.HttpStatusCode.Conflict)
            {
                // Already there.
            }

            using var rsa = System.Security.Cryptography.RSA.Create(2048);
            var sa = new JsonObject
            {
                ["type"] = "service_account", ["project_id"] = "datasynx-test", ["private_key_id"] = "k", ["private_key"] = rsa.ExportPkcs8PrivateKeyPem(),
                ["client_email"] = "datasynx-test@datasynx-test.iam.gserviceaccount.com", ["client_id"] = "1", ["token_uri"] = "https://oauth2.googleapis.com/token",
            }.ToJsonString();
            specs.Add(new StoreSpec("gcs-any", StoreProvider.Gcs, new JsonObject { ["bucket"] = gcs, ["endpoint"] = gcsEndpoint, ["unauthenticated_server_access"] = true }, new JsonObject { ["service_account_json"] = sa }));
        }

        return specs;
    }
}
