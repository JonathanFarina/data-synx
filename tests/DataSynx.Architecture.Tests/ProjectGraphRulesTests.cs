namespace DataSynx.Architecture.Tests;

public sealed class ProjectGraphRulesTests
{
    private static readonly IReadOnlyList<ProjectNode> Real = ProjectGraph.LoadSourceProjects();

    private static ProjectNode Node(string name, string[]? projects = null, string[]? packages = null) =>
        new(name, (projects ?? []).ToHashSet(StringComparer.Ordinal), (packages ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase));

    [Fact]
    public void Source_tree_contains_every_planned_project()
    {
        var names = Real.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(ArchitectureRules.AllowedProjectReferences.Keys.Order(StringComparer.Ordinal), names.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Real_project_references_follow_the_allow_list() =>
        Assert.Empty(ArchitectureRules.ProjectReferenceViolations(Real));

    [Fact]
    public void Real_projects_use_cloud_sdks_only_in_providers_or_adapters() =>
        Assert.Empty(ArchitectureRules.CloudSdkViolations(Real));

    [Fact]
    public void Real_projects_use_crypto_libraries_only_in_core() =>
        Assert.Empty(ArchitectureRules.CryptoPackageViolations(Real));

    // ----- Planted violations: each rule must catch a deliberate breach. -----

    [Theory]
    [InlineData("DataSynx.Api", "DataSynx.Keys", "G1.2")]
    [InlineData("DataSynx.Workers", "DataSynx.Keys", "G1.2")]
    [InlineData("DataSynx.Web", "DataSynx.Keys", "G1.2")]
    [InlineData("DataSynx.Transfer", "DataSynx.Storage.S3", "G3.2")]
    [InlineData("DataSynx.Agent", "DataSynx.Storage", "G3.2")]
    [InlineData("DataSynx.Desktop", "DataSynx.Sync", "G3.7")]
    [InlineData("DataSynx.Core", "DataSynx.Keys", "G3.7")]
    public void Planted_forbidden_project_reference_is_reported(string from, string to, string guardrail)
    {
        var violations = ArchitectureRules.ProjectReferenceViolations([Node(from, [to])]).ToList();
        var v = Assert.Single(violations);
        Assert.Contains(guardrail, v, StringComparison.Ordinal);
    }

    [Fact]
    public void Planted_unknown_project_is_reported()
    {
        var v = Assert.Single(ArchitectureRules.ProjectReferenceViolations([Node("DataSynx.Surprise")]));
        Assert.Contains("allow-list", v, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("DataSynx.Sync", "AWSSDK.S3")]
    [InlineData("DataSynx.Api", "Azure.Storage.Blobs")]
    [InlineData("DataSynx.Workers", "Google.Cloud.Storage.V1")]
    [InlineData("DataSynx.Api", "Azure.Security.KeyVault.Secrets")]
    public void Planted_cloud_sdk_outside_provider_is_reported(string project, string package) =>
        Assert.Single(ArchitectureRules.CloudSdkViolations([Node(project, packages: [package])]));

    [Theory]
    [InlineData("DataSynx.Storage.S3", "AWSSDK.S3")]
    [InlineData("DataSynx.Storage.Azure", "Azure.Storage.Blobs")]
    [InlineData("DataSynx.ServerKeys.Adapters.AzureKeyVault", "Azure.Security.KeyVault.Keys")]
    public void Cloud_sdk_in_provider_or_adapter_is_allowed(string project, string package) =>
        Assert.Empty(ArchitectureRules.CloudSdkViolations([Node(project, packages: [package])]));

    [Theory]
    [InlineData("DataSynx.Api", "NSec.Cryptography")]
    [InlineData("DataSynx.Sync", "BouncyCastle.Cryptography")]
    [InlineData("DataSynx.Keys", "libsodium")]
    public void Planted_crypto_library_outside_core_is_reported(string project, string package) =>
        Assert.Single(ArchitectureRules.CryptoPackageViolations([Node(project, packages: [package])]));
}
