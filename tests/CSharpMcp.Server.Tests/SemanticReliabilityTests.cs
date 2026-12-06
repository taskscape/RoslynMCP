using System.Reflection;
using System.Text.Json;
using CSharpMcp.Analysis;
using CSharpMcp.Infrastructure;
using CSharpMcp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CSharpMcp.Tests;

public sealed class SemanticReliabilityTests : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string root = Path.Combine(Path.GetTempPath(), "CSharpMcp.Tests", Guid.NewGuid().ToString("N"));
    private readonly SolutionWorkspaceCache cache;
    private readonly RoslynAnalysisService analysis;

    public SemanticReliabilityTests()
    {
        MsBuildBootstrap.Register();
        Directory.CreateDirectory(root);
        var trust = new SolutionTrustStore(Path.Combine(root, "trust.json"), NullLogger<SolutionTrustStore>.Instance);
        trust.Trust(root, persist: false);
        cache = new SolutionWorkspaceCache(NullLogger<SolutionWorkspaceCache>.Instance, trust);
        analysis = new RoslynAnalysisService(cache);
    }

    [Fact]
    public async Task UnusedSymbolAuditCountsCallsInGeneratedDocuments()
    {
        var references = new[]
        {
            typeof(object).Assembly.Location,
            typeof(ISourceGenerator).Assembly.Location,
            Assembly.Load("System.Runtime").Location
        }.Select(path => MetadataReference.CreateFromFile(path));
        var generatorCompilation = CSharpCompilation.Create("CallGenerator",
        [
            CSharpSyntaxTree.ParseText("""
                using Microsoft.CodeAnalysis;

                [Generator]
                public sealed class CallGenerator : ISourceGenerator
                {
                    public void Initialize(GeneratorInitializationContext context) { }
                    public void Execute(GeneratorExecutionContext context) =>
                        context.AddSource("Calls.g.cs", "partial class Sample { private static void GeneratedCaller() => Live(); }");
                }
                """)
        ],
        references,
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var emitted = generatorCompilation.Emit(Path.Combine(root, "CallGenerator.dll"));
        Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));

        var project = Write("Fixture.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><Analyzer Include="CallGenerator.dll" /></ItemGroup>
            </Project>
            """);
        Write("Sample.cs", """
            public partial class Sample
            {
                private static void Live() { }
                private static void Dead() { }
            }
            """);

        var data = Serialize(await analysis.AuditUnusedSymbolsAsync(
            project, null, false, "Method", 50, 50, 3, CancellationToken.None)).GetProperty("data");
        var candidate = Assert.Single(data.GetProperty("candidates").EnumerateArray());
        Assert.Equal("M:Sample.Dead", candidate.GetProperty("symbol").GetProperty("id").GetString());
        Assert.Equal(1, data.GetProperty("classifications").GetProperty("productionReferenced").GetInt32());
    }

    [Fact]
    public async Task EventFlowUsesBoundEventTargetsAndTruncatesOnlyMatchingActions()
    {
        var project = Write("Fixture.csproj", ProjectXml);
        Write("Sample.cs", """
            using System;
            public class Sample
            {
                public event Action Changed;
                public event Action Other;
                private static void Handler() { }
                public void Exercise()
                {
                    Other += Changed;
                    Other -= Changed;
                    Changed += Handler;
                    Changed -= Handler;
                    this.Changed?.Invoke();
                    Changed.Invoke();
                    Changed();
                }
            }
            """);

        var result = Serialize(await analysis.GetEventFlowAsync(
            project, "E:Sample.Changed", null, null, 50, CancellationToken.None));
        var actions = result.GetProperty("data").GetProperty("actions").EnumerateArray().ToArray();
        Assert.Equal(new[] { "reference", "reference", "subscribe", "unsubscribe", "raise", "raise", "raise" },
            actions.Select(item => item.GetProperty("action").GetString()));
        Assert.All(actions[2..4], item => Assert.Equal("M:Sample.Handler", item.GetProperty("handler").GetProperty("id").GetString()));
        Assert.All(actions[..2], item => Assert.True(
            !item.TryGetProperty("handler", out var handler) || handler.ValueKind == JsonValueKind.Null));

        var exact = Serialize(await analysis.GetEventFlowAsync(
            project, "E:Sample.Changed", null, "raise", 3, CancellationToken.None));
        Assert.Equal(3, exact.GetProperty("data").GetProperty("actions").GetArrayLength());
        Assert.False(exact.GetProperty("truncated").GetBoolean());
        var bounded = Serialize(await analysis.GetEventFlowAsync(
            project, "E:Sample.Changed", null, "raise", 2, CancellationToken.None));
        Assert.Equal(2, bounded.GetProperty("data").GetProperty("actions").GetArrayLength());
        Assert.True(bounded.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task AttributeUsageFindsEachDecoratedFieldAndIgnoresTypeExpressions()
    {
        var project = Write("Fixture.csproj", ProjectXml);
        Write("Sample.cs", """
            using System;
            public sealed class MarkAttribute : Attribute { }
            public sealed class OtherAttribute(Type type) : Attribute { }

            [Other(typeof(MarkAttribute))]
            public class Sample
            {
                [Mark] private int count1, count2;
                [Mark] private event Action first, second;
                [return: Mark] public int Get() => count1 + count2;
            }
            """);

        var result = Serialize(await analysis.GetAttributeUsageAsync(
            project, "T:MarkAttribute", null, null, false, false, 50, CancellationToken.None));
        var data = result.GetProperty("data");
        Assert.Equal(5, data.GetProperty("directCount").GetInt32());
        var usages = data.GetProperty("usages").EnumerateArray().ToArray();
        Assert.Equal(new[] { "E:Sample.first", "E:Sample.second", "F:Sample.count1", "F:Sample.count2", "M:Sample.Get" },
            usages.Select(item => item.GetProperty("target").GetProperty("id").GetString()).Order(StringComparer.Ordinal));
        Assert.All(usages, item => Assert.Equal("M:MarkAttribute.#ctor", item.GetProperty("constructor").GetProperty("id").GetString()));

        var fields = Serialize(await analysis.GetAttributeUsageAsync(
            project, "T:MarkAttribute", null, "Field", false, false, 50, CancellationToken.None));
        Assert.Equal(2, fields.GetProperty("data").GetProperty("directCount").GetInt32());
    }

    [Fact]
    public async Task ObsoleteMigrationGroupsUseBoundNamedConstructorArguments()
    {
        var project = Write("Fixture.csproj", ProjectXml);
        Write("Sample.cs", """
            using System;
            [Obsolete(error: true, message: "upgrade")] public class Critical { }
            [Obsolete("replace", false)] public class Advisory { }
            """);

        var result = Serialize(await analysis.GetAttributeUsageAsync(
            project, "T:System.ObsoleteAttribute", null, null, false, true, 50, CancellationToken.None));
        var groups = result.GetProperty("data").GetProperty("migrationGroups").EnumerateArray().ToArray();
        Assert.Equal(2, groups.Length);
        Assert.True(groups[0].GetProperty("isError").GetBoolean());
        Assert.Equal("upgrade", groups[0].GetProperty("message").GetString());
        Assert.False(groups[1].GetProperty("isError").GetBoolean());
        Assert.Equal("replace", groups[1].GetProperty("message").GetString());
    }

    [Fact]
    public async Task ConstructionOptionsDistinguishMissingReferencesFromInaccessibleMembers()
    {
        Write("Library/Library.csproj", ProjectXml);
        Write("Library/Service.cs", """
            public class Service
            {
                public Service() { }
                internal Service(int value) { }
                private Service(string value) { }
                public static Service Create() => new();
                internal static Service CreateInternal() => new();
            }
            """);
        Write("Unrelated/Unrelated.csproj", ProjectXml);
        Write("Consumer/Consumer.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Library/Library.csproj" /></ItemGroup>
            </Project>
            """);
        var solution = Write("Fixture.slnx", """
            <Solution>
              <Project Path="Library/Library.csproj" />
              <Project Path="Unrelated/Unrelated.csproj" />
              <Project Path="Consumer/Consumer.csproj" />
            </Solution>
            """);

        var unrelated = Serialize(await analysis.GetConstructionOptionsAsync(
            solution, "T:Service", "Library", "Unrelated", 50, CancellationToken.None)).GetProperty("data");
        var unrelatedMembers = unrelated.GetProperty("constructors").EnumerateArray()
            .Concat(unrelated.GetProperty("factories").EnumerateArray()).ToArray();
        Assert.Equal(5, unrelatedMembers.Length);
        Assert.All(unrelatedMembers, item =>
        {
            Assert.False(item.GetProperty("accessibleFromProject").GetBoolean());
            Assert.Equal("unreachable", item.GetProperty("accessibilityFromProject").GetString());
        });

        var consumer = Serialize(await analysis.GetConstructionOptionsAsync(
            solution, "T:Service", "Library", "Consumer", 50, CancellationToken.None)).GetProperty("data");
        var consumerMembers = consumer.GetProperty("constructors").EnumerateArray()
            .Concat(consumer.GetProperty("factories").EnumerateArray()).ToArray();
        Assert.Equal(5, consumerMembers.Length);
        Assert.All(consumerMembers, item =>
        {
            var isPublic = item.GetProperty("symbol").GetProperty("id").GetString() is "M:Service.#ctor" or "M:Service.Create";
            Assert.Equal(isPublic, item.GetProperty("accessibleFromProject").GetBoolean());
            Assert.Equal(isPublic ? "accessible" : "inaccessible", item.GetProperty("accessibilityFromProject").GetString());
        });
    }

    [Theory]
    [InlineData("enabled", "!enabled", "read")]
    [InlineData("index", "values[index]", "read")]
    [InlineData("holder", "holder.Value", "read")]
    [InlineData("value", "value = 4", "write")]
    [InlineData("value", "value++", "readwrite")]
    [InlineData("value", "Use(ref value)", "readwrite")]
    [InlineData("value", "Assign(out value)", "write")]
    public async Task ReferencesAndImpactDistinguishMutationsFromTheirOperands(string name, string excerpt, string kind)
    {
        var project = Write("Fixture.csproj", ProjectXml);
        Write("Source.cs", """
            public class Fixture
            {
                private bool enabled;
                private int index;
                private int[] values = new int[1];
                private class Holder { public int Value; }
                private Holder holder = new Holder();
                private int value;
                public void Run()
                {
                    _ = !enabled;
                    values[index] = 3;
                    holder.Value = 3;
                    value = 4;
                    value++;
                    Use(ref value);
                    Assign(out value);
                }
                private static void Use(ref int n) => n++;
                private static void Assign(out int n) => n = 0;
            }
            """);
        var symbol = $"F:Fixture.{name}";
        var references = Serialize(await analysis.FindReferencesAsync(project, symbol, null, null, false, 50, CancellationToken.None));
        var impact = Serialize(await analysis.GetAffectedSymbolsAsync(project, symbol, null, 50, 50, 50, 50, 50, 50, CancellationToken.None));
        foreach (var result in new[] { references, impact })
        {
            var item = Assert.Single(result.GetProperty("data").GetProperty("references").EnumerateArray(), entry =>
                entry.GetProperty("location").GetProperty("excerpt").GetString()!.Contains(excerpt, StringComparison.Ordinal));
            Assert.Equal(kind, Assert.Single(item.GetProperty("kinds").EnumerateArray()).GetString());
        }
    }

    [Fact]
    public async Task TypeUsageDistinguishesPublicSignaturesAndBoundRegistrationsFromMethodBodies()
    {
        var project = Write("Fixture.csproj", ProjectXml);
        Write("Source.cs", """
            using System;
            using System.Collections.Generic;
            public class Service { }
            public class Fixture
            {
                public Service PublicApi(Service service) => service;
                private Service PrivateApi(Service service) => service;
                private void Run()
                {
                    _ = typeof(Service);
                    new List<Type>().Add(typeof(Service));
                    AddSingleton<Service>();
                }
                private static void AddSingleton<T>() { }
            }
            internal class InternalContainer { public Service HiddenApi(Service service) => service; }
            """);
        var result = Serialize(await analysis.GetTypeUsageAsync(project, "T:Service", null, 50, CancellationToken.None));
        var usages = result.GetProperty("data").GetProperty("usages").EnumerateArray().ToArray();
        foreach (var (excerpt, role) in new[]
        {
            ("PublicApi", "api-signature"), ("PrivateApi", "type-reference"), ("HiddenApi", "type-reference"),
            ("_ = typeof", "type-reference"), ("List<Type>().Add", "type-reference"), ("AddSingleton<Service>", "di-registration-candidate")
        })
        {
            var matching = usages.Where(usage => usage.GetProperty("location").GetProperty("excerpt").GetString()!
                .Contains(excerpt, StringComparison.Ordinal)).ToArray();
            Assert.NotEmpty(matching);
            Assert.All(matching, usage => Assert.Equal(role, usage.GetProperty("role").GetString()));
        }
    }

    [Fact]
    public async Task CallHierarchyDistinguishesAndResolvesSameNamedLocalFunctions()
    {
        var project = Write("Fixture.csproj", ProjectXml);
        Write("Source.cs", """
            public static class Fixture
            {
                public static void Run() { Left(); Right(); }
                private static void Left() { void Local() => One(); Local(); }
                private static void Right() { void Local() => Two(); Local(); }
                private static void One() { }
                private static void Two() { }
            }
            """);
        var graph = Serialize(await analysis.GetCallHierarchyAsync(project, "M:Fixture.Run", null, "callees", 3, 50, CancellationToken.None));
        var edges = graph.GetProperty("data").GetProperty("edges").EnumerateArray().ToArray();
        var localEdges = edges.Where(edge => edge.GetProperty("from").GetProperty("id").GetString()!.StartsWith("L:", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, localEdges.Length);
        Assert.Equal(2, localEdges.Select(edge => edge.GetProperty("from").GetProperty("id").GetString()).Distinct().Count());
        Assert.Equal(new[] { "M:Fixture.One", "M:Fixture.Two" }, localEdges.Select(edge =>
            edge.GetProperty("to").GetProperty("id").GetString()).Order().ToArray());
        foreach (var edge in localEdges)
        {
            var id = edge.GetProperty("from").GetProperty("id").GetString()!;
            var local = Serialize(await analysis.GetCallHierarchyAsync(project, id, null, "callees", 1, 50, CancellationToken.None));
            Assert.Equal(id, local.GetProperty("data").GetProperty("root").GetProperty("id").GetString());
        }
    }

    [Theory]
    [InlineData(false, 0, 1)]
    [InlineData(true, 1, 2)]
    public async Task AttributeInheritanceHonorsCloserDeclarations(bool allowMultiple, int derivedCount, int leafCount)
    {
        var project = Write("Fixture.csproj", ProjectXml);
        Write("Source.cs", $$"""
            using System;
            [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = true, AllowMultiple = {{(allowMultiple ? "true" : "false")}})]
            public class MarkerAttribute : Attribute { public MarkerAttribute(int value) { } }
            [Marker(1)] public class Parent { [Marker(3)] public virtual void Run() { } }
            [Marker(2)] public class Child : Parent { [Marker(4)] public override void Run() { } }
            public class Leaf : Child { public override void Run() { } }
            """);
        var result = Serialize(await analysis.GetAttributeUsageAsync(project, "T:MarkerAttribute", null, null, true, false, 50, CancellationToken.None));
        var inherited = result.GetProperty("data").GetProperty("usages").EnumerateArray()
            .Where(item => item.GetProperty("inherited").GetBoolean()).ToLookup(item => item.GetProperty("target").GetProperty("id").GetString());
        Assert.Equal(derivedCount, inherited["T:Child"].Count());
        Assert.Equal(derivedCount, inherited["M:Child.Run"].Count());
        Assert.Equal(leafCount, inherited["T:Leaf"].Count());
        Assert.Equal(leafCount, inherited["M:Leaf.Run"].Count());
        Assert.Contains(inherited["T:Leaf"], item => item.GetProperty("inheritedFrom").GetProperty("id").GetString() == "T:Child");
        Assert.Contains(inherited["M:Leaf.Run"], item => item.GetProperty("inheritedFrom").GetProperty("id").GetString() == "M:Child.Run");
    }

    [Fact]
    public async Task ConstructionOptionsReportInheritedRequirementsForEachConstructor()
    {
        var project = Write("Fixture.csproj", ProjectXml);
        Write("Source.cs", """
            using System.Diagnostics.CodeAnalysis;
            public class Parent
            {
                public required string Name { get; init; }
                public virtual required string Code { get; init; }
            }
            public class Child : Parent
            {
                public override required string Code { get; init; }
                public Child() { }
                [SetsRequiredMembers] public Child(string name) { Name = name; Code = name; }
            }
            """);
        var result = Serialize(await analysis.GetConstructionOptionsAsync(project, "T:Child", null, null, 50, CancellationToken.None));
        var data = result.GetProperty("data");
        var memberIds = data.GetProperty("requiredMembers").EnumerateArray().Select(member => member.GetProperty("id").GetString()).Order().ToArray();
        Assert.Equal(new[] { "P:Child.Code", "P:Parent.Name" }, memberIds);
        var constructors = data.GetProperty("constructors").EnumerateArray().ToArray();
        var annotated = Assert.Single(constructors, constructor => constructor.GetProperty("setsRequiredMembers").GetBoolean());
        Assert.Empty(annotated.GetProperty("requiredMemberIds").EnumerateArray());
        var ordinary = Assert.Single(constructors, constructor => !constructor.GetProperty("setsRequiredMembers").GetBoolean());
        Assert.Equal(memberIds, ordinary.GetProperty("requiredMemberIds").EnumerateArray().Select(item => item.GetString()).Order().ToArray());
    }

    [Fact]
    public async Task SignatureOnlySourceOmitsTypeAndExpressionBodies()
    {
        var project = Write("Fixture.csproj", ProjectXml);
        Write("Source.cs", """
            public class Sample { public Sample() => System.GC.KeepAlive(this); public int Body() => 47; }
            public record Item(int Value) { public int Body() => 801; }
            public record Empty(int Value);
            """);
        var result = Serialize(await analysis.GetSymbolSourceAsync(project, ["T:Sample", "M:Sample.#ctor", "T:Item", "T:Empty"],
            null, false, 30, 2_000, CancellationToken.None));
        var sources = result.GetProperty("data").GetProperty("items").EnumerateArray().Select(item =>
            Assert.Single(item.GetProperty("declarations").EnumerateArray()).GetProperty("source").GetString()!.Trim()).ToArray();
        Assert.Equal(new[] { "public class Sample", "public Sample()", "public record Item(int Value)", "public record Empty(int Value);" }, sources);
    }

    [Theory]
    [InlineData(2_000, false)]
    [InlineData(2_001, true)]
    public async Task TestImpactReportsWhenItsReferenceScanIsIncomplete(int references, bool truncated)
    {
        var project = Write("Fixture.csproj", ProjectXml);
        var calls = string.Concat(Enumerable.Repeat("Changed();\n", references));
        Write("Source.cs", "public class Fixture { public static void Changed() { } public static void Run() { " + calls + " } }");
        var result = Serialize(await analysis.GetTestImpactAsync(project, ["M:Fixture.Changed"], null, null, 1, 50, CancellationToken.None));
        Assert.Equal(truncated, result.GetProperty("truncated").GetBoolean());
        var data = result.GetProperty("data");
        Assert.Equal(truncated, data.GetProperty("referencesTruncated").GetBoolean());
        Assert.Equal(2_000, data.GetProperty("traversedReferences").GetInt32());
        Assert.Empty(data.GetProperty("tests").EnumerateArray());
    }

    private string Write(string relativePath, string text)
    {
        var path = Path.GetFullPath(relativePath, root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private static JsonElement Serialize(object value) => JsonSerializer.SerializeToElement(value, JsonOptions);

    private const string ProjectXml = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
        </Project>
        """;

    public void Dispose()
    {
        cache.Dispose();
        Directory.Delete(root, recursive: true);
    }
}
