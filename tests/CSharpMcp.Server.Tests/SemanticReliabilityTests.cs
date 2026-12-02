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
