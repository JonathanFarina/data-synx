using System.Reflection;

namespace DataSynx.Architecture.Tests;

public sealed class CryptoUsageRulesTests
{
    private static readonly string[] SourceAssemblyNames =
        ArchitectureRules.AllowedProjectReferences.Keys.ToArray();

    [Fact]
    public void Production_code_uses_system_cryptography_only_in_core_crypto()
    {
        var assemblies = SourceAssemblyNames.Select(n => Assembly.Load(new AssemblyName(n))).ToArray();
        Assert.Equal(SourceAssemblyNames.Length, assemblies.Length);
        Assert.Empty(CryptoUsageRules.Violations(assemblies));
    }

    [Fact]
    public void Planted_crypto_use_outside_core_crypto_is_reported()
    {
        var violations = CryptoUsageRules.Violations(typeof(PlantedViolations.UsesAesGcmDirectly).Assembly);
        Assert.Contains(violations, v => v.Contains(nameof(PlantedViolations.UsesAesGcmDirectly), StringComparison.Ordinal));
        Assert.Contains(violations, v => v.Contains(nameof(PlantedViolations.UsesNSecDirectly), StringComparison.Ordinal));
        Assert.Contains(violations, v => v.Contains(nameof(PlantedViolations.UsesBlake3Directly), StringComparison.Ordinal));
        Assert.DoesNotContain(violations, v => v.Contains(nameof(PlantedViolations.UsesOnlyCertificates), StringComparison.Ordinal));
        Assert.DoesNotContain(violations, v => v.Contains(nameof(PlantedViolations.UsesDataSynxCryptoApi), StringComparison.Ordinal));
        Assert.DoesNotContain(violations, v => v.Contains(nameof(PlantedViolations.ThrowsCryptographicException), StringComparison.Ordinal));
    }
}
