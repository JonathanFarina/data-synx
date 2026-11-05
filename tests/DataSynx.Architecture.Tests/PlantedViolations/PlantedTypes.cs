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
