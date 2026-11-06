using System.Globalization;
using System.Reflection;
using System.Text;

namespace DataSynx.Core.Text;

/// <summary>
/// Rules for file and folder names (encryption.md §4.4). Names are stored in Unicode NFC, so a name
/// typed on macOS (often NFD) and on Windows (usually NFC) is the same name. Uniqueness within a
/// folder is case-insensitive using full Unicode case folding, so two names that would collide on a
/// case-insensitive file system (macOS APFS, Windows NTFS) can't both exist.
/// </summary>
public static class NodeNames
{
    /// <summary>Longest name, in UTF-8 bytes after NFC.</summary>
    public const int MaxUtf8Bytes = 255;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Lazy<Dictionary<int, string>> FoldTable = new(LoadFoldTable);

    /// <summary>
    /// Validates a name and returns its NFC form. Rejects empty names, "." and "..", names containing
    /// '/' or NUL, unpaired surrogates, and names over 255 UTF-8 bytes. Characters that are only
    /// illegal on Windows are allowed here; the Windows agent maps them (PLAN Phase 5).
    /// </summary>
    /// <exception cref="ArgumentException">The name is not valid.</exception>
    public static string Normalize(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        string nfc;
        try
        {
            nfc = name.Normalize(NormalizationForm.FormC);
            _ = StrictUtf8.GetByteCount(nfc);
        }
        catch (ArgumentException e)
        {
            throw new ArgumentException("Name contains invalid Unicode.", nameof(name), e);
        }

        if (nfc.Length == 0 || nfc is "." or ".." || nfc.Contains('/', StringComparison.Ordinal) || nfc.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException("Name must not be empty, '.' or '..', or contain '/' or NUL.", nameof(name));
        }

        if (Encoding.UTF8.GetByteCount(nfc) > MaxUtf8Bytes)
        {
            throw new ArgumentException($"Name is longer than {MaxUtf8Bytes} UTF-8 bytes.", nameof(name));
        }

        return nfc;
    }

    /// <summary>Whether a decoded name is exactly what <see cref="Normalize"/> would produce.</summary>
    public static bool IsNormalized(string name)
    {
        try
        {
            return Normalize(name) == name;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// The form used for the case-insensitive name index: NFC(fullCaseFold(NFC(name))), using the
    /// frozen table <c>casefold-v1.txt</c>: Unicode 15.1 statuses C + F, locale-independent, plus
    /// dotless ı → i, because ı upper-cases to I and some file systems compare by upper-casing.
    /// Capital İ stays distinct.
    /// </summary>
    public static string IndexForm(string name)
    {
        var nfc = Normalize(name);
        var table = FoldTable.Value;
        var sb = new StringBuilder(nfc.Length);
        foreach (var rune in nfc.EnumerateRunes())
        {
            if (table.TryGetValue(rune.Value, out var folded))
            {
                sb.Append(folded);
            }
            else
            {
                sb.Append(rune.ToString());
            }
        }

        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    private static Dictionary<int, string> LoadFoldTable()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("DataSynx.Core.Text.casefold-v1.txt")
            ?? throw new InvalidOperationException("Case-folding table missing.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var table = new Dictionary<int, string>();
        while (reader.ReadLine() is { } line)
        {
            // ReadLine already strips "\r\n", so a CRLF checkout parses the same.
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            var parts = line.Split(';');
            var from = int.Parse(parts[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            var to = new StringBuilder();
            foreach (var cp in parts[1].Split(' '))
            {
                to.Append(char.ConvertFromUtf32(int.Parse(cp, NumberStyles.HexNumber, CultureInfo.InvariantCulture)));
            }

            table.Add(from, to.ToString());
        }

        return table;
    }
}
