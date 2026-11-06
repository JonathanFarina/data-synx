using System.Buffers.Binary;
using System.Text;
using DataSynx.Core.Crypto;
using DataSynx.Core.Transfer;

namespace DataSynx.Storage.FileSystem;

/// <summary>What a file-system ticket authorises. Everything here is signed; the request can't change it.</summary>
internal sealed record TicketGrant(bool IsUpload, StoreId Store, BlobKey Key, DateTimeOffset ExpiresAt, long Length, BlobChecksum? Checksum, ByteRange? Range);

/// <summary>
/// Stateless signed ticket tokens: <c>base64url(payload) "." base64url(HMAC-SHA256(key, label ‖ payload))</c>.
/// Any API instance with the store's signing key can verify them; nothing is kept server-side.
/// </summary>
internal static class FileSystemTicketToken
{
    private const byte Version = 1;
    private const byte Put = 1;
    private const byte Get = 2;

    private static ReadOnlySpan<byte> Label => "dsx/fs-ticket/v1\0"u8;

    public static string Create(SecretBytes signingKey, TicketGrant g)
    {
        var store = Encoding.ASCII.GetBytes(g.Store.Value);
        var key = Encoding.ASCII.GetBytes(g.Key.Value);
        using var ms = new MemoryStream();
        Span<byte> b8 = stackalloc byte[8];
        ms.WriteByte(Version);
        ms.WriteByte(g.IsUpload ? Put : Get);
        BinaryPrimitives.WriteInt64LittleEndian(b8, g.ExpiresAt.ToUnixTimeMilliseconds());
        ms.Write(b8);
        ms.WriteByte((byte)store.Length);
        ms.Write(store);
        BinaryPrimitives.WriteUInt16LittleEndian(b8, (ushort)key.Length);
        ms.Write(b8[..2]);
        ms.Write(key);
        if (g.IsUpload)
        {
            BinaryPrimitives.WriteInt64LittleEndian(b8, g.Length);
            ms.Write(b8);
            ms.Write(g.Checksum!.Sha256);
            ms.Write(g.Checksum.Md5);
        }
        else
        {
            ms.WriteByte(g.Range is null ? (byte)0 : (byte)1);
            BinaryPrimitives.WriteInt64LittleEndian(b8, g.Range?.Offset ?? 0);
            ms.Write(b8);
            BinaryPrimitives.WriteInt64LittleEndian(b8, g.Range?.Length ?? 0);
            ms.Write(b8);
        }

        var payload = ms.ToArray();
        return Base64Url(payload) + "." + Base64Url(HmacSha256.Compute(signingKey, [.. Label, .. payload]));
    }

    /// <summary>Verifies the signature and decodes; null if the token is forged, altered or malformed.</summary>
    public static TicketGrant? Verify(SecretBytes signingKey, string? token)
    {
        if (token is null || token.Length > 4096)
        {
            return null;
        }

        var dot = token.IndexOf('.', StringComparison.Ordinal);
        if (dot <= 0 || !TryBase64Url(token[..dot], out var payload) || !TryBase64Url(token[(dot + 1)..], out var mac) ||
            !HmacSha256.Verify(signingKey, [.. Label, .. payload], mac))
        {
            return null;
        }

        try
        {
            var p = payload.AsSpan();
            if (p[0] != Version || p[1] is not (Put or Get))
            {
                return null;
            }

            var isUpload = p[1] == Put;
            var expires = DateTimeOffset.FromUnixTimeMilliseconds(BinaryPrimitives.ReadInt64LittleEndian(p[2..]));
            var storeLen = p[10];
            var store = new StoreId(Encoding.ASCII.GetString(p.Slice(11, storeLen)));
            var at = 11 + storeLen;
            var keyLen = BinaryPrimitives.ReadUInt16LittleEndian(p[at..]);
            var key = new BlobKey(Encoding.ASCII.GetString(p.Slice(at + 2, keyLen)));
            at += 2 + keyLen;
            if (isUpload)
            {
                var length = BinaryPrimitives.ReadInt64LittleEndian(p[at..]);
                var checksum = new BlobChecksum(p.Slice(at + 8, 32).ToArray(), p.Slice(at + 40, 16).ToArray());
                return at + 56 == p.Length ? new TicketGrant(true, store, key, expires, length, checksum, null) : null;
            }

            var hasRange = p[at] == 1;
            var offset = BinaryPrimitives.ReadInt64LittleEndian(p[(at + 1)..]);
            var len = BinaryPrimitives.ReadInt64LittleEndian(p[(at + 9)..]);
            return at + 17 == p.Length ? new TicketGrant(false, store, key, expires, 0, null, hasRange ? new ByteRange(offset, len) : null) : null;
        }
        catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException)
        {
            return null;
        }
    }

    private static string Base64Url(ReadOnlySpan<byte> b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool TryBase64Url(string s, out byte[] bytes)
    {
        bytes = [];
        if (s.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
        {
            return false;
        }

        var padded = s.Replace('-', '+').Replace('_', '/') + new string('=', (4 - (s.Length % 4)) % 4);
        try
        {
            bytes = Convert.FromBase64String(padded);

            // Only the canonical spelling: spare bits in the last character must be zero.
            return Base64Url(bytes) == s;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
