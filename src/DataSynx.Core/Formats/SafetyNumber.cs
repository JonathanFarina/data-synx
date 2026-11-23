using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using DataSynx.Core.Crypto;

namespace DataSynx.Core.Formats;

/// <summary>
/// Safety numbers v1 (encryption.md §6.1, F-6.1): 60 digits two people compare (in person or on a call) to be sure each
/// has the other's real identity keys. Each side contributes 30 digits from
/// <c>SHA-256("dsx/safety-number/v1\0" ‖ accountId ‖ identityFingerprint)</c>: the first 30 bytes as six 5-byte big-endian
/// numbers, each mod 100,000 and written as 5 digits. The side with the lower account ID (bytewise) comes first, so both
/// people see the same number. Shown as 12 groups of 5.
/// </summary>
public static class SafetyNumber
{
    private static readonly byte[] Prefix = "dsx/safety-number/v1\0"u8.ToArray();

    /// <summary>The safety number between two accounts, given each one's identity fingerprint (32 bytes).</summary>
    public static string Compute(Guid accountA, ReadOnlySpan<byte> fingerprintA, Guid accountB, ReadOnlySpan<byte> fingerprintB)
    {
        if (fingerprintA.Length != 32 || fingerprintB.Length != 32)
        {
            throw new ArgumentException("Identity fingerprints are 32 bytes.");
        }

        var a = Digits(accountA, fingerprintA);
        var b = Digits(accountB, fingerprintB);
        var first = accountA.ToByteArray(bigEndian: true).AsSpan().SequenceCompareTo(accountB.ToByteArray(bigEndian: true)) <= 0;
        var all = first ? a + b : b + a;
        var groups = new StringBuilder(71);
        for (var i = 0; i < all.Length; i += 5)
        {
            if (i > 0)
            {
                groups.Append(' ');
            }

            groups.Append(all, i, 5);
        }

        return groups.ToString();
    }

    private static string Digits(Guid account, ReadOnlySpan<byte> fingerprint)
    {
        var hash = Sha256.Hash([.. Prefix, .. account.ToByteArray(bigEndian: true), .. fingerprint]);
        var bytes = hash.AsSpan();
        var digits = new StringBuilder(30);
        Span<byte> chunk = stackalloc byte[8];
        for (var i = 0; i < 6; i++)
        {
            bytes.Slice(i * 5, 5).CopyTo(chunk[3..]); // the top three bytes stay zero
            var value = BinaryPrimitives.ReadUInt64BigEndian(chunk) % 100_000;
            digits.Append(value.ToString("D5", CultureInfo.InvariantCulture));
        }

        return digits.ToString();
    }
}
