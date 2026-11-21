using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Google.Protobuf.Reflection;
using FieldLabel = Google.Protobuf.Reflection.FieldDescriptorProto.Types.Label;
using FieldType = Google.Protobuf.Reflection.FieldDescriptorProto.Types.Type;

namespace DataSynx.Protocol.Tests;

/// <summary>
/// The wire contract of every compiled .proto file as a sorted list of facts (one per line), the rules that say which
/// differences between two such lists break existing clients or servers, and the style rules every contract follows
/// (D-47). The committed list is <c>protocol-lock.txt</c>.
/// </summary>
internal static partial class ProtocolContract
{
    /// <summary>Lines starting with this record a breaking change that was deliberately accepted (append-only).</summary>
    public const string BreakPrefix = "# break: ";

    /// <summary>Every .proto file compiled into DataSynx.Protocol.</summary>
    public static IReadOnlyList<FileDescriptor> Files()
    {
        var assembly = typeof(Account.V1.AccountService).Assembly;
        return [.. assembly.GetTypes()
            .Where(t => t.Name.EndsWith("Reflection", StringComparison.Ordinal))
            .Select(t => t.GetProperty("Descriptor", BindingFlags.Public | BindingFlags.Static)?.GetValue(null))
            .OfType<FileDescriptor>()
            .OrderBy(f => f.Name, StringComparer.Ordinal)];
    }

    /// <summary>The contract's facts, sorted.</summary>
    public static IReadOnlyList<string> Facts(IEnumerable<FileDescriptor> files)
    {
        var facts = new List<string>();
        foreach (var file in files)
        {
            var proto = file.ToProto();
            facts.Add($"package {proto.Package} csharp={proto.Options?.CsharpNamespace}");
            foreach (var service in proto.Service)
            {
                var name = proto.Package + "." + service.Name;
                facts.Add("service " + name);
                foreach (var m in service.Method)
                {
                    var stream = (m.ClientStreaming, m.ServerStreaming) switch
                    {
                        (false, false) => "none",
                        (true, false) => "client",
                        (false, true) => "server",
                        _ => "bidi",
                    };
                    facts.Add($"rpc {name}.{m.Name} in={TypeName(m.InputType)} out={TypeName(m.OutputType)} stream={stream}");
                }
            }

            foreach (var message in proto.MessageType)
            {
                AddMessage(facts, proto.Package, message);
            }

            foreach (var e in proto.EnumType)
            {
                AddEnum(facts, proto.Package, e);
            }
        }

        // A package spread over several files is listed once (the style rules check each file's namespace).
        return [.. facts.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }

    private static void AddMessage(List<string> facts, string scope, DescriptorProto message)
    {
        var name = scope + "." + message.Name;
        facts.Add("message " + name);
        foreach (var f in message.Field)
        {
            var label = f.Label == FieldLabel.Repeated ? "repeated" : f.Proto3Optional ? "optional" : "singular";
            var oneof = f.HasOneofIndex && !f.Proto3Optional ? message.OneofDecl[f.OneofIndex].Name : "-";
            var type = f.Type is FieldType.Message or FieldType.Enum ? TypeName(f.TypeName) : f.Type.ToString().ToLowerInvariant();
            facts.Add(FormattableString.Invariant($"field {name} {f.Number} name={f.Name} type={type} label={label} oneof={oneof}"));
        }

        foreach (var r in message.ReservedRange)
        {
            facts.Add(FormattableString.Invariant($"reserved {name} {r.Start}-{r.End - 1}")); // descriptor ranges are end-exclusive
        }

        foreach (var r in message.ReservedName)
        {
            facts.Add($"reserved-name {name} {r}");
        }

        foreach (var nested in message.NestedType)
        {
            AddMessage(facts, name, nested);
        }

        foreach (var e in message.EnumType)
        {
            AddEnum(facts, name, e);
        }
    }

    private static void AddEnum(List<string> facts, string scope, EnumDescriptorProto e)
    {
        var name = scope + "." + e.Name;
        facts.Add("enum " + name);
        foreach (var v in e.Value)
        {
            facts.Add(FormattableString.Invariant($"value {name} {v.Number} name={v.Name}"));
        }

        foreach (var r in e.ReservedRange)
        {
            facts.Add(FormattableString.Invariant($"reserved {name} {r.Start}-{r.End}")); // enum ranges are inclusive
        }

        foreach (var r in e.ReservedName)
        {
            facts.Add($"reserved-name {name} {r}");
        }
    }

    private static string TypeName(string typeName) => typeName.TrimStart('.');

    /// <summary>The lock file's text: a header, the accepted breaks, then the facts.</summary>
    public static string Render(IReadOnlyList<string> facts, IEnumerable<string> breaks)
    {
        var sb = new StringBuilder();
        sb.Append("# DataSynx protocol lock (D-47): the wire contract of every .proto file, checked by DataSynx.Protocol.Tests.\n");
        sb.Append("# Additive changes: regenerate with DSX_UPDATE_PROTOCOL_LOCK=1 and commit the diff.\n");
        sb.Append("# A breaking change needs a new package version (v2). Before the first release only, it can be accepted with\n");
        sb.Append("# DSX_ACCEPT_BREAKING_PROTOCOL=\"D-nn: reason\", which appends a '# break:' line below (never edit those by hand).\n");
        foreach (var b in breaks)
        {
            sb.Append(b).Append('\n');
        }

        foreach (var f in facts)
        {
            sb.Append(f).Append('\n');
        }

        return sb.ToString();
    }

    /// <summary>Splits a lock file into its accepted breaks and its facts.</summary>
    public static (IReadOnlyList<string> Breaks, IReadOnlyList<string> Facts) Parse(string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return ([.. lines.Where(l => l.StartsWith(BreakPrefix, StringComparison.Ordinal))], [.. lines.Where(l => !l.StartsWith('#'))]);
    }

    /// <summary>
    /// Every difference from <paramref name="before"/> to <paramref name="after"/> that breaks a peer built against
    /// <paramref name="before"/>: anything removed (a field or enum value only if its number isn't reserved), and any
    /// change to a field's name, type, cardinality or oneof, an enum value's name, an RPC's types or streaming, or a
    /// package's C# namespace. Additions never break.
    /// </summary>
    public static IReadOnlyList<string> BreakingChanges(IReadOnlyList<string> before, IReadOnlyList<string> after)
    {
        var old = Model.From(before);
        var now = Model.From(after);
        var problems = new List<string>();

        foreach (var (pkg, ns) in old.Packages)
        {
            if (!now.Packages.TryGetValue(pkg, out var newNs))
            {
                problems.Add($"package {pkg} removed");
            }
            else if (newNs != ns)
            {
                problems.Add($"package {pkg}: C# namespace changed from {ns} to {newNs}");
            }
        }

        foreach (var s in old.Services.Where(s => !now.Services.Contains(s)))
        {
            problems.Add($"service {s} removed");
        }

        foreach (var (rpc, shape) in old.Rpcs)
        {
            if (!now.Rpcs.TryGetValue(rpc, out var newShape))
            {
                problems.Add($"rpc {rpc} removed");
            }
            else if (newShape != shape)
            {
                problems.Add($"rpc {rpc} changed from '{shape}' to '{newShape}'");
            }
        }

        foreach (var t in old.Types.Where(t => !now.Types.Contains(t)))
        {
            problems.Add($"{t} removed");
        }

        Compare(old.Fields, now.Fields, now, "field", problems);
        Compare(old.Values, now.Values, now, "enum value", problems);

        foreach (var (owner, ranges) in old.Reserved)
        {
            foreach (var r in ranges.Where(r => !now.IsReserved(owner, r.Start, r.End)))
            {
                problems.Add(FormattableString.Invariant($"{owner}: reserved numbers {r.Start}-{r.End} are no longer reserved"));
            }
        }

        return problems;
    }

    private static void Compare(Dictionary<(string Owner, long Number), string> before, Dictionary<(string Owner, long Number), string> after, Model now, string what, List<string> problems)
    {
        foreach (var ((owner, number), shape) in before)
        {
            if (!after.TryGetValue((owner, number), out var newShape))
            {
                // Removing is fine only if the number is reserved, so it can never be reused with another meaning (and only
                // if the owner still exists; a removed owner is reported on its own).
                if (now.Types.Contains("message " + owner) || now.Types.Contains("enum " + owner))
                {
                    if (!now.IsReserved(owner, number, number))
                    {
                        problems.Add(FormattableString.Invariant($"{what} {owner} {number} ({shape}) removed without reserving its number"));
                    }
                }
            }
            else if (newShape != shape)
            {
                problems.Add(FormattableString.Invariant($"{what} {owner} {number} changed from '{shape}' to '{newShape}'"));
            }
        }
    }

    /// <summary>The facts, indexed for comparison.</summary>
    private sealed class Model
    {
        public Dictionary<string, string> Packages { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Services { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, string> Rpcs { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Types { get; } = new(StringComparer.Ordinal);

        public Dictionary<(string Owner, long Number), string> Fields { get; } = [];

        public Dictionary<(string Owner, long Number), string> Values { get; } = [];

        public Dictionary<string, List<(long Start, long End)>> Reserved { get; } = new(StringComparer.Ordinal);

        public bool IsReserved(string owner, long start, long end) =>
            Reserved.TryGetValue(owner, out var ranges) && ranges.Any(r => r.Start <= start && end <= r.End);

        public static Model From(IEnumerable<string> facts)
        {
            var m = new Model();
            foreach (var line in facts)
            {
                var parts = line.Split(' ', 2);
                var rest = parts.Length > 1 ? parts[1] : string.Empty;
                switch (parts[0])
                {
                    case "package":
                        var p = rest.Split(' ', 2);
                        m.Packages[p[0]] = p.Length > 1 ? p[1] : string.Empty;
                        break;
                    case "service":
                        m.Services.Add(rest);
                        break;
                    case "rpc":
                        var r = rest.Split(' ', 2);
                        m.Rpcs[r[0]] = r[1];
                        break;
                    case "message" or "enum":
                        m.Types.Add(line);
                        break;
                    case "field" or "value":
                        var f = rest.Split(' ', 3);
                        (parts[0] == "field" ? m.Fields : m.Values)[(f[0], long.Parse(f[1], CultureInfo.InvariantCulture))] = f[2];
                        break;
                    case "reserved":
                        var v = rest.Split(' ', 2);
                        var range = v[1].Split('-');
                        if (!m.Reserved.TryGetValue(v[0], out var list))
                        {
                            m.Reserved[v[0]] = list = [];
                        }

                        list.Add((long.Parse(range[0], CultureInfo.InvariantCulture), long.Parse(range[1], CultureInfo.InvariantCulture)));
                        break;
                    case "reserved-name":
                        break; // names alone don't protect the wire
                    default:
                        throw new FormatException($"Unknown protocol lock line: {line}");
                }
            }

            return m;
        }
    }

    // ---- Style ----

    /// <summary>Style rules (D-47): versioned packages, matching paths and C# namespaces, naming, enum zero values.</summary>
    public static IReadOnlyList<string> StyleViolations(IEnumerable<FileDescriptor> files)
    {
        var problems = new List<string>();
        foreach (var file in files)
        {
            var proto = file.ToProto();
            var m = PackagePattern().Match(proto.Package);
            if (!m.Success)
            {
                problems.Add($"{file.Name}: package '{proto.Package}' isn't datasynx.<area>.v<N>");
                continue;
            }

            if (!file.Name.StartsWith(proto.Package.Replace('.', '/') + "/", StringComparison.Ordinal))
            {
                problems.Add($"{file.Name}: path doesn't match package {proto.Package}");
            }

            var expected = $"DataSynx.Protocol.{Pascal(m.Groups[1].Value)}.V{m.Groups[2].Value}";
            if (proto.Options?.CsharpNamespace != expected)
            {
                problems.Add($"{file.Name}: csharp_namespace should be {expected}");
            }

            if (proto.Syntax != "proto3")
            {
                problems.Add($"{file.Name}: must be proto3");
            }

            foreach (var s in proto.Service)
            {
                CheckPascal(problems, file.Name, "service", s.Name);
                foreach (var rpc in s.Method)
                {
                    CheckPascal(problems, file.Name, "rpc", rpc.Name);
                }
            }

            foreach (var msg in proto.MessageType)
            {
                CheckMessage(problems, file.Name, msg);
            }

            foreach (var e in proto.EnumType)
            {
                CheckEnum(problems, file.Name, e);
            }
        }

        return problems;
    }

    private static void CheckMessage(List<string> problems, string file, DescriptorProto msg)
    {
        CheckPascal(problems, file, "message", msg.Name);
        foreach (var f in msg.Field.Where(f => !SnakeCase().IsMatch(f.Name)))
        {
            problems.Add($"{file}: field {msg.Name}.{f.Name} isn't lower_snake_case");
        }

        foreach (var nested in msg.NestedType.Where(n => n.Options?.MapEntry != true))
        {
            CheckMessage(problems, file, nested);
        }

        foreach (var e in msg.EnumType)
        {
            CheckEnum(problems, file, e);
        }
    }

    private static void CheckEnum(List<string> problems, string file, EnumDescriptorProto e)
    {
        CheckPascal(problems, file, "enum", e.Name);
        var prefix = UpperSnake(e.Name) + "_";
        if (e.Value.FirstOrDefault(v => v.Number == 0) is not { } zero || zero.Name != prefix + "UNSPECIFIED")
        {
            problems.Add($"{file}: enum {e.Name} needs {prefix}UNSPECIFIED = 0");
        }

        foreach (var v in e.Value.Where(v => !v.Name.StartsWith(prefix, StringComparison.Ordinal) || !UpperSnakeCase().IsMatch(v.Name)))
        {
            problems.Add($"{file}: enum value {v.Name} should be UPPER_SNAKE_CASE starting {prefix}");
        }
    }

    private static void CheckPascal(List<string> problems, string file, string kind, string name)
    {
        if (!PascalCase().IsMatch(name))
        {
            problems.Add($"{file}: {kind} {name} isn't PascalCase");
        }
    }

    private static string Pascal(string s) => char.ToUpperInvariant(s[0]) + s[1..];

    private static string UpperSnake(string pascal) => UpperBoundary().Replace(pascal, "_$1").ToUpperInvariant();

    [GeneratedRegex(@"^datasynx\.([a-z]+)\.v([1-9][0-9]*)$")]
    private static partial Regex PackagePattern();

    [GeneratedRegex("^[a-z][a-z0-9]*(_[a-z0-9]+)*$")]
    private static partial Regex SnakeCase();

    [GeneratedRegex("^[A-Z][A-Z0-9]*(_[A-Z0-9]+)*$")]
    private static partial Regex UpperSnakeCase();

    [GeneratedRegex("^[A-Z][a-zA-Z0-9]*$")]
    private static partial Regex PascalCase();

    [GeneratedRegex("(?<=[a-z0-9])([A-Z])")]
    private static partial Regex UpperBoundary();
}
