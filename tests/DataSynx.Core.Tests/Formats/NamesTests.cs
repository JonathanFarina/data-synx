using System.Globalization;
using System.Text;
using System.Text.Json;
using DataSynx.Core.Crypto;
using DataSynx.Core.Formats;
using DataSynx.Core.Text;

namespace DataSynx.Core.Tests.Formats;

public sealed class NamesTests
{
    private static readonly JsonElement Golden =
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "golden", "names-v1.json"))).RootElement;

    private static readonly Guid Parent = Guid.Parse("018f2c1e-0000-7000-8000-00000000f001");
    private static readonly Guid Node = Guid.Parse("018f2c1e-0000-7000-8000-00000000a001");

    private static SecretBytes Key(string p) => SecretBytes.CopyOf(Convert.FromHexString(Golden.GetProperty(p).GetString()!));

    private static IEnumerable<JsonElement> GoldenNames => Golden.GetProperty("names").EnumerateArray();

    public static TheoryData<string> NameLabels()
    {
        var d = new TheoryData<string>();
        foreach (var n in GoldenNames)
        {
            d.Add(n.GetProperty("label").GetString()!);
        }

        return d;
    }

    private static JsonElement Name(string label) => GoldenNames.Single(n => n.GetProperty("label").GetString() == label);

    [Theory]
    [MemberData(nameof(NameLabels))]
    public void Sealed_names_match_the_reference_byte_for_byte(string label)
    {
        var c = Name(label);
        using var key = Key("nameKey");
        var node = Guid.Parse(c.GetProperty("nodeId").GetString()!);
        var parent = Guid.Parse(c.GetProperty("parentId").GetString()!);
        var expected = Convert.FromHexString(c.GetProperty("sealed").GetString()!);
        var actual = EncryptedName.SealWithNonce(key, node, parent, c.GetProperty("name").GetString()!, Convert.FromHexString(c.GetProperty("nonce").GetString()!));
        Assert.Equal(expected, actual);
        Assert.Equal(c.GetProperty("nfc").GetString(), EncryptedName.Open(key, node, parent, expected));
    }

    [Theory]
    [MemberData(nameof(NameLabels))]
    public void Name_index_matches_the_reference(string label)
    {
        var c = Name(label);
        using var key = Key("nameIndexKey");
        var name = c.GetProperty("name").GetString()!;
        Assert.Equal(c.GetProperty("indexForm").GetString(), NodeNames.IndexForm(name));
        Assert.Equal(Convert.FromHexString(c.GetProperty("index").GetString()!), EncryptedName.Index(key, name));
    }

    [Fact]
    public void Case_insensitive_collisions_match_the_reference()
    {
        // Covers the PLAN's cases: NFC/NFD, Turkish ı/İ (locale-independent; ı = i = I, İ distinct),
        // ß = SS = ẞ, final sigma, Kelvin sign, ligatures, emoji, astral-plane case pairs.
        using var key = Key("nameIndexKey");
        foreach (var p in Golden.GetProperty("indexPairs").EnumerateArray())
        {
            var a = p.GetProperty("a").GetString()!;
            var b = p.GetProperty("b").GetString()!;
            var same = p.GetProperty("same").GetBoolean();
            Assert.True(same == (NodeNames.IndexForm(a) == NodeNames.IndexForm(b)), $"{a} vs {b}: expected same={same}");
            Assert.True(same == EncryptedName.Index(key, a).AsSpan().SequenceEqual(EncryptedName.Index(key, b)), $"index {a} vs {b}");
        }
    }

    [Fact]
    public void Index_is_at_least_as_broad_as_simple_upper_casing()
    {
        // Some file systems (NTFS) treat names as equal when their upper-case forms match. Check every
        // assigned code point against .NET's own (ICU/NLS) casing data: x and upper(x) must share an
        // index form. .NET's invariant casing skips Turkish ı/İ; those are pinned by the golden pairs.
        // If a future runtime's Unicode adds case pairs, this fails: regenerate the (additive) table.
        var failures = new List<string>();
        for (var cp = 1; cp <= 0x10FFFF; cp++)
        {
            if (cp is >= 0xD800 and <= 0xDFFF || cp == '/' || CharUnicodeInfo.GetUnicodeCategory(cp) == UnicodeCategory.OtherNotAssigned)
            {
                continue;
            }

            var s = "x" + char.ConvertFromUtf32(cp);
            var upper = s.ToUpperInvariant();
            if (upper != s && NodeNames.IndexForm(s) != NodeNames.IndexForm(upper))
            {
                failures.Add($"U+{cp:X4}");
            }
        }

        Assert.Empty(failures);
    }

    [Fact]
    public void Case_fold_table_is_frozen()
    {
        // Name-index v1 depends on this exact table (scripts/gen-casefold-table.py, Unicode 18.0).
        // Unicode only ever adds fold mappings for newly encoded characters, which is safe to adopt;
        // any other change would make old and new clients disagree, so it needs name-index v2.
        using var s = typeof(NodeNames).Assembly.GetManifestResourceStream("DataSynx.Core.Text.casefold-v1.txt")!;
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        var lines = Encoding.UTF8.GetString(ms.ToArray()).ReplaceLineEndings("\n").Split('\n').Where(l => l.Length > 0 && l[0] != '#').ToArray();
        Assert.Equal(1607, lines.Length);
        Assert.Equal("72fa3e4511caec1f9820c11f185476afc5eaa60f1968295468c87e281bf8d5cb", Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines)))));
    }

    [Theory]
    [InlineData("a", 32)]
    [InlineData("1234567890123456789012345678901", 32)]
    [InlineData("12345678901234567890123456789012", 64)]
    public void Sealed_length_reveals_only_a_32_byte_bucket(string name, int padded)
    {
        using var key = SecretBytes.Random(32);
        Assert.Equal(1 + padded + Aes256Gcm.Overhead, EncryptedName.Seal(key, Node, Parent, name).Length);
    }

    [Fact]
    public void Longest_name_fits_and_longer_is_rejected()
    {
        using var key = SecretBytes.Random(32);
        var max = new string('x', 255);
        var s = EncryptedName.Seal(key, Node, Parent, max);
        Assert.Equal(EncryptedName.MaxSealedSize, s.Length);
        Assert.Equal(max, EncryptedName.Open(key, Node, Parent, s));
        Assert.Throws<ArgumentException>(() => EncryptedName.Seal(key, Node, Parent, new string('x', 256)));
        Assert.Throws<ArgumentException>(() => EncryptedName.Seal(key, Node, Parent, new string('é', 128)));
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("a\0b")]
    public void Invalid_names_are_rejected(string name)
    {
        using var key = SecretBytes.Random(32);
        Assert.Throws<ArgumentException>(() => NodeNames.Normalize(name));
        Assert.Throws<ArgumentException>(() => EncryptedName.Seal(key, Node, Parent, name));
    }

    [Fact]
    public void Unpaired_surrogates_are_rejected()
    {
        // Built at run time: test-case serialisation would replace a lone surrogate with U+FFFD.
        foreach (var name in new[] { "bad" + '\uD800' + "x", "x" + '\uDC00', "\uD83D" })
        {
            Assert.Throws<ArgumentException>(() => NodeNames.Normalize(name));
        }
    }

    [Theory]
    [InlineData("con")]
    [InlineData("a:b")]
    [InlineData("trailing. ")]
    [InlineData("...")]
    public void Names_only_illegal_on_Windows_are_allowed(string name) => Assert.Equal(name, NodeNames.Normalize(name));

    [Fact]
    public void Names_are_bound_to_node_parent_and_key()
    {
        using var key = SecretBytes.Random(32);
        using var other = SecretBytes.Random(32);
        var s = EncryptedName.Seal(key, Node, Parent, "secret plan.docx");
        Assert.Equal("secret plan.docx", EncryptedName.Open(key, Node, Parent, s));
        Assert.Throws<InvalidDataException>(() => EncryptedName.Open(key, Guid.NewGuid(), Parent, s)); // moved to another node
        Assert.Throws<InvalidDataException>(() => EncryptedName.Open(key, Node, Guid.NewGuid(), s)); // moved to another folder
        Assert.Throws<InvalidDataException>(() => EncryptedName.Open(key, Parent, Node, s)); // IDs swapped
        Assert.Throws<InvalidDataException>(() => EncryptedName.Open(other, Node, Parent, s));
        for (var i = 0; i < s.Length; i++)
        {
            var t = (byte[])s.Clone();
            t[i] ^= 0x01;
            Assert.Throws<InvalidDataException>(() => EncryptedName.Open(key, Node, Parent, t));
        }

        Assert.Throws<InvalidDataException>(() => EncryptedName.Open(key, Node, Parent, s.AsSpan(0, s.Length - 32)));
        Assert.Throws<InvalidDataException>(() => EncryptedName.Open(key, Node, Parent, []));
    }

    [Fact]
    public void Open_rejects_authentic_but_malformed_plaintext()
    {
        // Ciphertexts a buggy or hostile key holder could produce: bad padding, bad UTF-8, non-NFC.
        using var key = SecretBytes.Random(32);
        byte[] Raw(byte[] plain)
        {
            var aad = (byte[])[.. "dsx/name/v1\0"u8, 1, .. Id(Node), .. Id(Parent)];
            var s = new byte[1 + plain.Length + Aes256Gcm.Overhead];
            s[0] = 1;
            Aes256Gcm.Seal(key, plain, aad, s.AsSpan(1));
            return s;
        }

        byte[] Padded(byte[] u)
        {
            var p = new byte[((u.Length / 32) + 1) * 32];
            u.CopyTo(p, 0);
            p[u.Length] = 0x80;
            return p;
        }

        Assert.Equal("ok", EncryptedName.Open(key, Node, Parent, Raw(Padded("ok"u8.ToArray()))));
        Assert.Throws<InvalidDataException>(() => EncryptedName.Open(key, Node, Parent, Raw(new byte[32]))); // no marker
        var junk = Padded("ok"u8.ToArray());
        junk[31] = 7;
        Assert.Throws<InvalidDataException>(() => EncryptedName.Open(key, Node, Parent, Raw(junk))); // non-zero padding
        Assert.Throws<InvalidDataException>(() => EncryptedName.Open(key, Node, Parent, Raw(Padded([0xC3, 0x28])))); // bad UTF-8
        Assert.Throws<InvalidDataException>(() => EncryptedName.Open(key, Node, Parent, Raw(Padded(Encoding.UTF8.GetBytes("Café"))))); // NFD
        Assert.Throws<InvalidDataException>(() => EncryptedName.Open(key, Node, Parent, Raw(Padded("a/b"u8.ToArray()))));
        var tooMuchPad = new byte[64];
        "ok"u8.CopyTo(tooMuchPad);
        tooMuchPad[2] = 0x80;
        Assert.Throws<InvalidDataException>(() => EncryptedName.Open(key, Node, Parent, Raw(tooMuchPad))); // a whole extra block of padding
    }

    private static byte[] Id(Guid g)
    {
        var b = new byte[16];
        Assert.True(g.TryWriteBytes(b, bigEndian: true, out _));
        return b;
    }
}
