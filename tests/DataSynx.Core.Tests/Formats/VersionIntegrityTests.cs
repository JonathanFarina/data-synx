using System.Text.Json;
using DataSynx.Core.Crypto;
using DataSynx.Core.Formats;

namespace DataSynx.Core.Tests.Formats;

public sealed class VersionIntegrityTests
{
    private static readonly JsonElement Golden =
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "golden", "names-v1.json"))).RootElement;

    private static byte[] Hex(JsonElement e, string p) => Convert.FromHexString(e.GetProperty(p).GetString()!);

    private static VersionFields Fields(JsonElement v) => new(
        Guid.Parse(v.GetProperty("nodeId").GetString()!),
        Guid.Parse(v.GetProperty("versionId").GetString()!),
        new Hash256(Hex(v, "manifestHash")),
        v.GetProperty("baseVersionId").ValueKind == JsonValueKind.Null ? null : Guid.Parse(v.GetProperty("baseVersionId").GetString()!),
        Guid.Parse(v.GetProperty("authorAccountId").GetString()!));

    [Fact]
    public void Mac_and_signature_match_the_reference()
    {
        using var macKey = SecretBytes.CopyOf(Hex(Golden, "versionMacKey"));
        using var priv = SecretBytes.CopyOf(Hex(Golden, "authorPrivateKey"));
        using var author = Ed25519KeyPair.FromPrivateKey(priv);
        var pub = Hex(Golden, "authorPublicKey");
        Assert.Equal(pub, author.PublicKey);
        foreach (var v in Golden.GetProperty("versions").EnumerateArray())
        {
            var seal = VersionIntegrity.Create(macKey, author, Fields(v));
            Assert.Equal(Hex(v, "mac"), seal.Mac);
            Assert.Equal(Hex(v, "signature"), seal.Signature); // Ed25519 is deterministic
            VersionIntegrity.Verify(macKey, pub, Fields(v), new VersionSeal(Hex(v, "mac"), Hex(v, "signature")));
        }
    }

    public static TheoryData<string> Forgeries() => ["node", "version", "manifest", "base", "base-removed", "author"];

    [Theory]
    [MemberData(nameof(Forgeries))]
    public void Changing_any_field_breaks_both_mac_and_signature(string field)
    {
        using var macKey = SecretBytes.Random(32);
        using var author = Ed25519KeyPair.Generate();
        var f = new VersionFields(Guid.NewGuid(), Guid.NewGuid(), Blake3Hashing.Hash("m"u8), Guid.NewGuid(), Guid.NewGuid());
        var seal = VersionIntegrity.Create(macKey, author, f);
        VersionIntegrity.Verify(macKey, author.PublicKey, f, seal);
        var forged = field switch
        {
            "node" => f with { NodeId = Guid.NewGuid() },
            "version" => f with { VersionId = Guid.NewGuid() },
            "manifest" => f with { ManifestHash = Blake3Hashing.Hash("n"u8) },
            "base" => f with { BaseVersionId = Guid.NewGuid() },
            "base-removed" => f with { BaseVersionId = null },
            "author" => f with { AuthorAccountId = Guid.NewGuid() },
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };

        var e = Assert.Throws<InvalidDataException>(() => VersionIntegrity.Verify(macKey, author.PublicKey, forged, seal));
        Assert.Contains("MAC", e.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => VersionIntegrity.VerifySignature(author.PublicKey, forged, seal.Signature));
    }

    [Fact]
    public void Server_cannot_forge_and_signatures_are_attributable()
    {
        using var macKey = SecretBytes.Random(32);
        using var serverGuess = SecretBytes.Random(32);
        using var alice = Ed25519KeyPair.Generate();
        using var mallory = Ed25519KeyPair.Generate();
        var f = new VersionFields(Guid.NewGuid(), Guid.NewGuid(), Blake3Hashing.Hash("m"u8), null, Guid.NewGuid());
        var real = VersionIntegrity.Create(macKey, alice, f);

        // Without the MAC key the server can't make a MAC that verifies, even with a valid signature.
        var forged = VersionIntegrity.Create(serverGuess, alice, f);
        Assert.Throws<InvalidDataException>(() => VersionIntegrity.Verify(macKey, alice.PublicKey, f, forged));

        // A key holder who isn't the stated author can't sign as them.
        var impostor = VersionIntegrity.Create(macKey, mallory, f);
        var e = Assert.Throws<InvalidDataException>(() => VersionIntegrity.Verify(macKey, alice.PublicKey, f, impostor));
        Assert.Contains("signature", e.Message, StringComparison.Ordinal);

        // Mixing MAC and signature across versions fails.
        var g = f with { VersionId = Guid.NewGuid() };
        var other = VersionIntegrity.Create(macKey, alice, g);
        Assert.Throws<InvalidDataException>(() => VersionIntegrity.Verify(macKey, alice.PublicKey, f, real with { Signature = other.Signature }));
        Assert.Throws<InvalidDataException>(() => VersionIntegrity.Verify(macKey, alice.PublicKey, f, real with { Mac = other.Mac }));
        VersionIntegrity.VerifySignature(alice.PublicKey, f, real.Signature);
    }

    [Fact]
    public void Mac_and_signature_messages_are_domain_separated()
    {
        var f = new VersionFields(Guid.NewGuid(), Guid.NewGuid(), default, null, Guid.NewGuid());
        Assert.NotEqual(VersionIntegrity.Message("dsx/version-mac/v1\0"u8, f), VersionIntegrity.Message("dsx/version-sig/v1\0"u8, f));
        Assert.Equal(VersionIntegrity.Message("p"u8, f), VersionIntegrity.Message("p"u8, f with { BaseVersionId = Guid.Empty }));
    }
}
