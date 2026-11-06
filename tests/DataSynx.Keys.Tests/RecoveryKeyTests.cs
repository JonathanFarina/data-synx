namespace DataSynx.Keys.Tests;

public sealed class RecoveryKeyTests
{
    [Fact]
    public void Trezor_bip39_vectors_encode_and_decode()
    {
        var count = 0;
        foreach (var v in Golden.Load("bip39-trezor-english.json").EnumerateArray())
        {
            var entropy = v.Hex("entropy");
            var words = v.Str("mnemonic");
            Assert.Equal(words, Bip39.Encode(entropy));
            Assert.Equal(entropy, Bip39.Decode(words.Split(' ').Select(Bip39.IndexOf).ToArray()));
            count++;
        }

        Assert.Equal(24, count);
    }

    [Fact]
    public void Generated_keys_round_trip_through_words()
    {
        for (var i = 0; i < 50; i++)
        {
            using var key = RecoveryKey.Generate();
            var words = key.ToWords();
            Assert.Equal(RecoveryKey.WordCount, words.Split(' ').Length);
            using var parsed = RecoveryKey.Parse(words);
            Assert.True(parsed.Entropy.FixedTimeEquals(key.Entropy.Span));
        }
    }

    [Fact]
    public void Parsing_tolerates_how_people_type()
    {
        using var key = RecoveryKey.Generate();
        var words = key.ToWords().Split(' ');
        // Mixed case, four-letter abbreviations, commas and line breaks between words.
        var typed = words.Select((w, i) => i % 3 == 0 ? w.ToUpperInvariant() : i % 3 == 1 && w.Length > 4 ? w[..4] : w);
        var text = "  " + string.Join(",\n", typed.Take(12)) + ", " + string.Join("  ", typed.Skip(12)) + "\n";
        using var parsed = RecoveryKey.Parse(text);
        Assert.True(parsed.Entropy.FixedTimeEquals(key.Entropy.Span));
    }

    [Fact]
    public void Wrong_word_count_or_unknown_word_is_rejected()
    {
        using var key = RecoveryKey.Generate();
        var words = key.ToWords().Split(' ');
        Assert.Throws<InvalidRecoveryKeyException>(() => RecoveryKey.Parse(string.Join(' ', words[..23])));
        Assert.Throws<InvalidRecoveryKeyException>(() => RecoveryKey.Parse(string.Join(' ', words.Append("abandon"))));
        words[5] = "notaword";
        Assert.Throws<InvalidRecoveryKeyException>(() => RecoveryKey.Parse(string.Join(' ', words)));
    }

    private static readonly string[] Replacements = ["abandon", "zoo", "ability", "wrist", "kitten", "orbit", "voice", "cable", "dragon", "lemon"];

    [Fact]
    public void A_mistyped_word_is_caught_by_the_checksum()
    {
        // The 8-bit checksum misses ~1 in 256 single-word mistakes, so allow at most one miss.
        using var key = RecoveryKey.Generate();
        var words = key.ToWords().Split(' ');
        var accepted = 0;
        foreach (var candidate in Replacements.Where(w => w != words[^1]))
        {
            var typo = (string[])words.Clone();
            typo[^1] = candidate;
            if (TryParse(string.Join(' ', typo)))
            {
                accepted++;
            }
        }

        Assert.True(accepted <= 1, $"{accepted} mistyped keys passed the checksum");
    }

    [Fact]
    public void Swapped_words_never_yield_the_original_key()
    {
        using var key = RecoveryKey.Generate();
        var words = key.ToWords().Split(' ');
        if (words[3] == words[4])
        {
            return;
        }

        (words[3], words[4]) = (words[4], words[3]);
        try
        {
            using var parsed = RecoveryKey.Parse(string.Join(' ', words));
            Assert.False(parsed.Entropy.FixedTimeEquals(key.Entropy.Span));
        }
        catch (InvalidRecoveryKeyException)
        {
            // Expected in ~255 of 256 cases.
        }
    }

    private static bool TryParse(string text)
    {
        try
        {
            using var _ = RecoveryKey.Parse(text);
            return true;
        }
        catch (InvalidRecoveryKeyException)
        {
            return false;
        }
    }

    [Fact]
    public void ToString_never_reveals_the_words()
    {
        using var key = RecoveryKey.Generate();
        Assert.Equal("RecoveryKey(hidden)", key.ToString());
    }
}
