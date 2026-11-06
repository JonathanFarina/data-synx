using System.Text.Json;
using DataSynx.Core.Crypto;
using DataSynx.Core.Formats;

namespace DataSynx.Core.Tests.Formats;

public sealed class PackTests
{
    private static readonly JsonElement Golden =
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "golden", "pack-v1.json"))).RootElement;

    public static TheoryData<string> CaseNames()
    {
        var d = new TheoryData<string>();
        foreach (var c in Golden.GetProperty("cases").EnumerateArray())
        {
            d.Add(c.GetProperty("name").GetString()!);
        }

        return d;
    }

    private static (List<(Hash256 Id, byte[] Envelope)> Entries, byte[] Pack) Case(string name)
    {
        var c = Golden.GetProperty("cases").EnumerateArray().Single(x => x.GetProperty("name").GetString() == name);
        var entries = c.GetProperty("entries").EnumerateArray()
            .Select(e => (Hash256.Parse(e.GetProperty("chunkId").GetString()!), Convert.FromHexString(e.GetProperty("envelope").GetString()!)))
            .ToList();
        return (entries, Convert.FromHexString(c.GetProperty("pack").GetString()!));
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task Reader_parses_reference_packs_with_two_range_reads(string name)
    {
        var (entries, pack) = Case(name);
        var reader = new MemoryRangeReader(pack);
        var index = await PackReader.ReadIndexAsync(reader, TestContext.Current.CancellationToken);
        Assert.Equal(2, reader.ReadCount);
        Assert.Equal(entries.Select(e => e.Id), index.Entries.Select(e => e.ChunkId));
        foreach (var (id, envelope) in entries)
        {
            Assert.True(index.TryFind(id, out var entry));
            Assert.Equal(envelope, await PackReader.ReadEnvelopeAsync(reader, entry, TestContext.Current.CancellationToken));
        }
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task Writer_reproduces_reference_packs(string name)
    {
        var (entries, pack) = Case(name);
        var output = new MemoryStream();
        var writer = new PackWriter(output);
        foreach (var (id, envelope) in entries)
        {
            await writer.AddAsync(id, envelope, TestContext.Current.CancellationToken);
        }

        await writer.FinishAsync(TestContext.Current.CancellationToken);
        Assert.Equal(pack, output.ToArray());
    }

    private static async Task<(byte[] Pack, List<(Hash256 Id, byte[] Payload)> Chunks, SecretBytes Key)> RealPack(int chunks = 5)
    {
        var key = SecretBytes.Random(32);
        var output = new MemoryStream();
        var writer = new PackWriter(output);
        var list = new List<(Hash256, byte[])>();
        for (var i = 0; i < chunks; i++)
        {
            var payload = TestData.Bytes((ulong)i + 1, 1000 + (i * 333));
            var id = Blake3Hashing.Hash(payload);
            var envelope = new byte[payload.Length + ChunkEnvelope.Overhead];
            ChunkEnvelope.Seal(key, id, 0, false, payload, envelope);
            await writer.AddAsync(id, envelope);
            list.Add((id, payload));
        }

        await writer.FinishAsync();
        return (output.ToArray(), list, key);
    }

    [Fact]
    public async Task Sealed_chunks_round_trip_through_a_pack()
    {
        var (pack, chunks, key) = await RealPack();
        using (key)
        {
            var reader = new MemoryRangeReader(pack);
            var index = await PackReader.ReadIndexAsync(reader, TestContext.Current.CancellationToken);
            foreach (var (id, payload) in chunks)
            {
                Assert.True(index.TryFind(id, out var entry));
                var envelope = await PackReader.ReadEnvelopeAsync(reader, entry, TestContext.Current.CancellationToken);
                var output = new byte[envelope.Length - ChunkEnvelope.Overhead];
                Assert.True(ChunkEnvelope.TryOpen(key, id, envelope, output, out var n, out _));
                Assert.Equal(payload, output[..n]);
            }

            Assert.Equal(pack.Length - PackFormat.TrailerSize - (chunks.Count * PackFormat.EntrySize), index.DataLength);
        }
    }

    [Fact]
    public async Task Corrupt_or_truncated_index_and_trailer_are_detected()
    {
        var (pack, chunks, key) = await RealPack();
        using (key)
        {
            var indexStart = pack.Length - PackFormat.TrailerSize - (chunks.Count * PackFormat.EntrySize);
            var ct = TestContext.Current.CancellationToken;

            // Every byte of the index and trailer is protected.
            for (var i = indexStart; i < pack.Length; i++)
            {
                var bad = (byte[])pack.Clone();
                bad[i] ^= 0x04;
                await Assert.ThrowsAsync<InvalidDataException>(async () => await PackReader.ReadIndexAsync(new MemoryRangeReader(bad), ct));
            }

            // Truncation at either end, and an extra byte before the data region.
            await Assert.ThrowsAsync<InvalidDataException>(async () => await PackReader.ReadIndexAsync(new MemoryRangeReader(pack.AsMemory(0, pack.Length - 1)), ct));
            await Assert.ThrowsAsync<InvalidDataException>(async () => await PackReader.ReadIndexAsync(new MemoryRangeReader(pack.AsMemory(1)), ct));
            await Assert.ThrowsAsync<InvalidDataException>(async () => await PackReader.ReadIndexAsync(new MemoryRangeReader((byte[])[0, .. pack]), ct));
            await Assert.ThrowsAsync<InvalidDataException>(async () => await PackReader.ReadIndexAsync(new MemoryRangeReader(new byte[10]), ct));
        }
    }

    [Fact]
    public async Task Corruption_inside_an_envelope_is_caught_when_the_chunk_is_opened()
    {
        var (pack, chunks, key) = await RealPack();
        using (key)
        {
            var bad = (byte[])pack.Clone();
            bad[ChunkEnvelope.HeaderSize + 20] ^= 0x01; // inside the first envelope's ciphertext
            var reader = new MemoryRangeReader(bad);
            var index = await PackReader.ReadIndexAsync(reader, TestContext.Current.CancellationToken); // index is intact
            var envelope = await PackReader.ReadEnvelopeAsync(reader, index.Entries[0], TestContext.Current.CancellationToken);
            Assert.False(ChunkEnvelope.TryOpen(key, chunks[0].Id, envelope, new byte[envelope.Length], out _, out _));
        }
    }

    [Fact]
    public async Task Writer_enforces_its_rules()
    {
        var ct = TestContext.Current.CancellationToken;
        var writer = new PackWriter(new MemoryStream());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await writer.FinishAsync(ct));

        using var key = SecretBytes.Random(32);
        var id = Blake3Hashing.Hash("x"u8);
        var envelope = new byte[10 + ChunkEnvelope.Overhead];
        ChunkEnvelope.Seal(key, id, 0, false, new byte[10], envelope);
        await writer.AddAsync(id, envelope, ct);
        await Assert.ThrowsAsync<ArgumentException>(async () => await writer.AddAsync(id, envelope, ct));            // duplicate
        await Assert.ThrowsAsync<InvalidDataException>(async () => await writer.AddAsync(Blake3Hashing.Hash("y"u8), new byte[64], ct)); // not an envelope
        await writer.FinishAsync(ct);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await writer.AddAsync(Blake3Hashing.Hash("z"u8), envelope, ct));
    }
}
