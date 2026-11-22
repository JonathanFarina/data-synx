using System.Text;
using DataSynx.Core.Crypto;

namespace DataSynx.Keys;

/// <summary>
/// Device names, sealed so only the account's own devices can read them (encryption.md §4.6). Seal v1:
/// <c>version(1) ‖ nonce(12) ‖ ciphertext ‖ tag(16)</c> with AES-256-GCM. Key = <c>HKDF(AMK, "dsx/device/name/v1", context =
/// accountId)</c>; AAD = <c>version ‖ "dsx/device/name/v1" ‖ 0x00 ‖ accountId ‖ deviceId</c>, so a name can't be moved to
/// another device or account. The plaintext is the NFC name in UTF-8 (1–255 bytes), then <c>0x80</c>, then zeros to a
/// multiple of 32 bytes, so the length shows only roughly.
/// </summary>
/// <remarks>
/// Signing in needs a name before the account master key is known, so a new device first registers
/// <see cref="Pending"/> (a single <c>0x00</c> byte) and seals its name once it has unlocked the account
/// (<c>DeviceService.RenameDevice</c>). Readers show a pending name as an unnamed device.
/// </remarks>
public static class DeviceNames
{
    /// <summary>The seal's format version.</summary>
    public const byte Version = 1;

    /// <summary>The longest name, in UTF-8 bytes.</summary>
    public const int MaxNameBytes = 255;

    private const int PadBlock = 32;
    private static readonly byte[] Label = "dsx/device/name/v1\0"u8.ToArray();

    /// <summary>What a new device registers until it has sealed its name.</summary>
    public static byte[] Pending => [0];

    /// <summary>Whether a sealed name is <see cref="Pending"/>.</summary>
    public static bool IsPending(ReadOnlySpan<byte> sealedName) => sealedName is [0];

    internal static byte[] Seal(SecretBytes amk, Guid accountId, Guid deviceId, string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var utf8 = Encoding.UTF8.GetBytes(name.Normalize(NormalizationForm.FormC));
        if (utf8.Length is 0 or > MaxNameBytes)
        {
            throw new ArgumentException($"A device name is 1–{MaxNameBytes} bytes of UTF-8.", nameof(name));
        }

        var padded = new byte[((utf8.Length / PadBlock) + 1) * PadBlock];
        utf8.CopyTo(padded, 0);
        padded[utf8.Length] = 0x80;
        using var key = Hkdf.DeriveKey(amk, [], KdfLabels.DeviceName, Ids.Bytes(accountId));
        var output = new byte[1 + padded.Length + Aes256Gcm.Overhead];
        output[0] = Version;
        Aes256Gcm.Seal(key, padded, Aad(accountId, deviceId), output.AsSpan(1));
        return output;
    }

    internal static string? Open(SecretBytes amk, Guid accountId, Guid deviceId, ReadOnlySpan<byte> sealedName)
    {
        if (IsPending(sealedName))
        {
            return null;
        }

        if (sealedName.Length < 1 + PadBlock + Aes256Gcm.Overhead || sealedName[0] != Version)
        {
            throw new InvalidDataException("Unrecognised device-name format.");
        }

        using var key = Hkdf.DeriveKey(amk, [], KdfLabels.DeviceName, Ids.Bytes(accountId));
        var padded = new byte[sealedName.Length - 1 - Aes256Gcm.Overhead];
        if (!Aes256Gcm.TryOpen(key, sealedName[1..], Aad(accountId, deviceId), padded, out var written))
        {
            throw new InvalidDataException("The device name failed authentication (another device or account, or tampered).");
        }

        var end = padded.AsSpan(0, written).LastIndexOf((byte)0x80);
        if (end <= 0 || padded.AsSpan(end + 1, written - end - 1).ContainsAnyExcept((byte)0))
        {
            throw new InvalidDataException("The device name's padding is invalid.");
        }

        return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(padded, 0, end);
    }

    private static byte[] Aad(Guid accountId, Guid deviceId) => [Version, .. Label, .. Ids.Bytes(accountId), .. Ids.Bytes(deviceId)];
}
