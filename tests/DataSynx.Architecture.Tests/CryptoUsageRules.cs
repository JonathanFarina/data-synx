using System.Reflection;
using System.Text.RegularExpressions;
using ArchUnitNET.Fluent.Conditions;
using ArchUnitNET.Loader;
using static ArchUnitNET.Fluent.ArchRuleDefinition;

namespace DataSynx.Architecture.Tests;

/// <summary>
/// G1.3 at type level: only types in <c>DataSynx.Core.Crypto</c> may use
/// <c>System.Security.Cryptography</c> (X.509 certificate types excepted, for TLS configuration).
/// </summary>
/// <remarks>
/// Framework types aren't part of the loaded architecture, so the rule inspects each type's
/// dependency targets by full name instead of using a type-set predicate (which would match nothing).
/// </remarks>
public static partial class CryptoUsageRules
{
    public static IReadOnlyList<string> Violations(params Assembly[] assemblies)
    {
        var architecture = new ArchLoader().LoadAssemblies(assemblies).Build();
        var rule = Types()
            .That().DoNotResideInNamespaceMatching(@"^DataSynx\.Core\.Crypto(\..*)?$")
            .Should().FollowCustomCondition(
                type =>
                {
                    var forbidden = type.Dependencies
                        .Select(d => d.Target.FullName)
                        .Where(IsForbiddenCryptoType)
                        .Distinct(StringComparer.Ordinal)
                        .Order(StringComparer.Ordinal)
                        .ToList();
                    return new ConditionResult(type, forbidden.Count == 0, "uses " + string.Join(", ", forbidden));
                },
                "not use System.Security.Cryptography outside DataSynx.Core.Crypto")
            .WithoutRequiringPositiveResults();

        return rule.Evaluate(architecture)
            .Where(r => !r.Passed)
            .Select(r => $"{r.Description} (G1.3)")
            .ToList();
    }

    public static bool IsForbiddenCryptoType(string fullName) => ForbiddenCrypto().IsMatch(fullName);

    [GeneratedRegex(@"^System\.Security\.Cryptography\.(?!X509Certificates\.)")]
    private static partial Regex ForbiddenCrypto();
}
