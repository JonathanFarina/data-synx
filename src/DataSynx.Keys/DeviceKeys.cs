using DataSynx.Core.Crypto;

namespace DataSynx.Keys;

/// <summary>
/// A device's own key pairs (private halves live in the OS keychain). The X25519 key lets an
/// already-signed-in device approve this one by sealing the AMK to it, no password needed.
/// </summary>
public sealed class DeviceKeys : IDisposable
{
    private DeviceKeys(X25519KeyPair agreement, Ed25519KeyPair signing)
    {
        Agreement = agreement;
        Signing = signing;
    }

    /// <summary>Key agreement (receives the AMK on approval).</summary>
    public X25519KeyPair Agreement { get; }

    /// <summary>Signing (device-bound tokens).</summary>
    public Ed25519KeyPair Signing { get; }

    /// <summary>Generates keys for a new device.</summary>
    public static DeviceKeys Generate() => new(X25519KeyPair.Generate(), Ed25519KeyPair.Generate());

    /// <summary>Loads a device's keys from its stored private keys.</summary>
    public static DeviceKeys FromPrivateKeys(SecretBytes agreementPrivateKey, SecretBytes signingPrivateKey) =>
        new(X25519KeyPair.FromPrivateKey(agreementPrivateKey), Ed25519KeyPair.FromPrivateKey(signingPrivateKey));

    /// <summary>Opens an AMK sealed to this device by <see cref="AccountKeys.ApproveDevice"/>.</summary>
    /// <exception cref="KeyUnwrapException">Not sealed to this device or account, or tampered.</exception>
    public SecretBytes OpenApproval(Guid accountId, ReadOnlySpan<byte> sealedAmk) =>
        DeviceApproval.Open(Agreement, accountId, sealedAmk);

    /// <inheritdoc />
    public void Dispose()
    {
        Agreement.Dispose();
        Signing.Dispose();
    }
}

/// <summary>
/// Device approval seal v1: <c>version(1) ‖ ephemeralPub(32) ‖ nonce(12) ‖ ciphertext(32) ‖ tag(16)</c>.
/// Key = HKDF(X25519(ephemeral, device), salt = ephemeralPub ‖ devicePub, "dsx/device/approval/v1", context = accountId).
/// AAD = <c>version ‖ "dsx/device/approval/v1" ‖ 0x00 ‖ accountId ‖ devicePub</c>.
/// </summary>
internal static class DeviceApproval
{
    public const byte Version = 1;
    public const int SealedSize = 1 + 32 + Aes256Gcm.Overhead + 32;
    private static readonly byte[] Label = "dsx/device/approval/v1\0"u8.ToArray();

    public static byte[] Seal(SecretBytes amk, Guid accountId, ReadOnlySpan<byte> devicePublicKey)
    {
        if (devicePublicKey.Length != X25519KeyPair.KeySize)
        {
            throw new ArgumentException("Invalid device public key.", nameof(devicePublicKey));
        }

        using var ephemeral = X25519KeyPair.Generate();
        var ephemeralPublic = ephemeral.PublicKey;
        using var key = ephemeral.DeriveSharedKey(devicePublicKey, [.. ephemeralPublic, .. devicePublicKey], KdfLabels.DeviceApproval, Ids.Bytes(accountId));
        var output = new byte[SealedSize];
        output[0] = Version;
        ephemeralPublic.CopyTo(output, 1);
        Aes256Gcm.Seal(key, amk.Span, Aad(accountId, devicePublicKey), output.AsSpan(33));
        return output;
    }

    public static SecretBytes Open(X25519KeyPair device, Guid accountId, ReadOnlySpan<byte> sealedAmk)
    {
        if (sealedAmk.Length != SealedSize || sealedAmk[0] != Version)
        {
            throw new KeyUnwrapException("Unrecognised device-approval format.");
        }

        var ephemeralPublic = sealedAmk.Slice(1, 32);
        var devicePublic = device.PublicKey;
        SecretBytes key;
        try
        {
            key = device.DeriveSharedKey(ephemeralPublic, [.. ephemeralPublic, .. devicePublic], KdfLabels.DeviceApproval, Ids.Bytes(accountId));
        }
        catch (System.Security.Cryptography.CryptographicException ex)
        {
            throw new KeyUnwrapException("Invalid device-approval key.", ex);
        }

        using (key)
        {
            if (!Aes256Gcm.TryOpenSecret(key, sealedAmk[33..], Aad(accountId, devicePublic), out var amk))
            {
                throw new KeyUnwrapException("The approval was not sealed to this device and account.");
            }

            return amk;
        }
    }

    private static byte[] Aad(Guid accountId, ReadOnlySpan<byte> devicePublicKey) =>
        [Version, .. Label, .. Ids.Bytes(accountId), .. devicePublicKey];
}
