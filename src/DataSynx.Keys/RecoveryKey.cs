using System.Reflection;
using DataSynx.Core.Crypto;

namespace DataSynx.Keys;

/// <summary>
/// The account recovery key: 256 random bits shown to the user once as 24 BIP39 English words
/// (with BIP39's 8-bit SHA-256 checksum, which catches typos). It unwraps the AMK when the password
/// is lost (docs/architecture/encryption.md §2, §5).
/// </summary>
public sealed class RecoveryKey : IDisposable
{
    /// <summary>Entropy size in bytes.</summary>
    public const int Size = 32;

    /// <summary>Number of words.</summary>
    public const int WordCount = 24;

    private RecoveryKey(SecretBytes entropy) => Entropy = entropy;

    /// <summary>The raw 256-bit key.</summary>
    internal SecretBytes Entropy { get; }

    /// <summary>Generates a new random recovery key.</summary>
    public static RecoveryKey Generate() => new(SecretBytes.Random(Size));

    /// <summary>Creates a recovery key from raw entropy (tests and import).</summary>
    internal static RecoveryKey FromEntropy(ReadOnlySpan<byte> entropy)
    {
        if (entropy.Length != Size)
        {
            throw new ArgumentException($"Recovery keys are {Size} bytes.", nameof(entropy));
        }

        return new(SecretBytes.CopyOf(entropy));
    }

    /// <summary>
    /// Parses the 24 words as typed by a person: any case, any whitespace or punctuation between words,
    /// and each word may be abbreviated to its first four letters (unique in the BIP39 list).
    /// </summary>
    /// <exception cref="InvalidRecoveryKeyException">Wrong number of words, unknown word, or bad checksum.</exception>
    public static RecoveryKey Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var words = text.Split((char[])[' ', '\t', '\r', '\n', ',', '.', ';', '-'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length != WordCount)
        {
            throw new InvalidRecoveryKeyException($"A recovery key has {WordCount} words; {words.Length} were given.");
        }

        var indexes = new int[WordCount];
        for (var i = 0; i < WordCount; i++)
        {
            indexes[i] = Bip39.IndexOf(words[i]);
            if (indexes[i] < 0)
            {
                throw new InvalidRecoveryKeyException($"Word {i + 1} is not a recovery-key word.");
            }
        }

        var entropy = Bip39.Decode(indexes);
        try
        {
            return FromEntropy(entropy);
        }
        finally
        {
            Array.Clear(entropy);
        }
    }

    /// <summary>The 24 words, space-separated (show once to the user; never log).</summary>
    public string ToWords() => Bip39.Encode(Entropy.Span);

    /// <summary>KEK that wraps the AMK for this account (HKDF, label <c>dsx/rkek/v1</c>, context = account ID).</summary>
    internal SecretBytes DeriveKek(Guid accountId) => Hkdf.DeriveKey(Entropy, [], KdfLabels.RecoveryKek, Ids.Bytes(accountId));

    /// <summary>Never reveals the words.</summary>
    public override string ToString() => "RecoveryKey(hidden)";

    /// <inheritdoc />
    public void Dispose() => Entropy.Dispose();
}

/// <summary>BIP39 English mnemonic encoding of entropy (encoding only; no seed derivation).</summary>
internal static class Bip39
{
    private static readonly string[] Words = LoadWords();
    private static readonly Dictionary<string, int> ByWord = Words.Select((w, i) => (w, i)).ToDictionary(x => x.w, x => x.i, StringComparer.Ordinal);
    private static readonly Dictionary<string, int> ByPrefix = Words.Select((w, i) => (p: w.Length > 4 ? w[..4] : w, i)).ToDictionary(x => x.p, x => x.i, StringComparer.Ordinal);

    /// <summary>The word at <paramref name="index"/> (0–2047).</summary>
    public static string Word(int index) => Words[index];

    public static int IndexOf(string word)
    {
        var w = word.Trim().ToLowerInvariant();
        if (ByWord.TryGetValue(w, out var i))
        {
            return i;
        }

        return w.Length == 4 && ByPrefix.TryGetValue(w, out i) ? i : -1;
    }

    /// <summary>Encodes 16–32 bytes (multiple of 4) as words.</summary>
    public static string Encode(ReadOnlySpan<byte> entropy)
    {
        if (entropy.Length is < 16 or > 32 || entropy.Length % 4 != 0)
        {
            throw new ArgumentException("BIP39 entropy must be 16–32 bytes, a multiple of 4.", nameof(entropy));
        }

        var checksumBits = entropy.Length / 4;
        var totalBits = (entropy.Length * 8) + checksumBits;
        var checksum = Sha256.Hash(entropy).AsSpan()[0];
        var words = new string[totalBits / 11];
        for (var w = 0; w < words.Length; w++)
        {
            var index = 0;
            for (var b = 0; b < 11; b++)
            {
                index = (index << 1) | Bit(entropy, checksum, (w * 11) + b);
            }

            words[w] = Words[index];
        }

        return string.Join(' ', words);
    }

    /// <summary>Decodes word indexes back to entropy, verifying the checksum.</summary>
    public static byte[] Decode(IReadOnlyList<int> indexes)
    {
        var totalBits = indexes.Count * 11;
        if (indexes.Count is < 12 or > 24 || indexes.Count % 3 != 0)
        {
            throw new InvalidRecoveryKeyException("Invalid number of words.");
        }

        var entropyBytes = totalBits * 32 / 33 / 8;
        var checksumBits = totalBits - (entropyBytes * 8);
        var entropy = new byte[entropyBytes];
        var checksum = 0;
        for (var bit = 0; bit < totalBits; bit++)
        {
            var value = (indexes[bit / 11] >> (10 - (bit % 11))) & 1;
            if (bit < entropyBytes * 8)
            {
                entropy[bit / 8] |= (byte)(value << (7 - (bit % 8)));
            }
            else
            {
                checksum = (checksum << 1) | value;
            }
        }

        var expected = Sha256.Hash(entropy).AsSpan()[0] >> (8 - checksumBits);
        if (checksum != expected)
        {
            Array.Clear(entropy);
            throw new InvalidRecoveryKeyException("The recovery key's checksum doesn't match: check for a mistyped word.");
        }

        return entropy;
    }

    private static int Bit(ReadOnlySpan<byte> entropy, byte checksum, int bit) =>
        bit < entropy.Length * 8
            ? (entropy[bit / 8] >> (7 - (bit % 8))) & 1
            : (checksum >> (7 - (bit - (entropy.Length * 8)))) & 1;

    private static string[] LoadWords()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("DataSynx.Keys.bip39-english.txt")
            ?? throw new InvalidOperationException("BIP39 word list resource missing.");
        using var reader = new StreamReader(stream);
        var words = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length != 2048)
        {
            throw new InvalidOperationException("BIP39 word list must have 2048 words.");
        }

        return words;
    }
}
