using System.Text.RegularExpressions;

namespace DataSynx.Architecture.Tests;

/// <summary>
/// The architecture rules from GUARDRAILS, as pure functions over a project graph so that each rule
/// can be proven against both the real graph and a planted violation.
/// </summary>
public static partial class ArchitectureRules
{
    private const string Core = "DataSynx.Core";
    private const string Keys = "DataSynx.Keys";
    private const string Protocol = "DataSynx.Protocol";
    private const string Storage = "DataSynx.Storage";
    private const string Sync = "DataSynx.Sync";
    private const string Transfer = "DataSynx.Transfer";
    private const string Hosting = "DataSynx.Hosting";
    private const string Secrets = "DataSynx.Secrets";
    private const string Data = "DataSynx.Data";
    private const string Mail = "DataSynx.Mail";

    // Optional master-key adapters (F-2.10, G3.6): each holds one cloud SDK, and only the composition roots use them.
    private static readonly string[] KeyAdapters =
        ["DataSynx.Secrets.Adapters.Aws", "DataSynx.Secrets.Adapters.Azure", "DataSynx.Secrets.Adapters.Gcp"];

    private static readonly string[] StorageProviders =
        ["DataSynx.Storage.S3", "DataSynx.Storage.Azure", "DataSynx.Storage.Gcs", "DataSynx.Storage.FileSystem"];

    /// <summary>
    /// G3.7 dependency direction, as an explicit allow-list: any project reference not listed here is a
    /// violation, and so is any project missing from this map (new projects must be placed deliberately).
    /// Encodes G1.2 (server-side projects never reference DataSynx.Keys) and G3.2 (client-side projects
    /// never reference DataSynx.Storage*).
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlySet<string>> AllowedProjectReferences { get; } =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            [Core] = Set(),
            [Keys] = Set(Core),
            [Protocol] = Set(),
            [Hosting] = Set(),
            [Secrets] = Set(Core), // server-only: master keys and envelope-encrypted server secrets (F-2.6)
            ["DataSynx.Secrets.Adapters.Aws"] = Set(Core, Secrets),
            ["DataSynx.Secrets.Adapters.Azure"] = Set(Core, Secrets),
            ["DataSynx.Secrets.Adapters.Gcp"] = Set(Core, Secrets),
            [Data] = Set(Core), // server-only: PostgreSQL schema, migrations and data access (F-3.1)
            [Mail] = Set(Core, Data), // server-only: SMTP email via a transactional outbox (F-3.2)
            [Storage] = Set(Core),
            ["DataSynx.Storage.S3"] = Set(Storage, Core),
            ["DataSynx.Storage.Azure"] = Set(Storage, Core),
            ["DataSynx.Storage.Gcs"] = Set(Storage, Core),
            ["DataSynx.Storage.FileSystem"] = Set(Storage, Core),
            ["DataSynx.Storage.Registry"] = Set([Core, Data, Secrets, Storage, .. StorageProviders]), // server-only: the admin store registry (F-2.7)
            ["DataSynx.Maintenance"] = Set(Core, Data, Mail, Secrets, Storage, "DataSynx.Storage.Registry"), // server-only: GC, compaction, upload janitor, scrub, DR exports (F-4.7–F-4.10)
            // Client side
            [Sync] = Set(Core, Keys, Protocol),
            [Transfer] = Set(Core, Keys, Protocol),
            ["DataSynx.Agent"] = Set(Core, Keys, Protocol, Sync, Transfer, Hosting),
            ["DataSynx.Desktop"] = Set(Protocol),
            // Server side (composition roots may reference storage providers)
            ["DataSynx.Api"] = Set([Core, Protocol, Hosting, Secrets, Data, Mail, Storage, "DataSynx.Storage.Registry", .. StorageProviders, .. KeyAdapters]),
            ["DataSynx.Workers"] = Set([Core, Hosting, Secrets, Data, Mail, Storage, "DataSynx.Storage.Registry", "DataSynx.Maintenance", .. StorageProviders, .. KeyAdapters]),
            ["DataSynx.Web"] = Set(Core, Protocol, Hosting), // Core only for SHA-256 of the served assets (F-7.4)
        };

    /// <summary>Server-side projects (G1.2): must never reach the user key hierarchy.</summary>
    public static IReadOnlySet<string> ServerSideProjects { get; } =
        Set(["DataSynx.Api", "DataSynx.Workers", "DataSynx.Web", "DataSynx.Storage.Registry", "DataSynx.Maintenance", .. KeyAdapters]);

    /// <summary>Client-side projects (G3.2): must never know which storage provider is in use.</summary>
    public static IReadOnlySet<string> ClientSideProjects { get; } =
        Set(Sync, Transfer, "DataSynx.Agent", "DataSynx.Desktop");

    /// <summary>G3.7 (+ G1.2, G3.2): project references must follow the allow-list.</summary>
    public static IEnumerable<string> ProjectReferenceViolations(IEnumerable<ProjectNode> projects)
    {
        foreach (var p in projects)
        {
            if (!AllowedProjectReferences.TryGetValue(p.Name, out var allowed))
            {
                yield return $"{p.Name}: not in the dependency allow-list. Add it deliberately to ArchitectureRules (G3.7).";
                continue;
            }

            foreach (var r in p.ProjectReferences.Where(r => !allowed.Contains(r)).Order(StringComparer.Ordinal))
            {
                var why = ServerSideProjects.Contains(p.Name) && r == Keys
                    ? "server-side code must never reference the user key hierarchy (G1.2)"
                    : ClientSideProjects.Contains(p.Name) && r.StartsWith(Storage, StringComparison.Ordinal)
                        ? "client-side code must never know the storage provider (G3.2)"
                        : "reference not allowed by the dependency direction (G3.7)";
                yield return $"{p.Name} -> {r}: {why}";
            }
        }
    }

    /// <summary>
    /// G3.1 + G3.6: cloud-vendor SDK packages only in storage provider projects or optional adapter
    /// projects (named <c>DataSynx.*.Adapters.*</c>).
    /// </summary>
    public static IEnumerable<string> CloudSdkViolations(IEnumerable<ProjectNode> projects)
    {
        foreach (var p in projects)
        {
            if (StorageProviders.Contains(p.Name, StringComparer.Ordinal) || AdapterProject().IsMatch(p.Name))
            {
                continue;
            }

            foreach (var pkg in p.PackageReferences.Where(IsCloudVendorPackage).Order(StringComparer.OrdinalIgnoreCase))
            {
                yield return $"{p.Name} uses cloud SDK '{pkg}': only DataSynx.Storage.<Provider> or adapter projects may (G3.1/G3.6)";
            }
        }
    }

    /// <summary>G1.3: third-party cryptography libraries only in DataSynx.Core.</summary>
    public static IEnumerable<string> CryptoPackageViolations(IEnumerable<ProjectNode> projects)
    {
        foreach (var p in projects.Where(p => p.Name != Core))
        {
            foreach (var pkg in p.PackageReferences.Where(IsCryptoPackage).Order(StringComparer.OrdinalIgnoreCase))
            {
                yield return $"{p.Name} uses crypto library '{pkg}': only DataSynx.Core (DataSynx.Core.Crypto) may (G1.3)";
            }
        }
    }

    public static bool IsCloudVendorPackage(string id) =>
        CloudVendorPackage().IsMatch(id);

    public static bool IsCryptoPackage(string id) =>
        CryptoPackage().IsMatch(id);

    [GeneratedRegex(@"^(AWSSDK\.|Azure\.|Microsoft\.Azure\.|Google\.Cloud\.|Google\.Apis)", RegexOptions.IgnoreCase)]
    private static partial Regex CloudVendorPackage();

    [GeneratedRegex(@"^(NSec\.|libsodium|Sodium\.|Geralt|BouncyCastle|Portable\.BouncyCastle|Konscious\.Security\.Cryptography|Blake3)", RegexOptions.IgnoreCase)]
    private static partial Regex CryptoPackage();

    [GeneratedRegex(@"^DataSynx\.[A-Za-z]+\.Adapters\.[A-Za-z0-9]+$")]
    private static partial Regex AdapterProject();

    private static HashSet<string> Set(params string[] items) => new(items, StringComparer.Ordinal);
}
