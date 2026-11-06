using System.Text.Json;
using DataSynx.Core.Crypto;
using DataSynx.Core.Formats;

namespace DataSynx.Core.Tests.Formats;

public sealed class ChunkEnvelopeTests
{
    private static readonly JsonElement Golden =
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "golden", "chunk-envelope-v1.json"))).RootElement;

    public static TheoryData<string> CaseNames()
    {
        var d = new TheoryData<string>();
        foreach (var c in Golden.GetProperty("cases").EnumerateArray())
        {
            d.Add(c.GetProperty("name").GetString()!);
        }

        return d;
    }

    private static JsonElement Case(string name) =>
        Golden.GetProperty("cases").EnumerateArray().Single(c => c.GetProperty("name").GetString() == name);

    private static byte[] Hex(JsonElement e, string p) => Convert.FromHexString(e.GetProperty(p).GetString()!);

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void Sealing_matches_the_independent_reference(string name)
    {
        var c = Case(name);
        using var key = SecretBytes.CopyOf(Hex(c, "key"));
        var payload = Hex(c, "payload");
        var output = new byte[payload.Length + ChunkEnvelope.Overhead];
        ChunkEnvelope.SealWithNonce(key, new Hash256(Hex(c, "chunkId")), (byte)c.GetProperty("keyGeneration").GetInt32(),
            c.GetProperty("compressed").GetBoolean(), Hex(c, "nonce"), payload, output);
        Assert.Equal(Hex(c, "envelope"), output);
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void Reference_envelopes_open(string name)
    {
        var c = Case(name);
        using var key = SecretBytes.CopyOf(Hex(c, "key"));
        var envelope = Hex(c, "envelope");
        var payload = new byte[envelope.Length - ChunkEnvelope.Overhead];
        Assert.True(ChunkEnvelope.TryOpen(key, new Hash256(Hex(c, "chunkId")), envelope, payload, out var n, out var header));
        Assert.Equal(Hex(c, "payload"), payload[..n]);
        Assert.Equal(c.GetProperty("compressed").GetBoolean(), header.Compressed);
        Assert.Equal(c.GetProperty("keyGeneration").GetInt32(), header.KeyGeneration);
    }

    private static (SecretBytes Key, Hash256 Id, byte[] Payload, byte[] Envelope) Sealed(int length = 500, bool compressed = false, byte generation = 2)
    {
        var key = SecretBytes.Random(32);
        var id = Blake3Hashing.Hash(TestData.Bytes(1, 64));
        var payload = TestData.Bytes(2, length);
        var envelope = new byte[length + ChunkEnvelope.Overhead];
        Assert.Equal(envelope.Length, ChunkEnvelope.Seal(key, id, generation, compressed, payload, envelope));
        return (key, id, payload, envelope);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(2 << 20, false)]
    public void Seal_then_open_round_trips(int length, bool compressed)
    {
        var (key, id, payload, envelope) = Sealed(length, compressed);
        using (key)
        {
            var output = new byte[length];
            Assert.True(ChunkEnvelope.TryOpen(key, id, envelope, output, out var n, out var header));
            Assert.Equal(length, n);
            Assert.Equal(payload, output);
            Assert.Equal(compressed, header.Compressed);
            Assert.Equal(2, header.KeyGeneration);
        }
    }

    [Fact]
    public void Any_change_to_the_envelope_is_detected()
    {
        var (key, id, _, envelope) = Sealed(200);
        using (key)
        {
            var output = new byte[200];
            for (var i = 0; i < envelope.Length; i++)
            {
                var bad = (byte[])envelope.Clone();
                bad[i] ^= 0x01;
                // Structural header fields are rejected by parsing; everything else by authentication.
                var rejected = i is < 6
                    ? Throws(() => ChunkEnvelope.TryOpen(key, id, bad, output, out _, out _))
                    : !ChunkEnvelope.TryOpen(key, id, bad, output, out _, out _);
                Assert.True(rejected, $"flip at byte {i} not detected");
            }
        }
    }

    [Fact]
    public void Envelope_is_bound_to_its_chunk_id_and_key()
    {
        var (key, id, _, envelope) = Sealed();
        using (key)
        using (var other = SecretBytes.Random(32))
        {
            var output = new byte[envelope.Length];
            Assert.False(ChunkEnvelope.TryOpen(key, Blake3Hashing.Hash("another chunk"u8), envelope, output, out _, out _)); // substituted chunk
            Assert.False(ChunkEnvelope.TryOpen(other, id, envelope, output, out _, out _));
        }
    }

    [Fact]
    public void Malformed_envelopes_are_rejected_by_the_parser()
    {
        var (key, _, _, envelope) = Sealed();
        using (key)
        {
            Assert.Throws<InvalidDataException>(() => ChunkEnvelope.ReadHeader(envelope.AsSpan(0, ChunkEnvelope.Overhead - 1)));
            var unknownFlag = (byte[])envelope.Clone();
            unknownFlag[6] |= 0x80;
            Assert.Throws<InvalidDataException>(() => ChunkEnvelope.ReadHeader(unknownFlag));
            var v2 = (byte[])envelope.Clone();
            v2[4] = 2;
            Assert.Throws<InvalidDataException>(() => ChunkEnvelope.ReadHeader(v2));
            var alg = (byte[])envelope.Clone();
            alg[5] = 9;
            Assert.Throws<InvalidDataException>(() => ChunkEnvelope.ReadHeader(alg));
        }
    }

    private static bool Throws(Action a)
    {
        try
        {
            a();
            return false;
        }
        catch (InvalidDataException)
        {
            return true;
        }
    }
}
