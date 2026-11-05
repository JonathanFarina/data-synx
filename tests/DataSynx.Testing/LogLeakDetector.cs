using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Testing;

namespace DataSynx.Testing;

/// <summary>
/// Log-scrubbing helper (GUARDRAILS G1.6): finds canary values and secret-shaped data in captured
/// log records: message, structured state, scopes and exceptions.
/// </summary>
public static partial class LogLeakDetector
{
    /// <summary>Creates a unique, easily searched canary value.</summary>
    public static string NewCanary(string label) => $"dsx-canary-{label}-{Guid.NewGuid():N}";

    /// <summary>Every text fragment a log record could expose to a log sink.</summary>
    public static IEnumerable<string> TextOf(FakeLogRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        yield return record.Message;
        if (record.StructuredState is { } state)
        {
            foreach (var kv in state)
            {
                yield return kv.Key;
                if (kv.Value is not null)
                {
                    yield return kv.Value;
                }
            }
        }

        foreach (var scope in record.Scopes)
        {
            if (scope?.ToString() is { } s)
            {
                yield return s;
            }
        }

        if (record.Exception is not null)
        {
            yield return record.Exception.ToString();
        }
    }

    /// <summary>Returns a description of every leak found; empty when the logs are clean.</summary>
    /// <param name="records">Captured log records.</param>
    /// <param name="canaries">Exact values that must never appear.</param>
    /// <param name="checkSecretPatterns">Also flag secret-shaped values (keys, tokens, PEM blocks).</param>
    /// <param name="checkEmails">Also flag email addresses (allowed only in audit logs).</param>
    public static IReadOnlyList<string> FindLeaks(
        IEnumerable<FakeLogRecord> records,
        IEnumerable<string> canaries,
        bool checkSecretPatterns = true,
        bool checkEmails = true)
    {
        ArgumentNullException.ThrowIfNull(records);
        var canaryList = canaries.ToList();
        var leaks = new List<string>();
        foreach (var record in records)
        {
            foreach (var text in TextOf(record))
            {
                foreach (var c in canaryList.Where(c => text.Contains(c, StringComparison.Ordinal)))
                {
                    leaks.Add($"[{record.Category}] canary '{c}' logged");
                }

                if (checkSecretPatterns && SecretPattern().Match(text) is { Success: true } m)
                {
                    leaks.Add($"[{record.Category}] secret-shaped value logged ({Describe(m)})");
                }

                if (checkEmails && Email().IsMatch(text))
                {
                    leaks.Add($"[{record.Category}] email address logged");
                }
            }
        }

        return leaks;
    }

    /// <summary>Asserts that no leaks were found, listing them if any were.</summary>
    public static void AssertNoLeaks(IEnumerable<FakeLogRecord> records, IEnumerable<string> canaries, bool checkEmails = true)
    {
        var leaks = FindLeaks(records, canaries, checkEmails: checkEmails);
        Xunit.Assert.True(leaks.Count == 0, "Sensitive data in logs:\n" + string.Join("\n", leaks));
    }

    private static string Describe(Match m) =>
        m.Groups["aws"].Success ? "AWS access key" :
        m.Groups["pem"].Success ? "PEM private key" :
        m.Groups["jwt"].Success ? "JWT" :
        m.Groups["azure"].Success ? "Azure account key" : "secret";

    [GeneratedRegex(@"(?<aws>\b(AKIA|ASIA|ABIA|ACCA)[A-Z2-7]{16}\b)|(?<pem>-----BEGIN [A-Z ]*PRIVATE KEY-----)|(?<jwt>\beyJ[A-Za-z0-9_-]{8,}\.eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,})|(?<azure>AccountKey=[A-Za-z0-9+/=]{20,})")]
    private static partial Regex SecretPattern();

    [GeneratedRegex(@"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b")]
    private static partial Regex Email();
}
