using Google.Protobuf;
using System.Text.RegularExpressions;
using Google.Protobuf.Reflection;

namespace DataSynx.Protocol.Tests;

/// <summary>The protocol's contract: locked against accidental breaking changes, styled consistently, documented (F-4.1, D-47).</summary>
public sealed partial class ProtocolContractTests
{
    private const string LockName = "protocol-lock.txt";

    private static string SourceLockPath => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", LockName));

    private static IReadOnlyList<string> Current() => ProtocolContract.Facts(ProtocolContract.Files());

    [Fact]
    public void The_contract_matches_the_lock_and_changes_only_by_adding()
    {
        var path = Path.Combine(AppContext.BaseDirectory, LockName);
        var (breaks, locked) = ProtocolContract.Parse(File.ReadAllText(path));
        var current = Current();
        var breaking = ProtocolContract.BreakingChanges(locked, current);

        if (Environment.GetEnvironmentVariable("DSX_UPDATE_PROTOCOL_LOCK") == "1")
        {
            var accepted = Environment.GetEnvironmentVariable("DSX_ACCEPT_BREAKING_PROTOCOL");
            if (breaking.Count > 0 && string.IsNullOrWhiteSpace(accepted))
            {
                Assert.Fail("Not updating the lock: these changes break existing peers. Make them additive (or a new v2 package), or, before the first release only, set DSX_ACCEPT_BREAKING_PROTOCOL=\"D-nn: reason\".\n" + string.Join('\n', breaking));
            }

            var allBreaks = breaking.Count > 0 ? [.. breaks, ProtocolContract.BreakPrefix + accepted!.Trim()] : breaks;
            File.WriteAllText(SourceLockPath, ProtocolContract.Render(current, allBreaks));
            return;
        }

        Assert.True(breaking.Count == 0, "Breaking protocol changes (D-47):\n" + string.Join('\n', breaking));
        var added = current.Except(locked, StringComparer.Ordinal).ToList();
        Assert.True(added.Count == 0, $"The protocol changed (additively). Review, then regenerate {LockName} with DSX_UPDATE_PROTOCOL_LOCK=1 and commit it:\n" + string.Join('\n', added));
    }

    /// <summary>
    /// scripts/check.sh runs this with DSX_PROTOCOL_BASELINE pointing at the lock on origin/main: a breaking change between the two
    /// is allowed only if the new lock records it with a new '# break:' line (so it can't slip in by regenerating the lock).
    /// </summary>
    [Fact]
    public void A_breaking_change_since_the_baseline_is_recorded_in_the_lock()
    {
        var baseline = Environment.GetEnvironmentVariable("DSX_PROTOCOL_BASELINE");
        if (string.IsNullOrEmpty(baseline))
        {
            Assert.Skip("No baseline (scripts/check.sh sets DSX_PROTOCOL_BASELINE to the lock on origin/main).");
        }

        var (oldBreaks, oldFacts) = File.Exists(baseline) ? ProtocolContract.Parse(File.ReadAllText(baseline)) : ([], []);
        var (newBreaks, newFacts) = ProtocolContract.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, LockName)));
        Assert.True(newBreaks.Take(oldBreaks.Count).SequenceEqual(oldBreaks), "Recorded '# break:' lines may only be appended.");
        var breaking = ProtocolContract.BreakingChanges(oldFacts, newFacts);
        Assert.True(breaking.Count == 0 || newBreaks.Count > oldBreaks.Count, "Unrecorded breaking protocol changes since origin/main:\n" + string.Join('\n', breaking));
    }

    [Fact]
    public void Every_contract_follows_the_style_rules()
    {
        var problems = ProtocolContract.StyleViolations(ProtocolContract.Files());
        Assert.True(problems.Count == 0, string.Join('\n', problems));
    }

    [Fact]
    public void Every_service_has_a_client_and_a_server_base()
    {
        var assembly = typeof(Account.V1.AccountService).Assembly;
        var services = ProtocolContract.Files().SelectMany(f => f.Services).ToList();
        Assert.Equal(11, services.Count); // ten server services (with DiagnosticsService, F-8.14) and the agent's local AgentService
        foreach (var s in services)
        {
            var container = assembly.GetTypes().Single(t => t.FullName == ProtoToClr(s.File) + "." + s.Name);
            Assert.NotNull(container.GetNestedType(s.Name + "Base"));
            Assert.NotNull(container.GetNestedType(s.Name + "Client"));
        }
    }

    private static string ProtoToClr(FileDescriptor f) => f.ToProto().Options.CsharpNamespace;

    /// <summary>The API table in server-and-ops.md §1 lists exactly the services and RPCs that exist (AdminService: a selection).</summary>
    [Fact]
    public void The_api_table_in_the_architecture_docs_matches_the_contracts()
    {
        var doc = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "server-and-ops.md"));
        var section = doc[doc.IndexOf("## 1. API surface", StringComparison.Ordinal)..doc.IndexOf("## 2.", StringComparison.Ordinal)];
        var documented = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (Match row in TableRow().Matches(section))
        {
            documented[row.Groups["service"].Value] = [.. Backticked().Matches(row.Groups["rpcs"].Value).Select(m => m.Groups[1].Value)];
        }

        var actual = ProtocolContract.Files().SelectMany(f => f.Services).ToDictionary(s => s.Name, s => s.Methods.Select(m => m.Name).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        Assert.Equal(actual.Keys.Order(StringComparer.Ordinal), documented.Keys.Order(StringComparer.Ordinal));
        foreach (var (service, rpcs) in documented)
        {
            Assert.True(rpcs.IsSubsetOf(actual[service]), $"{service}: documented but not in the contract: {string.Join(", ", rpcs.Except(actual[service]))}");
            if (service != "AdminService")
            {
                Assert.True(actual[service].IsSubsetOf(rpcs), $"{service}: in the contract but not documented: {string.Join(", ", actual[service].Except(rpcs))}");
            }
        }
    }

    // ---- The breaking-change rules themselves ----

    private static readonly string[] Base =
    [
        "package datasynx.demo.v1 csharp=DataSynx.Protocol.Demo.V1",
        "service datasynx.demo.v1.DemoService",
        "rpc datasynx.demo.v1.DemoService.Get in=datasynx.demo.v1.GetRequest out=datasynx.demo.v1.GetResponse stream=none",
        "message datasynx.demo.v1.GetRequest",
        "field datasynx.demo.v1.GetRequest 1 name=id type=bytes label=singular oneof=-",
        "field datasynx.demo.v1.GetRequest 2 name=limit type=uint32 label=singular oneof=-",
        "message datasynx.demo.v1.GetResponse",
        "enum datasynx.demo.v1.Kind",
        "value datasynx.demo.v1.Kind 0 name=KIND_UNSPECIFIED",
        "value datasynx.demo.v1.Kind 1 name=KIND_A",
        "reserved datasynx.demo.v1.GetResponse 7-9",
    ];

    private static IReadOnlyList<string> Change(Func<IEnumerable<string>, IEnumerable<string>> edit) =>
        ProtocolContract.BreakingChanges(Base, [.. edit(Base)]);

    private static IEnumerable<string> Replace(IEnumerable<string> facts, string from, string to) =>
        facts.Select(f => f == from ? to : f);

    [Fact]
    public void Additions_are_not_breaking()
    {
        Assert.Empty(Change(f => f.Append("field datasynx.demo.v1.GetRequest 3 name=page type=string label=singular oneof=-")));
        Assert.Empty(Change(f => f.Append("rpc datasynx.demo.v1.DemoService.List in=datasynx.demo.v1.GetRequest out=datasynx.demo.v1.GetResponse stream=server")));
        Assert.Empty(Change(f => f.Append("value datasynx.demo.v1.Kind 2 name=KIND_B").Append("message datasynx.demo.v1.Other").Append("service datasynx.demo.v1.OtherService")));
        Assert.Empty(Change(f => f.Append("reserved datasynx.demo.v1.GetResponse 20-20")));
        Assert.Empty(Change(f => f.Append("package datasynx.extra.v1 csharp=DataSynx.Protocol.Extra.V1")));
        Assert.Empty(Change(f => f));
    }

    [Theory]
    [InlineData("field datasynx.demo.v1.GetRequest 2 name=limit type=uint32 label=singular oneof=-", "field datasynx.demo.v1.GetRequest 2 name=max type=uint32 label=singular oneof=-", "changed")]       // rename
    [InlineData("field datasynx.demo.v1.GetRequest 2 name=limit type=uint32 label=singular oneof=-", "field datasynx.demo.v1.GetRequest 2 name=limit type=uint64 label=singular oneof=-", "changed")]       // type
    [InlineData("field datasynx.demo.v1.GetRequest 2 name=limit type=uint32 label=singular oneof=-", "field datasynx.demo.v1.GetRequest 2 name=limit type=uint32 label=repeated oneof=-", "changed")]       // cardinality
    [InlineData("field datasynx.demo.v1.GetRequest 2 name=limit type=uint32 label=singular oneof=-", "field datasynx.demo.v1.GetRequest 2 name=limit type=uint32 label=optional oneof=-", "changed")]       // presence
    [InlineData("field datasynx.demo.v1.GetRequest 2 name=limit type=uint32 label=singular oneof=-", "field datasynx.demo.v1.GetRequest 2 name=limit type=uint32 label=singular oneof=choice", "changed")] // into a oneof
    [InlineData("field datasynx.demo.v1.GetRequest 2 name=limit type=uint32 label=singular oneof=-", "field datasynx.demo.v1.GetRequest 5 name=limit type=uint32 label=singular oneof=-", "removed without reserving")] // renumbered
    [InlineData("value datasynx.demo.v1.Kind 1 name=KIND_A", "value datasynx.demo.v1.Kind 1 name=KIND_AA", "changed")]
    [InlineData("rpc datasynx.demo.v1.DemoService.Get in=datasynx.demo.v1.GetRequest out=datasynx.demo.v1.GetResponse stream=none", "rpc datasynx.demo.v1.DemoService.Get in=datasynx.demo.v1.GetRequest out=datasynx.demo.v1.GetResponse stream=server", "changed")]
    [InlineData("rpc datasynx.demo.v1.DemoService.Get in=datasynx.demo.v1.GetRequest out=datasynx.demo.v1.GetResponse stream=none", "rpc datasynx.demo.v1.DemoService.Get in=datasynx.demo.v1.GetResponse out=datasynx.demo.v1.GetResponse stream=none", "changed")]
    [InlineData("package datasynx.demo.v1 csharp=DataSynx.Protocol.Demo.V1", "package datasynx.demo.v1 csharp=DataSynx.Protocol.Other.V1", "C# namespace changed")]
    [InlineData("reserved datasynx.demo.v1.GetResponse 7-9", "reserved datasynx.demo.v1.GetResponse 7-8", "no longer reserved")]
    public void Changing_an_existing_element_is_breaking(string from, string to, string expected)
    {
        var problems = Change(f => Replace(f, from, to));
        Assert.Contains(problems, p => p.Contains(expected, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("service datasynx.demo.v1.DemoService", "service datasynx.demo.v1.DemoService removed")]
    [InlineData("rpc datasynx.demo.v1.DemoService.Get in=datasynx.demo.v1.GetRequest out=datasynx.demo.v1.GetResponse stream=none", "rpc datasynx.demo.v1.DemoService.Get removed")]
    [InlineData("message datasynx.demo.v1.GetResponse", "message datasynx.demo.v1.GetResponse removed")]
    [InlineData("enum datasynx.demo.v1.Kind", "enum datasynx.demo.v1.Kind removed")]
    [InlineData("field datasynx.demo.v1.GetRequest 2 name=limit type=uint32 label=singular oneof=-", "removed without reserving its number")]
    [InlineData("value datasynx.demo.v1.Kind 1 name=KIND_A", "enum value datasynx.demo.v1.Kind 1")]
    [InlineData("package datasynx.demo.v1 csharp=DataSynx.Protocol.Demo.V1", "package datasynx.demo.v1 removed")]
    public void Removing_an_element_is_breaking(string removed, string expected)
    {
        var problems = Change(f => f.Where(x => x != removed));
        Assert.Contains(problems, p => p.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void Removing_a_field_or_value_whose_number_is_now_reserved_is_not_breaking()
    {
        Assert.Empty(Change(f => f.Where(x => !x.StartsWith("field datasynx.demo.v1.GetRequest 2 ", StringComparison.Ordinal)).Append("reserved datasynx.demo.v1.GetRequest 2-2")));
        Assert.Empty(Change(f => f.Where(x => !x.StartsWith("value datasynx.demo.v1.Kind 1 ", StringComparison.Ordinal)).Append("reserved datasynx.demo.v1.Kind 1-3")));

        // Reserving only the name doesn't protect the number.
        Assert.NotEmpty(Change(f => f.Where(x => !x.StartsWith("field datasynx.demo.v1.GetRequest 2 ", StringComparison.Ordinal)).Append("reserved-name datasynx.demo.v1.GetRequest limit")));

        // A removed message reports itself once, not each of its fields.
        var gone = Change(f => f.Where(x => !x.Contains("GetRequest", StringComparison.Ordinal) || x.StartsWith("rpc", StringComparison.Ordinal)));
        Assert.Equal(["message datasynx.demo.v1.GetRequest removed"], gone);
    }

    [Fact]
    public void The_lock_round_trips_and_records_accepted_breaks()
    {
        var text = ProtocolContract.Render(Base, ["# break: D-99: test"]);
        var (breaks, facts) = ProtocolContract.Parse(text.Replace("\n", "\r\n", StringComparison.Ordinal));
        Assert.Equal(["# break: D-99: test"], breaks);
        Assert.Equal(Base, facts);
        Assert.Throws<FormatException>(() => ProtocolContract.BreakingChanges(["mystery line"], Base));
    }

    [Fact]
    public void The_facts_describe_fields_precisely()
    {
        var facts = Current();
        Assert.Contains("field datasynx.namespace.v1.Operation 5 name=delete type=datasynx.namespace.v1.DeleteNode label=singular oneof=op", facts);
        Assert.Contains("field datasynx.sharing.v1.UpdateLinkRequest 2 name=expires_unix_seconds type=int64 label=optional oneof=-", facts);
        Assert.Contains("field datasynx.transfer.v1.Ticket 3 name=headers type=datasynx.transfer.v1.Ticket.HeadersEntry label=repeated oneof=-", facts);
        Assert.Contains("field datasynx.transfer.v1.Ticket.HeadersEntry 2 name=value type=string label=singular oneof=-", facts);
        Assert.Contains("rpc datasynx.namespace.v1.NamespaceService.WatchChanges in=datasynx.namespace.v1.WatchChangesRequest out=datasynx.namespace.v1.ChangeSignal stream=server", facts);
        Assert.Contains("value datasynx.namespace.v1.NodeKind 3 name=NODE_KIND_MOUNT", facts);
        Assert.Contains("package datasynx.namespace.v1 csharp=DataSynx.Protocol.Namespace.V1", facts);
        Assert.Equal(facts.Order(StringComparer.Ordinal), facts);
        Assert.Equal(facts.Count, facts.Distinct().Count());
    }

    // ---- Facts and style on hand-built descriptors ----

    private static FileDescriptor Build(FileDescriptorProto proto) =>
        FileDescriptor.BuildFromByteStrings([proto.ToByteString()]).Single();

    private static FileDescriptorProto Demo(string package = "datasynx.demo.v1", string csharp = "DataSynx.Protocol.Demo.V1", string? path = null) => new()
    {
        Name = path ?? package.Replace('.', '/') + "/demo.proto",
        Package = package,
        Syntax = "proto3",
        Options = new Google.Protobuf.Reflection.FileOptions { CsharpNamespace = csharp },
    };

    [Fact]
    public void Reserved_ranges_are_recorded_inclusively_for_messages_and_enums()
    {
        var proto = Demo();
        var msg = new DescriptorProto { Name = "Thing" };
        msg.ReservedRange.Add(new DescriptorProto.Types.ReservedRange { Start = 5, End = 8 }); // end-exclusive in descriptors
        msg.ReservedName.Add("old_name");
        msg.Field.Add(new FieldDescriptorProto { Name = "id", Number = 1, Type = FieldDescriptorProto.Types.Type.Bytes, Label = FieldDescriptorProto.Types.Label.Optional });
        proto.MessageType.Add(msg);
        var e = new EnumDescriptorProto { Name = "Color" };
        e.Value.Add(new EnumValueDescriptorProto { Name = "COLOR_UNSPECIFIED", Number = 0 });
        e.ReservedRange.Add(new EnumDescriptorProto.Types.EnumReservedRange { Start = 3, End = 4 });           // inclusive in descriptors
        proto.EnumType.Add(e);

        var facts = ProtocolContract.Facts([Build(proto)]);
        Assert.Contains("reserved datasynx.demo.v1.Thing 5-7", facts);
        Assert.Contains("reserved-name datasynx.demo.v1.Thing old_name", facts);
        Assert.Contains("reserved datasynx.demo.v1.Color 3-4", facts);
        Assert.Contains("field datasynx.demo.v1.Thing 1 name=id type=bytes label=singular oneof=-", facts);
        Assert.Empty(ProtocolContract.StyleViolations([Build(proto)]));

        // Removing field 6 would be fine here; field 8 is not reserved.
        var withField = facts.Append("field datasynx.demo.v1.Thing 6 name=x type=bytes label=singular oneof=-").Append("field datasynx.demo.v1.Thing 8 name=y type=bytes label=singular oneof=-").Order(StringComparer.Ordinal).ToList();
        var problems = ProtocolContract.BreakingChanges(withField, facts);
        Assert.Equal(["field datasynx.demo.v1.Thing 8 (name=y type=bytes label=singular oneof=-) removed without reserving its number"], problems);
    }

    [Fact]
    public void Style_violations_are_reported()
    {
        var proto = Demo(csharp: "DataSynx.Protocol.Wrong.V1", path: "elsewhere/demo.proto");
        var msg = new DescriptorProto { Name = "lower_message" };
        msg.Field.Add(new FieldDescriptorProto { Name = "camelCase", Number = 1, Type = FieldDescriptorProto.Types.Type.Bytes, Label = FieldDescriptorProto.Types.Label.Optional });
        proto.MessageType.Add(msg);
        var e = new EnumDescriptorProto { Name = "Color" };
        e.Value.Add(new EnumValueDescriptorProto { Name = "NONE", Number = 0 });
        e.Value.Add(new EnumValueDescriptorProto { Name = "COLOR_red", Number = 1 });
        proto.EnumType.Add(e);
        var svc = new ServiceDescriptorProto { Name = "demoService" };
        proto.Service.Add(svc);

        var problems = ProtocolContract.StyleViolations([Build(proto)]);
        Assert.Contains(problems, p => p.Contains("path doesn't match", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("csharp_namespace should be DataSynx.Protocol.Demo.V1", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("message lower_message isn't PascalCase", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("camelCase isn't lower_snake_case", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("needs COLOR_UNSPECIFIED = 0", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("COLOR_red", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("service demoService", StringComparison.Ordinal));
        Assert.Contains(ProtocolContract.StyleViolations([Build(Demo(package: "datasynx.demo", csharp: "X"))]), p => p.Contains("isn't datasynx.<area>.v<N>", StringComparison.Ordinal));
        Assert.Contains(ProtocolContract.StyleViolations([Build(Demo(package: "acme.demo.v1", csharp: "X"))]), p => p.Contains("isn't datasynx.<area>.v<N>", StringComparison.Ordinal));
    }

    [GeneratedRegex(@"^\| `(?<service>[A-Za-z]+Service)` \| (?<rpcs>.+) \|\s*$", RegexOptions.Multiline)]
    private static partial Regex TableRow();

    [GeneratedRegex("`([A-Z][A-Za-z]+)`")]
    private static partial Regex Backticked();
}
