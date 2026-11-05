using System.Xml.Linq;

namespace DataSynx.Architecture.Tests;

/// <summary>A project and its direct dependencies, read from its .csproj file.</summary>
public sealed record ProjectNode(string Name, IReadOnlySet<string> ProjectReferences, IReadOnlySet<string> PackageReferences);

/// <summary>Reads the production project graph (everything under <c>src/</c>).</summary>
public static class ProjectGraph
{
    public static string RepoRoot { get; } = FindRepoRoot();

    public static IReadOnlyList<ProjectNode> LoadSourceProjects()
    {
        var src = Path.Combine(RepoRoot, "src");
        return Directory.EnumerateFiles(src, "*.csproj", SearchOption.AllDirectories)
            .Select(Load)
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .ToList();
    }

    public static ProjectNode Load(string csprojPath)
    {
        var doc = XDocument.Load(csprojPath);
        var projects = doc.Descendants("ProjectReference")
            .Select(e => Path.GetFileNameWithoutExtension(((string?)e.Attribute("Include") ?? "").Replace('\\', '/')))
            .ToHashSet(StringComparer.Ordinal);
        var packages = doc.Descendants("PackageReference")
            .Select(e => (string?)e.Attribute("Include") ?? "")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new ProjectNode(Path.GetFileNameWithoutExtension(csprojPath), projects, packages);
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "DataSynx.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Could not locate DataSynx.slnx above " + AppContext.BaseDirectory);
    }
}
