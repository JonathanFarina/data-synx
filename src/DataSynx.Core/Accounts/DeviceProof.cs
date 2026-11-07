using System.Buffers.Binary;
using DataSynx.Core.Crypto;

namespace DataSynx.Core.Accounts;

/// <summary>
/// Signatures by a device's own Ed25519 key that bind sessions to the device (device-bound tokens, F-3.3). The private
/// key never leaves the device's keychain, so a stolen refresh token is useless on its own.
/// <list type="bullet">
/// <item><b>Login:</b> <c>"dsx/login/v1\0" ‖ UTF-8(normalised email) ‖ 0x00 ‖ deviceId ‖ device X25519 public ‖ device Ed25519 public ‖ timestamp</c>.
/// Proves the device holds the key it registers.</item>
/// <item><b>Refresh:</b> <c>"dsx/refresh/v1\0" ‖ SHA-256(refresh token) ‖ deviceId ‖ timestamp</c>.</item>
/// </list>
/// IDs are 16-byte big-endian UUIDs; the timestamp is Unix seconds as a big-endian int64, checked by the server
/// against its clock within a small skew, so a captured proof soon stops working.
/// </summary>
public static class DeviceProof
{
    /// <summary>The login message.</summary>
    public static byte[] LoginMessage(string normalizedEmail, Guid deviceId, ReadOnlySpan<byte> x25519Public, ReadOnlySpan<byte> ed25519Public, long unixSeconds)
    {
        ArgumentNullException.ThrowIfNull(normalizedEmail);
        return
        [
            .. "dsx/login/v1\0"u8,
            .. System.Text.Encoding.UTF8.GetBytes(normalizedEmail),
            0,
            .. Id(deviceId),
            .. x25519Public,
            .. ed25519Public,
            .. Time(unixSeconds),
        ];
    }

    /// <summary>The refresh message (the token itself is hashed, so the message never contains it).</summary>
    public static byte[] RefreshMessage(string refreshToken, Guid deviceId, long unixSeconds)
    {
        ArgumentNullException.ThrowIfNull(refreshToken);
        return
        [
            .. "dsx/refresh/v1\0"u8,
            .. Sha256.Hash(System.Text.Encoding.UTF8.GetBytes(refreshToken)).AsSpan(),
            .. Id(deviceId),
            .. Time(unixSeconds),
        ];
    }

    /// <summary>
    /// The approval-poll message: <c>"dsx/approval-poll/v1\0" ‖ SHA-256(poll token) ‖ deviceId ‖ timestamp</c>. A new device
    /// collecting its approval proves it holds the key it asked to be approved for.
    /// </summary>
    public static byte[] ApprovalPollMessage(string pollToken, Guid deviceId, long unixSeconds)
    {
        ArgumentNullException.ThrowIfNull(pollToken);
        return
        [
            .. "dsx/approval-poll/v1\0"u8,
            .. Sha256.Hash(System.Text.Encoding.UTF8.GetBytes(pollToken)).AsSpan(),
            .. Id(deviceId),
            .. Time(unixSeconds),
        ];
    }

    /// <summary>Signs an approval poll as the device.</summary>
    public static byte[] SignApprovalPoll(Ed25519KeyPair device, string pollToken, Guid deviceId, long unixSeconds)
    {
        ArgumentNullException.ThrowIfNull(device);
        return device.Sign(ApprovalPollMessage(pollToken, deviceId, unixSeconds));
    }

    /// <summary>Verifies an approval-poll proof.</summary>
    public static bool VerifyApprovalPoll(ReadOnlySpan<byte> signature, string pollToken, Guid deviceId, ReadOnlySpan<byte> ed25519Public, long unixSeconds) =>
        ed25519Public.Length == Ed25519KeyPair.PublicKeySize &&
        Ed25519KeyPair.Verify(ed25519Public, ApprovalPollMessage(pollToken, deviceId, unixSeconds), signature);

    /// <summary>Signs a login as the device.</summary>
    public static byte[] SignLogin(Ed25519KeyPair device, string normalizedEmail, Guid deviceId, ReadOnlySpan<byte> x25519Public, long unixSeconds)
    {
        ArgumentNullException.ThrowIfNull(device);
        return device.Sign(LoginMessage(normalizedEmail, deviceId, x25519Public, device.PublicKey, unixSeconds));
    }

    /// <summary>Signs a refresh as the device.</summary>
    public static byte[] SignRefresh(Ed25519KeyPair device, string refreshToken, Guid deviceId, long unixSeconds)
    {
        ArgumentNullException.ThrowIfNull(device);
        return device.Sign(RefreshMessage(refreshToken, deviceId, unixSeconds));
    }

    /// <summary>Verifies a login proof against the device's public key.</summary>
    public static bool VerifyLogin(ReadOnlySpan<byte> signature, string normalizedEmail, Guid deviceId, ReadOnlySpan<byte> x25519Public, ReadOnlySpan<byte> ed25519Public, long unixSeconds) =>
        ed25519Public.Length == Ed25519KeyPair.PublicKeySize &&
        Ed25519KeyPair.Verify(ed25519Public, LoginMessage(normalizedEmail, deviceId, x25519Public, ed25519Public, unixSeconds), signature);

    /// <summary>Verifies a refresh proof against the device's stored public key.</summary>
    public static bool VerifyRefresh(ReadOnlySpan<byte> signature, string refreshToken, Guid deviceId, ReadOnlySpan<byte> ed25519Public, long unixSeconds) =>
        ed25519Public.Length == Ed25519KeyPair.PublicKeySize &&
        Ed25519KeyPair.Verify(ed25519Public, RefreshMessage(refreshToken, deviceId, unixSeconds), signature);

    private static byte[] Id(Guid id)
    {
        var b = new byte[16];
        _ = id.TryWriteBytes(b, bigEndian: true, out _);
        return b;
    }

    private static byte[] Time(long unixSeconds)
    {
        var b = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(b, unixSeconds);
        return b;
    }
}
