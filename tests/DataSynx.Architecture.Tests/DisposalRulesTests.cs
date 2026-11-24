using System.Text.RegularExpressions;

namespace DataSynx.Architecture.Tests;

/// <summary>
/// Nothing declared with <c>await using var x</c> is also disposed by hand (<c>x.DisposeAsync()</c>). For a reader from a
/// data-source command the first dispose hands its connection back to the pool, so the second one, at the end of the
/// scope, acts on a connection another call may already be using. That broke the admin console's calls under load
/// ("a command is already in progress", a call waiting a minute; Session 42). Dispose early with a block instead.
/// </summary>
public sealed partial class DisposalRulesTests
{
    [GeneratedRegex(@"await using var (?<name>\w+)\s*=")]
    private static partial Regex AwaitUsing();

    public static IReadOnlyList<string> Violations(string root)
    {
        var found = new List<string>();
        foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            {
                continue;
            }

            var text = File.ReadAllText(file);
            foreach (Match m in AwaitUsing().Matches(text))
            {
                var name = m.Groups["name"].Value;
                var rest = text[m.Index..];

                // Within the declaring method: up to the next member at the same indentation is close enough for a scan.
                var end = rest.IndexOf("\n    }\n", StringComparison.Ordinal);
                var scope = end < 0 ? rest : rest[..end];
                if (Regex.IsMatch(scope, $@"\b{Regex.Escape(name)}\.DisposeAsync\(\)"))
                {
                    found.Add($"{Path.GetRelativePath(root, file)}: {name}");
                }
            }
        }

        return found;
    }

    private static string Src()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            if (File.Exists(Path.Combine(d.FullName, "DataSynx.slnx")))
            {
                return Path.Combine(d.FullName, "src");
            }
        }

        throw new InvalidOperationException("The repository root wasn't found.");
    }

    [Fact]
    public void Nothing_in_production_code_is_disposed_twice()
    {
        var violations = Violations(Src());
        Assert.True(violations.Count == 0, "Disposed by hand and again by 'await using': " + string.Join("; ", violations));
    }

    [Fact]
    public void The_scan_finds_a_planted_double_dispose()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dsx-dispose-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "Planted.cs"), """
                class Planted
                {
                    async Task A(System.Data.Common.DbCommand cmd)
                    {
                        await using var r = await cmd.ExecuteReaderAsync();
                        await r.DisposeAsync();
                    }

                    async Task B(System.Data.Common.DbCommand cmd)
                    {
                        await using (var r = await cmd.ExecuteReaderAsync())
                        {
                        }
                    }
                }
                """.Replace("\r\n", "\n", StringComparison.Ordinal));
            Assert.Equal(["Planted.cs: r"], Violations(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
