namespace DataSynx.Keys.Tests;

public sealed class ComparisonPhraseTests
{
    [Fact]
    public void A_phrase_is_five_list_words_stable_for_a_device_and_different_for_any_other_key()
    {
        using var device = DeviceKeys.Generate();
        using var other = DeviceKeys.Generate();
        var phrase = device.ComparisonPhrase();
        var words = phrase.Split(' ');
        Assert.Equal(5, words.Length);
        Assert.All(words, w => Assert.InRange(Bip39.IndexOf(w), 0, 2047));
        Assert.Equal(phrase, DeviceKeys.ComparisonPhrase(device.Agreement.PublicKey, device.Signing.PublicKey));
        Assert.NotEqual(phrase, other.ComparisonPhrase());
        Assert.NotEqual(phrase, DeviceKeys.ComparisonPhrase(device.Signing.PublicKey, device.Agreement.PublicKey)); // order matters
        Assert.Throws<ArgumentException>(() => DeviceKeys.ComparisonPhrase(new byte[31], device.Signing.PublicKey));
    }

    [Fact]
    public void The_phrase_matches_its_published_definition()
    {
        // Fixed vector: all-zero X25519 and all-0x01 Ed25519 "public keys" (only the hashing is under test).
        var x = new byte[32];
        var e = Enumerable.Repeat((byte)1, 32).ToArray();
        var hash = DataSynx.Core.Crypto.Sha256.Hash([.. "dsx/device-approval-phrase/v1\0"u8, .. x, .. e]).AsSpan();
        var bits = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(hash);
        var expected = string.Join(' ', Enumerable.Range(0, 5).Select(i => Bip39.Word((int)((bits >> (64 - (11 * (i + 1)))) & 0x7ff))));
        Assert.Equal(expected, DeviceKeys.ComparisonPhrase(x, e));
    }
}
