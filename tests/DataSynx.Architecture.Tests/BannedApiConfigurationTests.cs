using System.Xml.Linq;

namespace DataSynx.Architecture.Tests;

/// <summary>
/// G1.3 at compile time: every src project except DataSynx.Core gets the banned-API analyzer, and the
/// banned list covers the crypto entry points. (Proven to fail the build on a planted call during F-1.4.)
/// </summary>
public sealed class BannedApiConfigurationTests
{
    private static readonly string SrcProps = Path.Combine(ProjectGraph.RepoRoot, "src", "Directory.Build.props");
    private static readonly string Banned = Path.Combine(ProjectGraph.RepoRoot, "src", "BannedSymbols.txt");

    [Fact]
    public void Analyzer_is_applied_to_every_src_project_except_core()
    {
        var group = XDocument.Load(SrcProps).Descendants("ItemGroup")
            .Single(g => g.Elements("PackageReference").Any(p => (string?)p.Attribute("Include") == "Microsoft.CodeAnalysis.BannedApiAnalyzers"));
        Assert.Equal("'$(MSBuildProjectName)' != 'DataSynx.Core'", (string?)group.Attribute("Condition"));
        Assert.Contains(group.Elements("AdditionalFiles"), f => ((string?)f.Attribute("Include"))!.EndsWith("BannedSymbols.txt", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("T:System.Security.Cryptography.AesGcm")]
    [InlineData("T:System.Security.Cryptography.HKDF")]
    [InlineData("T:System.Security.Cryptography.RandomNumberGenerator")]
    [InlineData("T:System.Security.Cryptography.HMACSHA256")]
    [InlineData("T:System.Security.Cryptography.SHA256")]
    [InlineData("T:System.Security.Cryptography.CryptographicOperations")]
    [InlineData("N:NSec.Cryptography")]
    [InlineData("N:Blake3")]
    public void Banned_list_covers_crypto_entry_points(string symbol) =>
        Assert.Contains(File.ReadAllLines(Banned), l => l.StartsWith(symbol + ";", StringComparison.Ordinal));
}
