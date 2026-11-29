using DataSynx.Core.Crypto;
using DataSynx.Core.Formats;
using DataSynx.Core.Transfer;
using DataSynx.Data;
using DataSynx.Data.Transfers;
using DataSynx.Secrets;
using DataSynx.Storage;
using DataSynx.Storage.FileSystem;
using DataSynx.Storage.Registry;
using DataSynx.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace DataSynx.Maintenance.Tests;

/// <summary>
/// A migrated database with one account and a real file-system store holding real packs (Pack v1 of sealed chunk
/// envelopes), registered in <c>stores</c> so rows can point at it.
/// </summary>
internal sealed class MaintenanceHarness : IMaintenanceStores, IAsyncDisposable
{
    public const string StoreName = "gc-fs";

    /// <summary>A second store (for copies of packs elsewhere).</summary>
    public const string OtherStoreName = "gc-fs-other";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "dsx-gc-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, byte[]> _envelopes = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private ServerSecretProtector? _protector;

    private MaintenanceHarness(PostgresTestDatabase db, Guid account, Ed25519KeyPair author)
    {
        Db = db;
        Account = account;
        Author = author;
        Store = new FileSystemBlobStore(new FileSystemStoreOptions
        {
            Id = StoreName,
            Root = _root,
            PublicBaseUrl = new Uri("http://127.0.0.1:1/"),
            SigningKey = Convert.ToBase64String(SecureRandom.GetBytes(32)),
        });
        OtherStore = new FileSystemBlobStore(new FileSystemStoreOptions
        {
            Id = OtherStoreName,
            Root = _root + "-other",
            PublicBaseUrl = new Uri("http://127.0.0.1:1/"),
            SigningKey = Convert.ToBase64String(SecureRandom.GetBytes(32)),
        });
    }

    public PostgresTestDatabase Db { get; }

    public NpgsqlDataSource Source => Db.DataSource;

    public Guid Account { get; }

    public Ed25519KeyPair Author { get; }

    public FileSystemBlobStore Store { get; }

    public FileSystemBlobStore OtherStore { get; }

    /// <summary>The server master keyring's protector (for exports).</summary>
    public ServerSecretProtector Protector => _protector ??= new(LocalKeyringProvider.FromJson(KeyringJson));

    /// <summary>Its keyring (key <c>k1</c>).</summary>
    public string KeyringJson { get; } = LocalKeyringProvider.NewKeyringJson("k1");

    /// <summary>Store IDs that fail as if unavailable.</summary>
    public HashSet<string> Broken { get; } = new(StringComparer.Ordinal);

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<MaintenanceHarness> CreateAsync()
    {
        var db = await PostgresTestDatabase.CreateAsync();
        await new MigrationRunner(db.DataSource, NullLogger<MigrationRunner>.Instance).MigrateAsync(Ct);
        var author = Ed25519KeyPair.Generate();
        var account = await TestAccounts.InsertAsync(db.DataSource, new() { ["identity_ed25519_pub"] = author.PublicKey });
        var h = new MaintenanceHarness(db, account, author);
        await h.ExecAsync($"INSERT INTO stores (id, provider, display_name, settings) VALUES ('{StoreName}', 4, 'GC test', '{{}}'), ('{OtherStoreName}', 4, 'GC test 2', '{{}}')");
        return h;
    }

    public Task<IBlobStore> GetAsync(string storeId, CancellationToken cancellationToken) => Broken.Contains(storeId)
        ? throw new StoreUnavailableException($"Store '{storeId}' is unavailable.")
        : storeId switch
        {
            StoreName => Task.FromResult<IBlobStore>(Store),
            OtherStoreName => Task.FromResult<IBlobStore>(OtherStore),
            _ => throw new StoreUnavailableException($"No store '{storeId}'."),
        };

    public Task<IBlobStore> WriteStoreAsync(Guid accountId, CancellationToken cancellationToken) => GetAsync(StoreName, cancellationToken);

    public async Task ExecAsync(string sql, params (string Name, object Value)[] args)
    {
        await using var cmd = Source.CreateCommand(sql);
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        await cmd.ExecuteNonQueryAsync(Ct);
    }

    public async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] args)
    {
        await using var cmd = Source.CreateCommand(sql);
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        return (T)(await cmd.ExecuteScalarAsync(Ct))!;
    }

    /// <summary>A sealed chunk envelope with a random ID and payload (remembered, to check bytes later).</summary>
    public (byte[] Id, byte[] Envelope) NewChunk(int payload = 300)
    {
        var id = SecureRandom.GetBytes(32);
        using var key = SecretBytes.Random(32);
        var envelope = new byte[payload + ChunkEnvelope.Overhead];
        ChunkEnvelope.Seal(key, new Hash256(id), 0, false, SecureRandom.GetBytes(payload), envelope);
        lock (_gate)
        {
            _envelopes[Convert.ToHexString(id)] = envelope;
        }

        return (id, envelope);
    }

    /// <summary>The envelope a chunk was created with.</summary>
    public byte[] EnvelopeOf(byte[] chunkId)
    {
        lock (_gate)
        {
            return _envelopes[Convert.ToHexString(chunkId)];
        }
    }

    /// <summary>
    /// Writes a real pack of <paramref name="chunks"/> to the store and records it as confirmed (as ConfirmPack does), its
    /// chunks unreferenced and unpinned. Returns the pack ID.
    /// </summary>
    public async Task<Guid> StorePackAsync(IReadOnlyList<(byte[] Id, byte[] Envelope)> chunks, DateTimeOffset? pinnedUntil = null)
    {
        var pack = Guid.CreateVersion7();
        var key = TransferLedger.PackKey(Account, pack);
        using var buffer = new MemoryStream();
        var writer = new PackWriter(buffer);
        foreach (var (id, envelope) in chunks)
        {
            await writer.AddAsync(new Hash256(id), envelope, Ct);
        }

        var index = await writer.FinishAsync(Ct);
        var bytes = buffer.ToArray();
        var checksum = BlobChecksum.Compute(bytes);
        await Store.WriteAsync(new BlobKey(key), new MemoryStream(bytes), bytes.Length, checksum, Ct);
        await ExecAsync(
            """
            INSERT INTO packs (account_id, pack_id, upload_id, store_id, object_key, size_bytes, checksum_sha256, checksum_md5, state, index_hash, confirmed_at, live_bytes)
                VALUES (@a, @p, @p, @s, @k, @n, @sha, @md5, 2, @h, now(), @live);
            INSERT INTO pack_locations (account_id, pack_id, store_id, object_key, verified_at) VALUES (@a, @p, @s, @k, now());
            INSERT INTO chunks (account_id, chunk_id, pack_id, "offset", length, pinned_until)
                SELECT @a, id, @p, o, l, @pin FROM unnest(@ids, @offsets, @lengths) AS t(id, o, l);
            """,
            ("a", Account), ("p", pack), ("s", StoreName), ("k", key), ("n", (long)bytes.Length), ("sha", checksum.Sha256), ("md5", checksum.Md5),
            ("h", bytes.AsSpan(bytes.Length - PackFormat.TrailerSize + 4, Hash256.Size).ToArray()), ("live", index.Entries.Sum(e => (long)e.Length)),
            ("ids", index.Entries.Select(e => e.ChunkId.AsSpan().ToArray()).ToArray()), ("offsets", index.Entries.Select(e => e.Offset).ToArray()),
            ("lengths", index.Entries.Select(e => e.Length).ToArray()),
            ("pin", pinnedUntil is { } p ? p : DBNull.Value));
        return pack;
    }

    /// <summary>Adds references to chunks (as versions would), raising their reference counts.</summary>
    public Task ReferenceAsync(params byte[][] chunkIds) =>
        ExecAsync("UPDATE chunks SET refcount = refcount + 1 WHERE account_id = @a AND chunk_id = ANY(@ids)", ("a", Account), ("ids", chunkIds));

    public async Task<bool> ChunkExistsAsync(byte[] chunkId) =>
        await ScalarAsync<long>("SELECT count(*) FROM chunks WHERE account_id = @a AND chunk_id = @c", ("a", Account), ("c", chunkId)) == 1;

    public async Task<bool> ObjectExistsAsync(string key) => await Store.HeadAsync(new BlobKey(key), Ct) is not null;

    /// <summary>Reads a chunk's envelope from wherever the index says it lives.</summary>
    public async Task<byte[]> ReadChunkAsync(byte[] chunkId)
    {
        await using var cmd = Source.CreateCommand("""
            SELECT l.store_id, l.object_key, k."offset", k.length FROM chunks k JOIN pack_locations l ON l.account_id = k.account_id AND l.pack_id = k.pack_id
            WHERE k.account_id = @a AND k.chunk_id = @c
            """);
        cmd.Parameters.AddWithValue("a", Account);
        cmd.Parameters.AddWithValue("c", chunkId);
        string storeId, key;
        long offset;
        int length;
        await using (var r = await cmd.ExecuteReaderAsync(Ct))
        {
            Assert.True(await r.ReadAsync(Ct), "The chunk has no location.");
            (storeId, key, offset, length) = (r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetInt32(3));
        }

        var store = await GetAsync(storeId, Ct);
        var bytes = new byte[length];
        await using var s = await store.OpenReadAsync(new BlobKey(key), new ByteRange(offset, length), Ct);
        await s.ReadExactlyAsync(bytes, Ct);
        return bytes;
    }

    public async ValueTask DisposeAsync()
    {
        Author.Dispose();
        await Db.DisposeAsync();
        try
        {
            Directory.Delete(_root, recursive: true);
            Directory.Delete(_root + "-other", recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }
}
