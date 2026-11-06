using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace DataSynx.Architecture.Tests.PlantedViolations;

/// <summary>Deliberate G1.3 breach used to prove the crypto-usage rule fires. Test code only.</summary>
public static class UsesAesGcmDirectly
{
    public static int TagSize() => AesGcm.TagByteSizes.MaxSize;
}

/// <summary>X.509 certificate use is permitted outside DataSynx.Core.Crypto (TLS configuration).</summary>
public static class UsesOnlyCertificates
{
    public static string Describe(X509Certificate2 cert) => cert.Subject;
}

/// <summary>Deliberate G1.3 breach: libsodium (NSec) used outside DataSynx.Core.Crypto.</summary>
public static class UsesNSecDirectly
{
    public static int SignatureSize() => NSec.Cryptography.SignatureAlgorithm.Ed25519.SignatureSize;
}

/// <summary>Deliberate G1.3 breach: BLAKE3 used outside DataSynx.Core.Crypto.</summary>
public static class UsesBlake3Directly
{
    public static byte[] Hash(byte[] data) => Blake3.Hasher.Hash(data).AsSpan().ToArray();
}

/// <summary>Allowed: going through the DataSynx crypto API.</summary>
public static class UsesDataSynxCryptoApi
{
    public static string Hash(byte[] data) => DataSynx.Core.Crypto.Blake3Hashing.Hash(data).ToString();
}

/// <summary>Allowed: deriving from or throwing CryptographicException grants no cryptographic capability.</summary>
public sealed class ThrowsCryptographicException : System.Security.Cryptography.CryptographicException
{
    public ThrowsCryptographicException()
        : base("allowed")
    {
    }

    public ThrowsCryptographicException(string message)
        : base(message)
    {
    }

    public ThrowsCryptographicException(string message, Exception inner)
        : base(message, inner)
    {
    }
}
