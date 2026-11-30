using System.Globalization;

namespace DataSynx.Api.Nodes;

/// <summary>
/// Change-feed cursors (F-9.6). <c>c2.&lt;position&gt;.&lt;fingerprint&gt;[.&lt;since&gt;]</c>: the fingerprint names the journal
/// entry at that position, so a cursor from a history the server no longer has (the database was restored from a
/// backup, even if commits since have reused the position) is recognised as rewound, not silently resumed. Older
/// <c>c1.&lt;position&gt;[.&lt;since&gt;]</c> cursors still parse, without a fingerprint. Opaque to clients.
/// </summary>
public static class NamespaceCursor
{
    /// <summary>A cursor at <paramref name="seq"/>, whose journal entry has <paramref name="fingerprint"/>; with a paging run's start.</summary>
    public static string Format(long seq, string fingerprint, long? since = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(fingerprint);
        return since is { } s && s < seq
            ? FormattableString.Invariant($"c2.{seq}.{fingerprint}.{s}")
            : FormattableString.Invariant($"c2.{seq}.{fingerprint}");
    }

    /// <summary>Parses a cursor; <paramref name="fingerprint"/> is null for an older one that has none.</summary>
    public static bool TryParse(string? cursor, out long seq, out long since, out string? fingerprint)
    {
        seq = since = 0;
        fingerprint = null;
        var parts = (cursor ?? string.Empty).Split('.');
        static bool Num(string s, out long v) => long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out v);
        switch (parts)
        {
            case ["c1", var p] when Num(p, out seq):
                since = seq;
                return true;
            case ["c1", var p, var s] when Num(p, out seq) && Num(s, out since) && since <= seq:
                return true;
            case ["c2", var p, var f] when Num(p, out seq) && IsFingerprint(f):
                since = seq;
                fingerprint = f;
                return true;
            case ["c2", var p, var f, var s] when Num(p, out seq) && IsFingerprint(f) && Num(s, out since) && since <= seq:
                fingerprint = f;
                return true;
            default:
                seq = since = 0;
                return false;
        }
    }

    /// <summary>
    /// The fingerprint of a journal entry: when it was written (microseconds, as the database keeps it) and the end of its
    /// node's ID (node IDs are UUIDv7, whose start is a timestamp; the end is random).
    /// </summary>
    public static string Fingerprint(DateTimeOffset at, Guid nodeId) =>
        FormattableString.Invariant($"{(at.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / 10:x}-{nodeId.ToString("N")[24..]}");

    /// <summary>The fingerprint of position 0 (before any entry), which every history shares.</summary>
    public const string Origin = "0";

    private static bool IsFingerprint(string f) =>
        f.Length is > 0 and <= 40 && f.All(c => char.IsAsciiHexDigitLower(c) || c is '-' || char.IsAsciiDigit(c));
}
