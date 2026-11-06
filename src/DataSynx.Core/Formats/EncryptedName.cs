using System.Text;
using DataSynx.Core.Crypto;
using DataSynx.Core.Text;

namespace DataSynx.Core.Formats;

/// <summary>
/// Encrypted file and folder names v1 (encryption.md §4.4). The name is NFC-normalised, padded to a
/// multiple of 32 bytes (so ciphertext length reveals only a coarse length bucket), and sealed with
/// the parent folder's NameKey. The AAD binds the node and its parent, so the server can't move an
/// encrypted name onto another node or into another folder.
/// </summary>
public static class EncryptedName
{
    /// <summary>Format version.</summary>
    public const byte Version = 1;

    /// <summary>Padding block size.</summary>
    public const int PadBlock = 32;

    /// <summary>Largest sealed name (255-byte name padded to 256).</summary>
    public const int MaxSealedSize = 1 + Aes256Gcm.Overhead + 256;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Encrypts <paramref name="name"/> for node <paramref name="nodeId"/> in folder <paramref name="parentId"/>.</summary>
    /// <exception cref="ArgumentException">The name is not valid (see <see cref="NodeNames.Normalize"/>).</exception>
    public static byte[] Seal(SecretBytes nameKey, Guid nodeId, Guid parentId, string name)
    {
        var plain = Pad(name);
        var sealedName = new byte[1 + plain.Length + Aes256Gcm.Overhead];
        sealedName[0] = Version;
        Aes256Gcm.Seal(nameKey, plain, Aad(nodeId, parentId), sealedName.AsSpan(1));
        return sealedName;
    }

    /// <summary>Test vectors only: seal with a fixed nonce.</summary>
    internal static byte[] SealWithNonce(SecretBytes nameKey, Guid nodeId, Guid parentId, string name, ReadOnlySpan<byte> nonce)
    {
        var plain = Pad(name);
        var sealedName = new byte[1 + plain.Length + Aes256Gcm.Overhead];
        sealedName[0] = Version;
        nonce.CopyTo(sealedName.AsSpan(1));
        Aes256Gcm.SealWithNonce(nameKey, nonce, plain, Aad(nodeId, parentId), sealedName.AsSpan(1 + Aes256Gcm.NonceSize, plain.Length), sealedName.AsSpan(1 + Aes256Gcm.NonceSize + plain.Length));
        return sealedName;
    }

    /// <summary>Decrypts a name.</summary>
    /// <exception cref="InvalidDataException">Wrong key, node or parent, tampered, or malformed.</exception>
    public static string Open(SecretBytes nameKey, Guid nodeId, Guid parentId, ReadOnlySpan<byte> sealedName)
    {
        var bodyLength = sealedName.Length - 1 - Aes256Gcm.Overhead;
        if (sealedName.Length > MaxSealedSize || bodyLength < PadBlock || bodyLength % PadBlock != 0 || sealedName[0] != Version)
        {
            throw new InvalidDataException("Not a v1 encrypted name.");
        }

        var plain = new byte[bodyLength];
        if (!Aes256Gcm.TryOpen(nameKey, sealedName[1..], Aad(nodeId, parentId), plain, out _))
        {
            throw new InvalidDataException("Name failed authentication (wrong key, node or folder, or tampered).");
        }

        var end = Array.LastIndexOf(plain, (byte)0x80);
        if (end < 1 || plain.AsSpan(end + 1).ContainsAnyExcept((byte)0) || plain.Length - end > PadBlock)
        {
            throw new InvalidDataException("Name padding is invalid.");
        }

        string name;
        try
        {
            name = StrictUtf8.GetString(plain, 0, end);
        }
        catch (DecoderFallbackException e)
        {
            throw new InvalidDataException("Name is not valid UTF-8.", e);
        }

        if (!NodeNames.IsNormalized(name))
        {
            throw new InvalidDataException("Name is not a valid normalised name.");
        }

        return name;
    }

    /// <summary>
    /// The name-index value the server uses to enforce case-insensitive uniqueness within a folder
    /// without seeing names: HMAC-SHA256(NameIndexKey, UTF-8(<see cref="NodeNames.IndexForm"/>(name))).
    /// </summary>
    public static byte[] Index(SecretBytes nameIndexKey, string name) =>
        HmacSha256.Compute(nameIndexKey, Encoding.UTF8.GetBytes(NodeNames.IndexForm(name)));

    private static byte[] Pad(string name)
    {
        var utf8 = Encoding.UTF8.GetBytes(NodeNames.Normalize(name));
        var padded = new byte[((utf8.Length / PadBlock) + 1) * PadBlock];
        utf8.CopyTo(padded, 0);
        padded[utf8.Length] = 0x80;
        return padded;
    }

    private static byte[] Aad(Guid nodeId, Guid parentId)
    {
        var aad = new byte["dsx/name/v1\0"u8.Length + 1 + 32];
        "dsx/name/v1\0"u8.CopyTo(aad);
        var p = "dsx/name/v1\0"u8.Length;
        aad[p] = Version;
        ManifestFormat.Id(nodeId).CopyTo(aad, p + 1);
        ManifestFormat.Id(parentId).CopyTo(aad, p + 17);
        return aad;
    }
}
