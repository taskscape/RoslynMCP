using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json;
using CSharpMcp.Analysis;
using CSharpMcp.Infrastructure;
using CSharpMcp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using Xunit;

namespace CSharpMcp.Tests;

public sealed class RoslynToolReliabilityTests : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string root = Path.Combine(Path.GetTempPath(), "CSharpMcp.Tests", Guid.NewGuid().ToString("N"));
    private readonly SolutionWorkspaceCache cache;
    private readonly RoslynAnalysisService analysis;

    public RoslynToolReliabilityTests()
    {
        MsBuildBootstrap.Register();
        Directory.CreateDirectory(root);
        var trust = new SolutionTrustStore(Path.Combine(root, "trust.json"), NullLogger<SolutionTrustStore>.Instance);
        trust.Trust(root, persist: false);
        cache = new SolutionWorkspaceCache(NullLogger<SolutionWorkspaceCache>.Instance, trust);
        analysis = new RoslynAnalysisService(cache);
    }

    [Fact]
    public async Task DiagnosticToolsUseAdditionalFilesAndAnalyzerConfiguration()
    {
        var analyzerPath = Path.Combine(root, "PolicyAnalyzer.dll");
        var references = new[]
        {
            typeof(object).Assembly.Location,
            typeof(ImmutableArray<>).Assembly.Location,
            typeof(DiagnosticAnalyzer).Assembly.Location,
            Assembly.Load("System.Runtime").Location
        }.Distinct(StringComparer.Ordinal).Select(path => MetadataReference.CreateFromFile(path));
        var analyzerCompilation = CSharpCompilation.Create("PolicyAnalyzer",
        [
            CSharpSyntaxTree.ParseText("""
                using System.Collections.Immutable;
                using Microsoft.CodeAnalysis;
                using Microsoft.CodeAnalysis.Diagnostics;

                [DiagnosticAnalyzer(LanguageNames.CSharp)]
                public sealed class PolicyAnalyzer : DiagnosticAnalyzer
                {
                    private static readonly DiagnosticDescriptor Rule =
                        new("AUDIT001", "Policy", "Policy is {0}", "Policy", DiagnosticSeverity.Warning, true);

                    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

                    public override void Initialize(AnalysisContext context)
                    {
                        context.EnableConcurrentExecution();
                        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
                        context.RegisterSyntaxTreeAction(ctx =>
                        {
                            if (ctx.Options.AdditionalFiles.Length == 1 &&
                                ctx.Options.AnalyzerConfigOptionsProvider.GetOptions(ctx.Tree)
                                    .TryGetValue("audit_policy", out var policy) &&
                                ctx.Options.AdditionalFiles[0].GetText(ctx.CancellationToken)?.ToString() == policy)
                            {
                                ctx.ReportDiagnostic(Diagnostic.Create(Rule, ctx.Tree.GetRoot().GetLocation(), policy));
                            }
                        });
                    }
                }
                """)
        ],
        references,
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var emitted = analyzerCompilation.Emit(analyzerPath);
        Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));

        var project = Write("Fixture.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <EnableNETAnalyzers>false</EnableNETAnalyzers>
              </PropertyGroup>
              <ItemGroup>
                <Analyzer Include="PolicyAnalyzer.dll" />
                <AdditionalFiles Include="policy.txt" />
              </ItemGroup>
            </Project>
            """);
        Write("policy.txt", "enabled");
        Write(".editorconfig", """
            root = true

            [*.cs]
            audit_policy = enabled
            """);
        Write("Subject.cs", "public sealed class Subject { }");
        Write("Suppressed.cs", """
            #pragma warning disable AUDIT001
            public sealed class Suppressed { }
            """);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        // The analyzer assembly stays loaded for the life of the server on Windows.
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "configured-analyzer-test",
            Command = "dotnet",
            Arguments = [typeof(RoslynAnalysisService).Assembly.Location],
            EnvironmentVariables = new Dictionary<string, string?>
            {
                ["CSHARPMCP_LOG_DIRECTORY"] = Path.Combine(root, "logs")
            },
            ShutdownTimeout = TimeSpan.FromSeconds(5)
        });
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: timeout.Token);
        var trust = await client.CallToolAsync("trust_solution", new Dictionary<string, object?>
        {
            ["workspacePath"] = project,
            ["persist"] = false
        }, cancellationToken: timeout.Token);
        Assert.False(trust.IsError ?? false);
        var arguments = new Dictionary<string, object?>
        {
            ["workspacePath"] = project,
            ["minimumSeverity"] = "warning",
            ["includeAnalyzers"] = true,
            ["diagnosticIds"] = "AUDIT001"
        };
        var response = await client.CallToolAsync("diagnostics", arguments, cancellationToken: timeout.Token);
        var diagnostics = Assert.IsType<JsonElement>(response.StructuredContent);
        var diagnostic = Assert.Single(diagnostics.GetProperty("data").GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("Policy is enabled", diagnostic.GetProperty("message").GetString());
        arguments["includeSuppressed"] = true;
        var suppressedResponse = await client.CallToolAsync("diagnostics", arguments, cancellationToken: timeout.Token);
        var withSuppressed = Assert.IsType<JsonElement>(suppressedResponse.StructuredContent);
        Assert.Contains(withSuppressed.GetProperty("data").GetProperty("diagnostics").EnumerateArray(),
            item => item.GetProperty("isSuppressed").GetBoolean());
        var baselineResponse = await client.CallToolAsync("diagnostics_delta", new Dictionary<string, object?>
        {
            ["workspacePath"] = project,
            ["minimumSeverity"] = "warning",
            ["includeAnalyzers"] = true
        }, cancellationToken: timeout.Token);
        var baseline = Assert.IsType<JsonElement>(baselineResponse.StructuredContent);
        Assert.Equal(1, baseline.GetProperty("data").GetProperty("diagnosticCount").GetInt32());
    }

    [Fact]
    public async Task StackFramesResolveTheMethodAndIsolateAnInvalidLine()
    {
        var project = Write("Fixture.csproj", ProjectXml);
        var source = Write("Subject.cs", """
            namespace Fixture;
            public class Subject
            {
                public int CallOrder() => 5;
                public int Overload(int value) => value;
                public string Overload(string value) => value;
            }
            """);
        var trace = $"""
            at Fixture.Subject.CallOrder() in {source}:line 4
            at Fixture.Subject.Overload(Int32 value)
            at Fixture.Subject.Overload(String value) in {source}:line 9999999999
            at Fixture.Subject.Overload(System.String value)
            """;

        var result = Serialize(await analysis.ResolveStackTraceAsync(project, trace, 4, CancellationToken.None));
        var frames = result.GetProperty("data").GetProperty("frames");
        Assert.Equal("M:Fixture.Subject.CallOrder", frames[0].GetProperty("symbol").GetProperty("id").GetString());
        Assert.Equal("M:Fixture.Subject.Overload(System.Int32)", frames[1].GetProperty("symbol").GetProperty("id").GetString());
        Assert.Equal("invalid", frames[2].GetProperty("status").GetString());
        Assert.Equal("M:Fixture.Subject.Overload(System.String)", frames[3].GetProperty("symbol").GetProperty("id").GetString());
        Assert.False(result.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task WorkspaceHealthResolvesFilterProjectsFromTheSolutionDirectory()
    {
        var project = Write("App/App.csproj", ProjectXml);
        Write("App/Subject.cs", "public sealed class Subject { }");
        Write("Fixture.slnx", """<Solution><Project Path="App/App.csproj" /></Solution>""");
        var filter = Write("filters/Fixture.slnf", """
            { "solution": { "path": "../Fixture.slnx", "projects": ["App/App.csproj"] } }
            """);

        var result = Serialize(await analysis.GetWorkspaceHealthAsync(filter, "Debug", null, true, 10, CancellationToken.None));
        var data = result.GetProperty("data");
        var expected = Assert.Single(data.GetProperty("expectedProjectPaths").EnumerateArray());
        Assert.Equal(project, expected.GetString());
        Assert.Empty(data.GetProperty("skippedProjectPaths").EnumerateArray());
        Assert.True(data.GetProperty("completeEnoughForSemanticQueries").GetBoolean());
    }

    [Theory]
    [InlineData("public class A { } public class B { }", true, 1, 0)]
    [InlineData("#if ONE\nprivate disabled\n#endif\n#if TWO\nmore disabled\n#endif", true, 0, 1)]
    [InlineData("public class A { }\n#if ONE\nprivate disabled\n#endif", false, 1, 1)]
    public async Task MatrixAccuratelyReportsSectionLimits(string code, bool truncated, int declarations, int inactiveRegions)
    {
        var project = Write("Fixture.csproj", ProjectXml);
        var source = Write("Subject.cs", code);

        var result = Serialize(await analysis.GetConditionalCompilationMatrixAsync(project, "Fixture", [""],
            null, null, source, 1, CancellationToken.None));
        var variant = Assert.Single(result.GetProperty("data").GetProperty("variants").EnumerateArray());
        var document = Assert.Single(variant.GetProperty("documents").EnumerateArray());
        Assert.Equal(declarations, document.GetProperty("declarations").GetArrayLength());
        Assert.Equal(inactiveRegions, document.GetProperty("inactiveRegions").GetArrayLength());
        Assert.Empty(variant.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal(declarations + inactiveRegions, result.GetProperty("returned").GetInt32());
        Assert.Equal(truncated, variant.GetProperty("truncated").GetBoolean());
        Assert.Equal(truncated, result.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task ApiCountOnlyDoesNotAdvertiseEmptyPages()
    {
        var project = Write("Fixture.csproj", ProjectXml);
        Write("Subject.cs", "public class Subject { public int Get() => 1; }");
        var countOnly = Serialize(await analysis.GetApiCompatibilityAsync(project, null, null, false,
            null, 1, CancellationToken.None));
        var data = countOnly.GetProperty("data");
        Assert.True(data.GetProperty("currentApiCount").GetInt32() > 1);
        Assert.Equal("none", data.GetProperty("pagedSection").GetString());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("nextCursor").ValueKind);
        Assert.Equal(0, countOnly.GetProperty("returned").GetInt32());
        Assert.False(countOnly.GetProperty("truncated").GetBoolean());

        var surface = Serialize(await analysis.GetApiCompatibilityAsync(project, null, null, true,
            null, 1, CancellationToken.None));
        Assert.Single(surface.GetProperty("data").GetProperty("currentSurface").EnumerateArray());
        Assert.Equal(JsonValueKind.String, surface.GetProperty("data").GetProperty("nextCursor").ValueKind);
        Assert.True(surface.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task AttributeUsageKeepsRepeatedDirectAndInheritedApplications()
    {
        var project = Write("Fixture.csproj", ProjectXml);
        Write("Subject.cs", """
            using System;
            namespace Fixture;

            [AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
            public sealed class LabelAttribute(string value) : Attribute
            {
                public string Value { get; } = value;
            }

            [Label("first"), Label("second")]
            public class Subject { }
            public class Derived : Subject { }
            """);
        var result = Serialize(await analysis.GetAttributeUsageAsync(project, "T:Fixture.LabelAttribute", null,
            null, true, false, 10, CancellationToken.None));
        var data = result.GetProperty("data");
        Assert.Equal(2, data.GetProperty("directCount").GetInt32());
        Assert.Equal(2, data.GetProperty("inheritedCount").GetInt32());
        var usages = data.GetProperty("usages").EnumerateArray().ToArray();
        Assert.Equal(4, usages.Length);
        Assert.All(usages.GroupBy(usage => usage.GetProperty("inherited").GetBoolean()), group =>
            Assert.Equal(new[] { "first", "second" },
                group.Select(usage => usage.GetProperty("arguments")[0].GetProperty("constant").GetString()).Order()));
        Assert.False(result.GetProperty("truncated").GetBoolean());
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
