using DataSynx.Core.Crypto;

namespace DataSynx.Keys.Tests;

/// <summary>
/// Key formats v1 against an independent Python reference (golden/keys_reference.py, using the
/// `cryptography` library and the Argon2 reference implementation).
/// </summary>
public sealed class KeyFormatGoldenTests
{
    private static readonly System.Text.Json.JsonElement G = Golden.Load("keys-v1.json");
    private static readonly Guid Account = Guid.Parse(G.Str("accountId"));

    [Fact]
    public void Password_derivation_matches_reference()
    {
        var p = G.GetProperty("password");
        using var keys = PasswordKeys.Derive(p.Str("password"), p.Hex("salt"),
            new Argon2idParameters(p.GetProperty("memoryKiB").GetInt32(), p.GetProperty("iterations").GetInt32()));
        Assert.True(keys.AuthKey.FixedTimeEquals(p.Hex("authKey")));
        Assert.True(keys.Kek.FixedTimeEquals(p.Hex("passwordKek")));
    }

    [Fact]
    public void Recovery_key_words_and_kek_match_reference()
    {
        var r = G.GetProperty("recovery");
        using var key = RecoveryKey.FromEntropy(r.Hex("entropy"));
        Assert.Equal(r.Str("words"), key.ToWords());
        using var parsed = RecoveryKey.Parse(r.Str("words"));
        Assert.True(parsed.Entropy.FixedTimeEquals(r.Hex("entropy")));
        using var kek = key.DeriveKek(Account);
        Assert.True(kek.FixedTimeEquals(r.Hex("recoveryKek")));
    }

    public static TheoryData<string> WrapNames()
    {
        var d = new TheoryData<string>();
        foreach (var w in G.GetProperty("wraps").EnumerateArray())
        {
            d.Add(w.Str("name"));
        }

        return d;
    }

    [Theory]
    [MemberData(nameof(WrapNames))]
    public void Reference_wrapped_keys_unwrap(string name)
    {
        var w = G.GetProperty("wraps").EnumerateArray().Single(x => x.Str("name") == name);
        var blob = w.Hex("blob");
        Assert.Equal(KeyWrap.WrappedSize, blob.Length);
        using var wrapping = SecretBytes.CopyOf(w.Hex("wrappingKey"));
        using var key = KeyWrap.Unwrap(wrapping, blob, Enum.Parse<WrapPurpose>(w.Str("purpose")),
            Guid.Parse(w.Str("subjectId")), (byte)w.GetProperty("generation").GetInt32(), Guid.Parse(w.Str("wrapperId")));
        Assert.True(key.FixedTimeEquals(w.Hex("key")));
    }

    [Fact]
    public void Node_derivations_match_reference()
    {
        var n = G.GetProperty("nodes");
        using var folder = NodeKey.FromMaterial(Guid.NewGuid(), NodeKind.Folder, 0, SecretBytes.CopyOf(n.Hex("folderKey")));
        using var fk = folder.DeriveFolderKeys();
        Assert.True(fk.NameKey.FixedTimeEquals(n.Hex("nameKey")));
        Assert.True(fk.NameIndexKey.FixedTimeEquals(n.Hex("nameIndexKey")));

        using var file = NodeKey.FromMaterial(Guid.NewGuid(), NodeKind.File, 0, SecretBytes.CopyOf(n.Hex("fileKey")));
        using var keys = file.DeriveFileKeys();
        Assert.True(keys.ContentKey.FixedTimeEquals(n.Hex("contentKey")));
        Assert.True(keys.ChunkIdKey.FixedTimeEquals(n.Hex("chunkIdKey")));
        Assert.True(keys.ManifestKey.FixedTimeEquals(n.Hex("manifestKey")));
        Assert.True(keys.VersionMacKey.FixedTimeEquals(n.Hex("versionMacKey")));
        using var chunkKey = keys.DeriveChunkKey(new Hash256(n.Hex("chunkId")));
        Assert.True(chunkKey.FixedTimeEquals(n.Hex("chunkKey")));
    }

    [Fact]
    public void Reference_device_approval_opens()
    {
        var d = G.GetProperty("deviceApproval");
        using var agreementPrivate = SecretBytes.CopyOf(d.Hex("devicePrivate"));
        using var signingPrivate = SecretBytes.Random(32);
        using var device = DeviceKeys.FromPrivateKeys(agreementPrivate, signingPrivate);
        Assert.Equal(d.Hex("devicePublic"), device.Agreement.PublicKey);
        using var amk = device.OpenApproval(Account, d.Hex("sealed"));
        Assert.True(amk.FixedTimeEquals(d.Hex("amk")));
    }

    [Fact]
    public void Reference_device_name_opens_only_for_its_device_and_account()
    {
        var d = G.GetProperty("deviceName");
        using var amk = SecretBytes.CopyOf(G.Hex("amk"));
        var device = Guid.Parse(d.GetProperty("deviceId").GetString()!);
        var sealedName = d.Hex("sealed");
        Assert.Equal(d.GetProperty("name").GetString(), DeviceNames.Open(amk, Account, device, sealedName));
        Assert.Throws<InvalidDataException>(() => DeviceNames.Open(amk, Account, Guid.CreateVersion7(), sealedName));
        Assert.Throws<InvalidDataException>(() => DeviceNames.Open(amk, Guid.CreateVersion7(), device, sealedName));

        // Sealing here opens with the same rules; the length only shows in 32-byte steps.
        var mine = DeviceNames.Seal(amk, Account, device, "Cafe\u0301 laptop");
        Assert.Equal("Café laptop", DeviceNames.Open(amk, Account, device, mine));
        Assert.Equal(DeviceNames.Seal(amk, Account, device, "a").Length, DeviceNames.Seal(amk, Account, device, new string('b', 31)).Length);
        Assert.NotEqual(DeviceNames.Seal(amk, Account, device, new string('b', 31)).Length, DeviceNames.Seal(amk, Account, device, new string('b', 32)).Length);
        mine[^1] ^= 1;
        Assert.Throws<InvalidDataException>(() => DeviceNames.Open(amk, Account, device, mine));
        Assert.Throws<ArgumentException>(() => DeviceNames.Seal(amk, Account, device, string.Empty));
        Assert.Throws<ArgumentException>(() => DeviceNames.Seal(amk, Account, device, new string('x', DeviceNames.MaxNameBytes + 1)));

        // A device that hasn't named itself yet.
        Assert.True(DeviceNames.IsPending(DeviceNames.Pending));
        Assert.Null(DeviceNames.Open(amk, Account, device, DeviceNames.Pending));
        Assert.Throws<InvalidDataException>(() => DeviceNames.Open(amk, Account, device, [2, .. sealedName[1..]]));
    }

    [Fact]
    public void Identity_public_key_matches_reference()
    {
        using var priv = SecretBytes.CopyOf(G.Hex("identityAgreementPrivate"));
        using var pair = X25519KeyPair.FromPrivateKey(priv);
        Assert.Equal(G.Hex("identityAgreementPublic"), pair.PublicKey);
    }
}
