using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace DataSynx.Core.Crypto;

/// <summary>
/// Windows DPAPI in the current user's scope (clients.md: device secrets on Windows). Data protected here can be
/// unprotected only by the same Windows user on the same machine (the key is derived from the user's logon
/// credentials). Purpose bytes (DPAPI "entropy") bind a blob to what it's for, so one secret's blob can't
/// be passed off as another's.
/// </summary>
[SupportedOSPlatform("windows")]
public static class WindowsDataProtection
{
    /// <summary>Protects <paramref name="secret"/> for the current Windows user, bound to <paramref name="purpose"/>.</summary>
    public static byte[] Protect(SecretBytes secret, ReadOnlySpan<byte> purpose)
    {
        ArgumentNullException.ThrowIfNull(secret);
        var plain = secret.Span.ToArray();
        try
        {
            return ProtectedData.Protect(plain, purpose.ToArray(), DataProtectionScope.CurrentUser);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>Opens a blob from <see cref="Protect"/> for the same purpose.</summary>
    /// <exception cref="CryptographicException">Not protected by this user on this machine, for this purpose, or damaged.</exception>
    public static SecretBytes Unprotect(ReadOnlySpan<byte> blob, ReadOnlySpan<byte> purpose)
    {
        var plain = ProtectedData.Unprotect(blob.ToArray(), purpose.ToArray(), DataProtectionScope.CurrentUser);
        try
        {
            return SecretBytes.CopyOf(plain);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }
}
