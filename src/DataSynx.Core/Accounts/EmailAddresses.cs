using System.Text;

namespace DataSynx.Core.Accounts;

/// <summary>
/// Email-address rules shared by clients and the server (they must agree byte-for-byte, because the normalised
/// address is signed at registration). Normalisation is trim + NFC + lower-case (invariant), so uniqueness is
/// case-insensitive across the whole address.
/// </summary>
public static class EmailAddresses
{
    /// <summary>Longest accepted address (RFC 5321 path limit).</summary>
    public const int MaxLength = 254;

    /// <summary>Normalises an address, or returns null if it isn't a plausible single address.</summary>
    public static string? Normalize(string? email)
    {
        if (email is null)
        {
            return null;
        }

        var n = email.Trim().Normalize(NormalizationForm.FormC).ToLowerInvariant();
        var at = n.IndexOf('@', StringComparison.Ordinal);
        if (n.Length is < 3 or > MaxLength || at <= 0 || at != n.LastIndexOf('@') || at == n.Length - 1 ||
            n.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '<' or '>' or ',' or ';' or '"' or '(' or ')' or '[' or ']' or '\\'))
        {
            return null;
        }

        var domain = n[(at + 1)..];
        if (!domain.Contains('.', StringComparison.Ordinal) || domain.StartsWith('.') || domain.EndsWith('.') || domain.Contains("..", StringComparison.Ordinal))
        {
            return null;
        }

        return n;
    }
}
