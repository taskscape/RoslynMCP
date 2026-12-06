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
        EmitAnalyzer(analyzerPath, """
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
                """);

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
    public async Task DiagnosticsKeepCompilerAndHealthyAnalyzerResultsWhenDescriptorInitializationFails()
    {
        EmitAnalyzer(Path.Combine(root, "MixedAnalyzers.dll"), """
            using System;
            using System.Collections.Immutable;
            using Microsoft.CodeAnalysis;
            using Microsoft.CodeAnalysis.Diagnostics;

            [DiagnosticAnalyzer(LanguageNames.CSharp)]
            public sealed class BrokenAnalyzer : DiagnosticAnalyzer
            {
                public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
                    throw new InvalidOperationException("Descriptor initialization failed");

                public override void Initialize(AnalysisContext context) { }
            }

            [DiagnosticAnalyzer(LanguageNames.CSharp)]
            public sealed class HealthyAnalyzer : DiagnosticAnalyzer
            {
                private static readonly DiagnosticDescriptor Rule =
                    new("AUDIT002", "Healthy", "Analyzer ran", "Policy", DiagnosticSeverity.Warning, true);

                public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

                public override void Initialize(AnalysisContext context) =>
                    context.RegisterCompilationAction(ctx => ctx.ReportDiagnostic(Diagnostic.Create(Rule, Location.None)));
            }
            """);
        var project = Write("Fixture.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><EnableNETAnalyzers>false</EnableNETAnalyzers></PropertyGroup>
              <ItemGroup><Analyzer Include="MixedAnalyzers.dll" /></ItemGroup>
            </Project>
            """);
        Write("Subject.cs", "public class Subject { public void Run() => MissingMethod(); }");

        var result = Serialize(await analysis.GetDiagnosticsAsync(project, null, "warning", true,
            null, null, false, 50, CancellationToken.None));
        var diagnostics = result.GetProperty("data").GetProperty("diagnostics").EnumerateArray().ToArray();
        Assert.Contains(diagnostics, item => item.GetProperty("id").GetString() == "CS0103");
        Assert.Contains(diagnostics, item => item.GetProperty("id").GetString() == "AUDIT002");
        Assert.Contains(diagnostics, item => item.GetProperty("id").GetString() == "AD0001" &&
            item.GetProperty("message").GetString()!.Contains("BrokenAnalyzer", StringComparison.Ordinal));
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

    [Fact]
    public async Task LinkedDocumentBindingAndMatrixUseTheRequestedProject()
    {
        foreach (var name in new[] { "One", "Two" })
        {
            Write($"{name}/{name}.csproj", $$"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <DefineConstants>{{name.ToUpperInvariant()}}</DefineConstants>
                  </PropertyGroup>
                  <ItemGroup><Compile Include="../Shared.cs" Link="Shared.cs" /></ItemGroup>
                </Project>
                """);
        }

        var solution = Write("Fixture.slnx", """
            <Solution><Project Path="One/One.csproj" /><Project Path="Two/Two.csproj" /></Solution>
            """);
        var source = Write("Shared.cs", """
            #if ONE
            using Selected = System.Text.StringBuilder;
            #else
            using Selected = System.IO.MemoryStream;
            #endif
            public static class Shared
            {
                public static object Create() => new Selected();
            }
            """);
        var (line, column) = FindPosition(source, "Selected();");

        var ambiguous = await Assert.ThrowsAsync<AmbiguousDocumentException>(() => analysis.GetInvocationBindingAsync(
            solution, source, line, column, 10, null, CancellationToken.None));
        Assert.Contains("One, Two", ambiguous.Message, StringComparison.Ordinal);

        foreach (var (name, expectedTarget) in new[]
        {
            ("One", "M:System.Text.StringBuilder.#ctor"),
            ("Two", "M:System.IO.MemoryStream.#ctor")
        })
        {
            var invocation = Serialize(await analysis.GetInvocationBindingAsync(
                solution, source, line, column, 10, name, CancellationToken.None)).GetProperty("data");
            Assert.Equal(name, invocation.GetProperty("project").GetString());
            Assert.Equal(expectedTarget, invocation.GetProperty("target").GetProperty("id").GetString());

            var matrix = Serialize(await analysis.GetConditionalCompilationMatrixAsync(
                solution, name, [name.ToUpperInvariant()], null, null, source, 10, CancellationToken.None));
            var variant = Assert.Single(matrix.GetProperty("data").GetProperty("variants").EnumerateArray());
            Assert.Equal(source, Assert.Single(variant.GetProperty("documents").EnumerateArray()).GetProperty("filePath").GetString());
        }
    }

    [Theory]
    [InlineData("null!", "CS0121")]
    [InlineData("42", "CS1503")]
    public async Task FailedNestedCallReturnsItsOwnOverloadCandidates(string argument, string diagnosticId)
    {
        var project = Write("Fixture.csproj", ProjectXml);
        var call = $"M({argument})";
        var source = Write("Subject.cs", $$"""
            namespace Fixture;
            public interface IA { }
            public interface IB { }
            public static class Subject
            {
                static object M(IA value) => value;
                static object M(IB value) => value;
                static void Outer(object value) { }
                public static void Call() => Outer({{call}});
            }
            """);
        var (line, column) = FindPosition(source, call);

        var result = Serialize(await analysis.GetInvocationBindingAsync(project, source, line, column, 10, null, CancellationToken.None));
        var data = result.GetProperty("data");
        Assert.Equal(call, data.GetProperty("expression").GetString());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("target").ValueKind);
        Assert.Equal("OverloadResolutionFailure", data.GetProperty("candidateReason").GetString());
        Assert.Equal(new[] { "M:Fixture.Subject.M(Fixture.IA)", "M:Fixture.Subject.M(Fixture.IB)" },
            data.GetProperty("candidates").EnumerateArray().Select(candidate => candidate.GetProperty("id").GetString()).Order());
        Assert.Contains(data.GetProperty("diagnostics").EnumerateArray(), diagnostic => diagnostic.GetProperty("id").GetString() == diagnosticId);
    }

    [Fact]
    public async Task UnusedSymbolAuditCountsCompilerBoundDeconstruction()
    {
        var project = Write("Fixture.csproj", ProjectXml);
        Write("Subject.cs", """
            namespace Fixture;
            public class Pair { public void Deconstruct(out int a, out int b) => (a, b) = (1, 2); }
            public class LoopPair { public void Deconstruct(out int a, out int b) => (a, b) = (1, 2); }
            public class PatternPair { public void Deconstruct(out int a, out int b) => (a, b) = (1, 2); }
            public class UnusedPair { public void Deconstruct(out int a, out int b) => (a, b) = (1, 2); }
            public class Subject
            {
                public static int Example(PatternPair value)
                {
                    var (a, b) = new Pair();
                    foreach (var (c, d) in new[] { new LoopPair() }) { a += c + d; }
                    return value is (1, 2) ? a + b : 0;
                }
            }
            """);

        var result = Serialize(await analysis.AuditUnusedSymbolsAsync(project, null, false, "Method", 50, 50, 1, CancellationToken.None));
        var unused = result.GetProperty("data").GetProperty("candidates").EnumerateArray()
            .Select(candidate => candidate.GetProperty("symbol").GetProperty("id").GetString()!)
            .Where(id => id.Contains("Deconstruct", StringComparison.Ordinal));
        Assert.Equal("M:Fixture.UnusedPair.Deconstruct(System.Int32@,System.Int32@)", Assert.Single(unused));
    }

    [Fact]
    public async Task CallHierarchyKeepsNestedCallsInTheirOwnBodies()
    {
        var project = Write("Fixture.csproj", ProjectXml);
        Write("Subject.cs", """
            namespace Fixture;
            public class Subject
            {
                public void Parent()
                {
                    void Unused() => UnusedChild();
                    System.Action deferred = () => LambdaChild();
                    void Local() => Child();
                    Local();
                }
                void Child() { }
                void UnusedChild() { }
                void LambdaChild() { }
            }
            """);

        var result = Serialize(await analysis.GetCallHierarchyAsync(project, "M:Fixture.Subject.Parent", null, "callees", 2, 10, CancellationToken.None));
        var edges = result.GetProperty("data").GetProperty("edges").EnumerateArray().ToArray();
        Assert.Equal(2, edges.Length);
        Assert.Equal("M:Fixture.Subject.Parent", edges[0].GetProperty("from").GetProperty("id").GetString());
        var local = edges[0].GetProperty("to");
        Assert.Contains("Local", local.GetProperty("display").GetString(), StringComparison.Ordinal);
        Assert.Equal(local.GetProperty("id").GetString(), edges[1].GetProperty("from").GetProperty("id").GetString());
        Assert.Equal("M:Fixture.Subject.Child", edges[1].GetProperty("to").GetProperty("id").GetString());
    }

    [Theory]
    [InlineData("scoped", 1, false)]
    [InlineData("singleton", 0, false)]
    [InlineData(null, 1, true)]
    public async Task DependencyInjectionLimitsOnlyMatchingRegistrations(string? lifetime, int count, bool truncated)
    {
        var project = Write("Fixture.csproj", ProjectXml);
        Write("Subject.cs", """
            namespace Fixture;
            public class Target { }
            public class Other { }
            public class Services
            {
                void AddSingleton<T>() { }
                void AddScoped<T>() { }
                void AddTransient<T>() { }
                public void Configure()
                {
                    AddSingleton<Other>();
                    AddSingleton<Other>();
                    AddScoped<Target>();
                    AddTransient<Target>();
                }
            }
            """);

        var result = Serialize(await analysis.GetDependencyInjectionMapAsync(project, null, "T:Fixture.Target", lifetime, 1, CancellationToken.None));
        Assert.Equal(count, result.GetProperty("data").GetProperty("registrations").GetArrayLength());
        Assert.Equal(truncated, result.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task ConstructionOptionsIncludeImplicitConstructorsAndBoundFactoriesAcrossDocuments()
    {
        var project = Write("Fixture.csproj", ProjectXml);
        Write("Subject.cs", "namespace Fixture; public class Subject { } public struct Value { }");
        Write("Factory1.cs", "namespace Fixture; public static class Factory1 { public static Subject Create() => new(); }");
        Write("Factory2.cs", "namespace Fixture; public static class Factory2 { public static Subject Create() => new(); }");

        foreach (var (type, factoryCount, truncated) in new[] { ("Subject", 1, true), ("Value", 0, false) })
        {
            var result = Serialize(await analysis.GetConstructionOptionsAsync(project, $"T:Fixture.{type}", null, null, 1, CancellationToken.None));
            var data = result.GetProperty("data");
            var constructor = Assert.Single(data.GetProperty("constructors").EnumerateArray());
            Assert.True(constructor.GetProperty("isImplicitlyDeclared").GetBoolean());
            Assert.True(constructor.GetProperty("accessibleFromProject").GetBoolean());
            Assert.Empty(constructor.GetProperty("parameters").EnumerateArray());
            Assert.Equal(factoryCount, data.GetProperty("factories").GetArrayLength());
            Assert.Equal(truncated, result.GetProperty("truncated").GetBoolean());
        }
    }

    [Fact]
    public async Task ApiSurfaceComparesReturnTypesWithinEachAssemblyAndReadsLegacyBaselines()
    {
        const string solutionXml = """
            <Solution><Project Path="One/One.csproj" /><Project Path="Two/Two.csproj" /></Solution>
            """;
        const string original = "namespace Fixture; public class Subject { public int Value() => 3; }";
        const string changed = "namespace Fixture; public class Subject { public string Value() => \"three\"; }";
        foreach (var folder in new[] { "Original", "Changed" })
        {
            foreach (var project in new[] { "One", "Two" })
            {
                Write($"{folder}/{project}/{project}.csproj", ProjectXml);
                Write($"{folder}/{project}/Subject.cs", folder == "Changed" && project == "Two" ? changed : original);
            }
        }

        var originalSolution = Write("Original/Fixture.slnx", solutionXml);
        var changedSolution = Write("Changed/Fixture.slnx", solutionXml);
        var baselineData = Serialize(await analysis.GetApiCompatibilityAsync(originalSolution, null, null, true, null, 50, CancellationToken.None))
            .GetProperty("data").GetProperty("currentSurface");
        var matchingApis = baselineData.EnumerateArray().Where(api => api.GetProperty("id").GetString() == "M:Fixture.Subject.Value");
        Assert.Equal(new[] { "One", "Two" }, matchingApis.Select(api => api.GetProperty("assemblyName").GetString()));

        var legacyItems = JsonSerializer.Deserialize<Dictionary<string, JsonElement>[]>(baselineData.GetRawText(), JsonOptions)!;
        foreach (var item in legacyItems)
        {
            item.Remove("assemblyName");
            item.Remove("memberContract");
        }

        var baseline = Write("baseline.json", baselineData.GetRawText());
        var legacyBaseline = Write("legacy-baseline.json", JsonSerializer.Serialize(legacyItems, JsonOptions));
        foreach (var path in new[] { baseline, legacyBaseline })
        {
            var unchanged = Serialize(await analysis.GetApiCompatibilityAsync(originalSolution, null, path, false, null, 50, CancellationToken.None));
            Assert.Empty(unchanged.GetProperty("data").GetProperty("changes").EnumerateArray());

            var result = Serialize(await analysis.GetApiCompatibilityAsync(changedSolution, null, path, false, null, 50, CancellationToken.None));
            var change = Assert.Single(result.GetProperty("data").GetProperty("changes").EnumerateArray());
            Assert.Equal("Breaking", change.GetProperty("severity").GetString());
            Assert.Equal("contract-changed", change.GetProperty("change").GetString());
            Assert.Equal("M:Fixture.Subject.Value", change.GetProperty("current").GetProperty("id").GetString());
            Assert.Equal("Two", change.GetProperty("current").GetProperty("assemblyName").GetString());
        }
    }

    [Fact]
    public async Task JsonApiBaselineReportsRemovalOfTheImplicitDefaultConstructor()
    {
        var original = Write("Original/Fixture.csproj", ProjectXml);
        Write("Original/Api.cs", "public class Api { }");
        var changed = Write("Changed/Fixture.csproj", ProjectXml);
        Write("Changed/Api.cs", "public class Api { public Api(int value) { } }");

        var surface = Serialize(await analysis.GetApiCompatibilityAsync(original, null, null, true, null, 50, CancellationToken.None))
            .GetProperty("data").GetProperty("currentSurface");
        Assert.Contains(surface.EnumerateArray(), item => item.GetProperty("id").GetString() == "M:Api.#ctor");
        var baseline = Write("baseline.json", surface.GetRawText());
        var unchanged = Serialize(await analysis.GetApiCompatibilityAsync(original, null, baseline, false, null, 50, CancellationToken.None));
        Assert.Empty(unchanged.GetProperty("data").GetProperty("changes").EnumerateArray());

        var equivalent = Write("Equivalent/Fixture.csproj", ProjectXml);
        Write("Equivalent/Api.cs", "public class Api { public Api() { } }");
        var explicitlyDeclared = Serialize(await analysis.GetApiCompatibilityAsync(equivalent, null, baseline, false, null, 50, CancellationToken.None));
        Assert.Empty(explicitlyDeclared.GetProperty("data").GetProperty("changes").EnumerateArray());

        var comparison = Serialize(await analysis.GetApiCompatibilityAsync(changed, null, baseline, false, null, 50, CancellationToken.None))
            .GetProperty("data");
        Assert.Equal(1, comparison.GetProperty("counts").GetProperty("breaking").GetInt32());
        var removal = Assert.Single(comparison.GetProperty("changes").EnumerateArray(), item =>
            item.GetProperty("change").GetString() == "removed");
        Assert.Equal("Breaking", removal.GetProperty("severity").GetString());
        Assert.Equal("M:Api.#ctor", removal.GetProperty("baseline").GetProperty("id").GetString());

        var legacyBaseline = Write("legacy.json", JsonSerializer.Serialize(surface.EnumerateArray().Where(item =>
            item.GetProperty("id").GetString() != "M:Api.#ctor")));
        var legacyComparison = Serialize(await analysis.GetApiCompatibilityAsync(original, null, legacyBaseline, false, null, 50, CancellationToken.None))
            .GetProperty("data");
        Assert.Equal(0, legacyComparison.GetProperty("counts").GetProperty("breaking").GetInt32());
        Assert.Contains("Regenerate older JSON baselines", legacyComparison.GetProperty("baselineFormat").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task JsonApiBaselineReportsAddedAbstractMembersOnExistingTypesAsBreaking()
    {
        var original = Write("Original/Fixture.csproj", ProjectXml);
        Write("Original/Contracts.cs", """
            namespace Fixture;
            public interface IContract { void Existing(); }
            public abstract class Base { }
            """);
        var changed = Write("Changed/Fixture.csproj", ProjectXml);
        Write("Changed/Contracts.cs", """
            namespace Fixture;
            public interface IContract { void Existing(); void Required(); void WithDefault() { } }
            public abstract class Base { protected abstract void Required(); public void Concrete() { } }
            public interface INewContract { void Required(); }
            public abstract class NewBase { protected abstract void Required(); }
            """);

        var surface = Serialize(await analysis.GetApiCompatibilityAsync(original, null, null, true, null, 50, CancellationToken.None))
            .GetProperty("data").GetProperty("currentSurface");
        var baseline = Write("baseline.json", surface.GetRawText());
        var result = Serialize(await analysis.GetApiCompatibilityAsync(changed, null, baseline, false, null, 50, CancellationToken.None))
            .GetProperty("data");
        var additions = result.GetProperty("changes").EnumerateArray()
            .Where(item => item.GetProperty("change").GetString() == "added")
            .ToDictionary(item => item.GetProperty("current").GetProperty("id").GetString()!,
                item => item.GetProperty("severity").GetString());
        Assert.Equal(2, result.GetProperty("counts").GetProperty("breaking").GetInt32());
        Assert.Equal("Breaking", additions["M:Fixture.IContract.Required"]);
        Assert.Equal("Breaking", additions["M:Fixture.Base.Required"]);
        Assert.Equal("NonBreaking", additions["M:Fixture.IContract.WithDefault"]);
        Assert.Equal("NonBreaking", additions["M:Fixture.Base.Concrete"]);
        Assert.Equal("NonBreaking", additions["M:Fixture.INewContract.Required"]);
        Assert.Equal("NonBreaking", additions["M:Fixture.NewBase.Required"]);
    }

    [Fact]
    public async Task ApiSurfaceExcludesTypesAndMembersInsideNonPublicContainers()
    {
        var project = Write("Fixture.csproj", ProjectXml);
        Write("Subject.cs", """
            namespace Fixture;
            public class Subject
            {
                internal class Hidden { public class Leaked { public void Expose() {} } }
                private class Private { public class AlsoLeaked { } }
                public class Visible { public void Expose() {} }
                protected class ForDerived { }
            }
            """);

        var result = Serialize(await analysis.GetApiCompatibilityAsync(project, null, null, true, null, 50, CancellationToken.None));
        var ids = result.GetProperty("data").GetProperty("currentSurface").EnumerateArray()
            .Select(api => api.GetProperty("id").GetString()!).ToArray();
        Assert.DoesNotContain(ids, id => id.Contains(".Hidden", StringComparison.Ordinal) ||
            id.Contains(".Private", StringComparison.Ordinal));
        Assert.Contains("M:Fixture.Subject.Visible.Expose", ids);
        Assert.Contains("T:Fixture.Subject.ForDerived", ids);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GeneratorInventoryReportsDiagnosticsFromInputAndTheActualIncrementalGenerator(bool emitOtherRegex)
    {
        var project = Write("Fixture.csproj", ProjectXml);
        var validRegex = emitOtherRegex ? "[GeneratedRegex(\"ab+\")] public static partial Regex Valid();" : "";
        var source = Write("Regexes.cs", $$"""
            using System.Text.RegularExpressions;
            public static partial class Regexes
            {
                [GeneratedRegex("[")] public static partial Regex Invalid();
                {{validRegex}}
            }
            """);

        var response = Serialize(await analysis.GetSourceGeneratorInventoryAsync(project, null, null, null, false, null, 50,
            CancellationToken.None));
        var inventory = Assert.Single(response.GetProperty("data").GetProperty("projects").EnumerateArray());
        var generators = inventory.GetProperty("generators").EnumerateArray().ToArray();
        Assert.Contains(generators, generator => generator.GetProperty("type").GetString()!.Contains("RegexGenerator", StringComparison.Ordinal));
        Assert.DoesNotContain(generators, generator => generator.GetProperty("type").GetString()!.Contains("IncrementalGeneratorWrapper", StringComparison.Ordinal));
        Assert.True(inventory.GetProperty("generatorDiagnosticsAvailable").GetBoolean());
        var diagnostic = Assert.Single(inventory.GetProperty("generatorDiagnostics").EnumerateArray(),
            item => item.GetProperty("id").GetString() == "SYSLIB1042");
        Assert.Equal("Error", diagnostic.GetProperty("severity").GetString());
        Assert.Equal(source, diagnostic.GetProperty("location").GetProperty("file").GetString());

        var filtered = Serialize(await analysis.GetSourceGeneratorInventoryAsync(project, null, "RegexGenerator", null, false, null, 50,
            CancellationToken.None));
        var filteredProject = Assert.Single(filtered.GetProperty("data").GetProperty("projects").EnumerateArray());
        Assert.Single(filteredProject.GetProperty("generators").EnumerateArray());
    }

    [Fact]
    public async Task DiagnosticsAndBaselinesIncludeLocationlessGeneratorErrorsWithoutGeneratedFiles()
    {
        EmitAnalyzer(Path.Combine(root, "ValidationGenerator.dll"), """
            using Microsoft.CodeAnalysis;

            [Generator]
            public sealed class ValidationGenerator : ISourceGenerator
            {
                public void Initialize(GeneratorInitializationContext context) { }
                public void Execute(GeneratorExecutionContext context) =>
                    context.ReportDiagnostic(Diagnostic.Create(
                        new DiagnosticDescriptor("ROSAUD001", "Validation failed", "Generator validation failed",
                            "Build", DiagnosticSeverity.Error, isEnabledByDefault: true),
                        Location.None));
            }
            """);
        var project = Write("Fixture.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><Analyzer Include="ValidationGenerator.dll" /></ItemGroup>
            </Project>
            """);
        var source = Write("Subject.cs", "public sealed class Subject { }");

        foreach (var includeAnalyzers in new[] { false, true })
        {
            var diagnostics = Serialize(await analysis.GetDiagnosticsAsync(project, null, "error", includeAnalyzers, null,
                "ROSAUD001", false, 50, CancellationToken.None)).GetProperty("data");
            var diagnostic = Assert.Single(diagnostics.GetProperty("diagnostics").EnumerateArray());
            Assert.Equal("ROSAUD001", diagnostic.GetProperty("id").GetString());
            Assert.Equal("generator", diagnostic.GetProperty("origin").GetString());
            Assert.Equal(JsonValueKind.Null, diagnostic.GetProperty("location").GetProperty("line").ValueKind);
            Assert.Empty(diagnostic.GetProperty("analyzers").EnumerateArray());
            Assert.Equal(1, diagnostics.GetProperty("counts").GetProperty("Error").GetInt32());

            var baseline = Serialize(await analysis.GetDiagnosticsDeltaAsync(project, null, null, "error", includeAnalyzers,
                50, CancellationToken.None)).GetProperty("data");
            Assert.Equal(1, baseline.GetProperty("diagnosticCount").GetInt32());
            var comparison = Serialize(await analysis.GetDiagnosticsDeltaAsync(project, baseline.GetProperty("baselineToken").GetString(),
                null, "error", includeAnalyzers, 50, CancellationToken.None)).GetProperty("data");
            Assert.Equal(1, comparison.GetProperty("counts").GetProperty("current").GetInt32());
            Assert.Empty(comparison.GetProperty("introduced").EnumerateArray());
            Assert.Empty(comparison.GetProperty("resolved").EnumerateArray());
        }

        var filtered = Serialize(await analysis.GetDiagnosticsAsync(project, null, "error", true, source, "ROSAUD001",
            false, 50, CancellationToken.None)).GetProperty("data");
        Assert.Empty(filtered.GetProperty("diagnostics").EnumerateArray());
        var inventory = Serialize(await analysis.GetSourceGeneratorInventoryAsync(project, null, "ValidationGenerator", null,
            false, null, 50, CancellationToken.None)).GetProperty("data");
        var generatorProject = Assert.Single(inventory.GetProperty("projects").EnumerateArray());
        Assert.Empty(generatorProject.GetProperty("generatedDocuments").EnumerateArray());
        Assert.Contains(generatorProject.GetProperty("generatorDiagnostics").EnumerateArray(),
            item => item.GetProperty("id").GetString() == "ROSAUD001");
    }

    [Fact]
    public async Task RegionFlowFindsOnlySiblingStatementsAndRejectsCrossBlockRanges()
    {
        var project = Write("Fixture.csproj", ProjectXml);
        var source = Write("Example.cs", """
            public static class Example
            {
                public static int Compute(bool enabled)
                {
                    if (enabled)
                    {
                        int value = 1;
                        return value;
                    } // end conditional
                    return 0;
                }

                public static int Select(int argument)
                {
                    switch (argument)
                    {
                        case 1:
                            int result = argument;
                            return result;
                        default:
                            return -1;
                    }
                }
            }
            """);

        async Task<JsonElement> AnalyzeAsync(string first, string last)
        {
            var start = FindPosition(source, first);
            var end = FindPosition(source, last);
            return Serialize(await analysis.GetRegionFlowAsync(project, source, start.Line, start.Column, end.Line,
                end.Column + last.Length, "both", null, CancellationToken.None)).GetProperty("data");
        }

        var single = await AnalyzeAsync("int value = 1;", "int value = 1;");
        Assert.Equal(1, single.GetProperty("analyzedSpan").GetProperty("statementCount").GetInt32());
        var declared = Assert.Single(single.GetProperty("dataFlow").GetProperty("variablesDeclared").EnumerateArray());
        Assert.Equal("value", declared.GetProperty("id").GetString());

        var siblings = await AnalyzeAsync("int value = 1;", "return value;");
        Assert.Equal(2, siblings.GetProperty("analyzedSpan").GetProperty("statementCount").GetInt32());
        Assert.True(siblings.GetProperty("controlFlow").GetProperty("succeeded").GetBoolean());
        Assert.Equal("return value;", Assert.Single(siblings.GetProperty("controlFlow").GetProperty("returnStatements").EnumerateArray()).GetString());

        var wholeIf = await AnalyzeAsync("if (enabled)", "} // end conditional");
        Assert.Equal(1, wholeIf.GetProperty("analyzedSpan").GetProperty("statementCount").GetInt32());

        var switchSection = await AnalyzeAsync("int result = argument;", "return result;");
        Assert.Equal(2, switchSection.GetProperty("analyzedSpan").GetProperty("statementCount").GetInt32());
        Assert.True(switchSection.GetProperty("controlFlow").GetProperty("succeeded").GetBoolean());

        var error = await Assert.ThrowsAsync<ArgumentException>(() => AnalyzeAsync("int value = 1;", "return 0;"));
        Assert.Contains("contiguous statements in one block or switch section", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StackFramesResolveGetterSetterAndExpressionBodiedGetter()
    {
        var project = Write("Fixture.csproj", ProjectXml);
        var source = Write("Subject.cs", """
            namespace Fixture;
            public class Subject
            {
                public int Value
                {
                    get => throw new System.InvalidOperationException();
                    set => throw new System.InvalidOperationException();
                }
                public int Other => throw new System.InvalidOperationException();
            }
            """);
        var getterLine = FindPosition(source, "get =>").Line;
        var setterLine = FindPosition(source, "set =>").Line;
        var otherLine = FindPosition(source, "Other =>").Line;
        var trace = $"""
            at Fixture.Subject.get_Value() in {source}:line {getterLine}
            at Fixture.Subject.set_Value(Int32 value) in {source}:line {setterLine}
            at Fixture.Subject.get_Other() in {source}:line {otherLine}
            """;

        var result = Serialize(await analysis.ResolveStackTraceAsync(project, trace, 3, CancellationToken.None));
        var frames = result.GetProperty("data").GetProperty("frames").EnumerateArray().ToArray();
        Assert.Equal(3, frames.Length);
        Assert.All(frames, frame => Assert.Equal("resolved", frame.GetProperty("status").GetString()));
        Assert.Equal(new[] { getterLine, setterLine, otherLine }, frames.Select(frame =>
            frame.GetProperty("symbol").GetProperty("declarations")[0].GetProperty("line").GetInt32()));
    }

    [Fact]
    public async Task ArchitectureRulesAttributeBaseListsToTheDeclaredType()
    {
        var project = Write("Fixture.csproj", ProjectXml);
        Write("Subject.cs", """
            namespace Boundary
            {
                public class Forbidden { }
                public interface IForbidden { }
            }
            namespace HeaderOnly
            {
                public class OnlyChild : Boundary.Forbidden { }
                public class Outer
                {
                    public class Nested : Boundary.IForbidden { }
                }
            }
            """);

        var response = Serialize(await analysis.CheckArchitectureRulesAsync(project,
            [new ArchitectureRuleInput("separate", "HeaderOnly", ["Boundary"], null)], null, 20, CancellationToken.None));
        var violations = response.GetProperty("data").GetProperty("violations").EnumerateArray().ToArray();
        Assert.Equal(2, violations.Length);
        Assert.Contains(violations, violation =>
            violation.GetProperty("source").GetProperty("id").GetString() == "T:HeaderOnly.OnlyChild" &&
            violation.GetProperty("target").GetProperty("id").GetString() == "T:Boundary.Forbidden");
        Assert.Contains(violations, violation =>
            violation.GetProperty("source").GetProperty("id").GetString() == "T:HeaderOnly.Outer.Nested" &&
            violation.GetProperty("target").GetProperty("id").GetString() == "T:Boundary.IForbidden");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    public async Task ArchitectureRulesCountQualifiedNamesOnceAndCapOnlyTheExamples(int referenceCount)
    {
        var project = Write("Fixture.csproj", ProjectXml);
        var fields = string.Join(Environment.NewLine, Enumerable.Range(0, referenceCount)
            .Select(index => $"    public Boundary.Forbidden Field{index} = null!;"));
        Write("Subject.cs", $$"""
            namespace Boundary { public class Forbidden { } }
            namespace Caller
            {
                public class Consumer
                {
            {{fields}}
                }
            }
            """);

        var response = Serialize(await analysis.CheckArchitectureRulesAsync(project,
            [new ArchitectureRuleInput("separate", "Caller", ["Boundary"], null)], null, 20, CancellationToken.None));
        var violation = Assert.Single(response.GetProperty("data").GetProperty("violations").EnumerateArray());
        Assert.Equal(referenceCount, violation.GetProperty("referenceCount").GetInt32());
        var exampleLines = violation.GetProperty("examples").EnumerateArray().Select(example => example.GetProperty("line").GetInt32());
        Assert.Equal(Enumerable.Range(6, Math.Min(referenceCount, 5)), exampleLines);
    }

    [Fact]
    public async Task DependencyInjectionMapUsesBoundParameterRolesAndActualFactoryReturns()
    {
        var abstractions = System.Security.SecurityElement.Escape(typeof(Microsoft.Extensions.DependencyInjection.IServiceCollection).Assembly.Location);
        var project = Write("Fixture.csproj", $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <Reference Include="Microsoft.Extensions.DependencyInjection.Abstractions">
                  <HintPath>{{abstractions}}</HintPath>
                </Reference>
              </ItemGroup>
            </Project>
            """);
        Write("Subject.cs", """
            using Microsoft.Extensions.DependencyInjection;

            namespace Fixture;
            public interface IService { }
            public class Implementation : IService { }
            public class Alternative : IService { }
            public static class Setup
            {
                public static void Register(IServiceCollection services, bool useAlternative)
                {
                    services.AddSingleton(implementationType: typeof(Implementation), serviceType: typeof(IService));
                    services.AddScoped(typeof(IService), _ => new Implementation());
                    services.AddTransient<IService>(_ =>
                    {
                        if (useAlternative) { return new Implementation(); }
                        return new Implementation();
                    });
                    services.AddTransient<IService>(_ =>
                    {
                        if (useAlternative) { return new Alternative(); }
                        return new Implementation();
                    });
                }
            }
            """);

        var response = Serialize(await analysis.GetDependencyInjectionMapAsync(project,
            projectName: null, "T:Fixture.IService", lifetimes: null, 20, CancellationToken.None));
        var registrations = response.GetProperty("data").GetProperty("registrations").EnumerateArray().ToArray();
        Assert.Equal(4, registrations.Length);
        Assert.All(registrations, registration =>
        {
            Assert.Equal("T:Fixture.IService", registration.GetProperty("service").GetProperty("id").GetString());
            Assert.Equal("compiler-bound-framework", registration.GetProperty("confidence").GetString());
        });
        Assert.Equal(new[] { "singleton", "scoped", "transient", "transient" },
            registrations.Select(registration => registration.GetProperty("lifetime").GetString()));
        Assert.Equal(new[] { "typeof-pair", "typeof-factory", "single-generic-factory", "single-generic-factory" },
            registrations.Select(registration => registration.GetProperty("shape").GetString()));
        Assert.All(registrations.Take(3), registration =>
            Assert.Equal("T:Fixture.Implementation", registration.GetProperty("implementation").GetProperty("id").GetString()));
        Assert.True(!registrations[3].TryGetProperty("implementation", out var unknown) || unknown.ValueKind == JsonValueKind.Null);
        Assert.All(registrations.Skip(1), registration => Assert.Contains("=>", registration.GetProperty("factoryExpression").GetString()!));
    }

    [Fact]
    public async Task StackFramesResolveLocalFunctionsByOwnerAndSourceLine()
    {
        var project = Write("Fixture.csproj", ProjectXml);
        var source = Write("Subject.cs", """
            using System;
            using System.Threading.Tasks;

            namespace Fixture;
            public class Subject
            {
                public void Local() { }
                public void Other()
                {
                    static void Local() => throw new InvalidOperationException("other");
                    Local();
                }
                public void Main()
                {
                    static void Local() => throw new InvalidOperationException("synchronous");
                    Local();
                }
                public async Task UseCapture(int value)
                {
                    async Task LocalAsync()
                    {
                        await Task.Yield();
                        throw new InvalidOperationException(value.ToString()); // int overload
                    }
                    await LocalAsync();
                }
                public async Task UseCapture(string value)
                {
                    async Task LocalAsync()
                    {
                        await Task.Yield();
                        throw new InvalidOperationException(value); // string overload
                    }
                    await LocalAsync();
                }
            }
            """);
        var syncLine = FindPosition(source, "\"synchronous\"").Line;
        var asyncLine = FindPosition(source, "// string overload").Line;
        var trace = $"""
            at Fixture.Subject.<Main>g__Local|2_0()
            at Fixture.Subject.<>c__DisplayClass4_0.<<UseCapture>g__LocalAsync|0>d.MoveNext() in {source}:line {asyncLine}
            """;

        var response = Serialize(await analysis.ResolveStackTraceAsync(project, trace, 3, CancellationToken.None));
        var frames = response.GetProperty("data").GetProperty("frames").EnumerateArray().ToArray();
        Assert.Equal(2, frames.Length);
        Assert.All(frames, frame => Assert.Equal("resolved", frame.GetProperty("status").GetString()));
        Assert.Equal("Fixture.Subject.Main.Local()", frames[0].GetProperty("normalized").GetString());
        Assert.Equal(syncLine, frames[0].GetProperty("symbol").GetProperty("declarations")[0].GetProperty("line").GetInt32());
        Assert.Equal("Fixture.Subject.UseCapture.LocalAsync()", frames[1].GetProperty("normalized").GetString());
        Assert.Equal(asyncLine - 3, frames[1].GetProperty("symbol").GetProperty("declarations")[0].GetProperty("line").GetInt32());
    }

    [Fact]
    public async Task InheritanceGraphBoundsDistinctEdgesAndReportsExactTruncation()
    {
        var project = Write("Fixture.csproj", ProjectXml);
        Write("Subject.cs", """
            namespace Fixture;
            public class Base { }
            public class Derived : Base { }
            public class MoreDerived : Derived { }
            public class Sibling : Base { }
            """);

        async Task<(JsonElement[] Edges, bool Truncated)> GetGraphAsync(int depth, int maxResults)
        {
            var response = Serialize(await analysis.GetInheritanceGraphAsync(project, "T:Fixture.Derived", null,
                "both", depth, true, maxResults, CancellationToken.None));
            return (response.GetProperty("data").GetProperty("edges").EnumerateArray().ToArray(),
                response.GetProperty("truncated").GetBoolean());
        }

        var (edges, truncated) = await GetGraphAsync(depth: 2, maxResults: 4);
        Assert.False(truncated);
        var relationships = edges.Select(edge => (
            From: edge.GetProperty("from").GetProperty("id").GetString(),
            To: edge.GetProperty("to").GetProperty("id").GetString(),
            Depth: edge.GetProperty("depth").GetInt32())).ToArray();
        Assert.Equal(4, relationships.Length);
        Assert.Contains(("T:Fixture.Derived", "T:Fixture.Base", 1), relationships);
        Assert.Contains(("T:Fixture.MoreDerived", "T:Fixture.Derived", 1), relationships);
        Assert.Contains(("T:Fixture.Base", "T:System.Object", 2), relationships);
        Assert.Contains(("T:Fixture.Sibling", "T:Fixture.Base", 2), relationships);

        var exact = await GetGraphAsync(depth: 1, maxResults: 2);
        Assert.Equal(2, exact.Edges.Length);
        Assert.False(exact.Truncated);
        var limited = await GetGraphAsync(depth: 1, maxResults: 1);
        Assert.Single(limited.Edges);
        Assert.True(limited.Truncated);
    }

    [Theory]
    [InlineData("string Transform(int value)")]
    [InlineData("int Transform(string value)")]
    [InlineData("int Transform(ref int value)")]
    public async Task JsonApiBaselineDetectsDelegateSignatureChanges(string signature)
    {
        var oldProject = Write("Old/Contract.csproj", ProjectXml);
        Write("Old/Contract.cs", "public delegate int Transform(int value);");
        var newProject = Write("New/Contract.csproj", ProjectXml);
        Write("New/Contract.cs", $"public delegate {signature};");
        var surface = Serialize(await analysis.GetApiCompatibilityAsync(oldProject, null, null, true, null, 50, CancellationToken.None))
            .GetProperty("data").GetProperty("currentSurface");
        var baseline = Write("Baseline.json", surface.GetRawText());

        var comparison = Serialize(await analysis.GetApiCompatibilityAsync(newProject, null, baseline, false, null, 50, CancellationToken.None))
            .GetProperty("data");
        var change = Assert.Single(comparison.GetProperty("changes").EnumerateArray());
        Assert.Equal("Breaking", change.GetProperty("severity").GetString());
        Assert.Equal("contract-changed", change.GetProperty("change").GetString());
        Assert.Equal("T:Transform", change.GetProperty("current").GetProperty("id").GetString());
    }

    [Fact]
    public async Task ProjectScopedApiComparisonIgnoresOtherProjectsInTheBaseline()
    {
        Write("A/A.csproj", ProjectXml);
        Write("A/First.cs", "public class First { }");
        Write("B/B.csproj", ProjectXml);
        Write("B/Second.cs", "public class Second { }");
        var workspace = Write("Fixture.slnx", """
            <Solution><Project Path="A/A.csproj" /><Project Path="B/B.csproj" /></Solution>
            """);
        var result = Serialize(await analysis.GetApiCompatibilityAsync(workspace, null, null, true, null, 50, CancellationToken.None))
            .GetProperty("data");
        var baseline = Write("Baseline.json", result.GetProperty("currentSurface").GetRawText());
        var comparison = Serialize(await analysis.GetApiCompatibilityAsync(workspace, "A", baseline, false, null, 50, CancellationToken.None))
            .GetProperty("data");
        Assert.Empty(comparison.GetProperty("changes").EnumerateArray());
        Assert.Equal(comparison.GetProperty("currentApiCount").GetInt32(), comparison.GetProperty("baselineApiCount").GetInt32());
    }

    [Fact]
    public async Task ConditionalMatrixCanRetainEvaluatedBuildDefines()
    {
        var project = Write("App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>
              <TargetFramework>net10.0</TargetFramework>
              <DefineConstants>$(DefineConstants);PROJECT_FLAG</DefineConstants>
            </PropertyGroup></Project>
            """);
        var source = Write("App/Source.cs", """
            #if DEBUG && NET10_0 && PROJECT_FLAG
            public class DebugType { }
            #endif
            #if EXTRA
            public class ExtraType { }
            #endif
            """);
        var variants = Serialize(await analysis.GetConditionalCompilationMatrixAsync(project, "App", ["", "EXTRA"],
                ["Debug", "Release"], ["net10.0"], source, 50, CancellationToken.None, includeEvaluatedSymbols: true))
            .GetProperty("data").GetProperty("variants").EnumerateArray().ToArray();
        Assert.Equal(4, variants.Length);
        foreach (var variant in variants)
        {
            var symbols = variant.GetProperty("symbols").EnumerateArray().Select(value => value.GetString()).ToArray();
            var declarations = Assert.Single(variant.GetProperty("documents").EnumerateArray())
                .GetProperty("declarations").EnumerateArray().Select(item => item.GetProperty("id").GetString()).ToArray();
            Assert.Contains("NET10_0", symbols);
            Assert.Contains("PROJECT_FLAG", symbols);
            Assert.Equal(variant.GetProperty("configuration").GetString() == "Debug", declarations.Contains("T:DebugType"));
            Assert.Equal(variant.GetProperty("requestedSymbols").GetString() == "EXTRA", declarations.Contains("T:ExtraType"));
        }
    }

    [Fact]
    public async Task ContextBundleUsesOneSnapshotEvenWhenLoadingInvalidatesIt()
    {
        var project = Write("App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><Compile Include="../Shared/*.cs" /></ItemGroup>
            </Project>
            """);
        Write("Shared/External.cs", "public class External { }");
        Write("App/Contract.cs", "public class Contract { public void Run() { } }");
        var bundle = Serialize(await analysis.GetContextBundleAsync(project, "T:Contract", "App", "understand", 50, CancellationToken.None));

        var sections = bundle.GetProperty("data").GetProperty("sections").EnumerateObject().ToArray();
        Assert.Equal(3, sections.Length);
        Assert.All(sections, section => Assert.Equal(bundle.GetProperty("workspaceLoadedAt").GetDateTimeOffset(),
            section.Value.GetProperty("workspaceLoadedAt").GetDateTimeOffset()));
        var refreshed = await cache.GetHealthAsync(project, CancellationToken.None);
        Assert.True(refreshed.ReloadedForThisCheck);
        Assert.Equal(2, refreshed.ReloadCount);
    }

    [Fact]
    public async Task DependenciesAndTestClassificationUseEvaluatedProjectMetadata()
    {
        Write("App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <Import Project="../Framework.props" />
              <ItemGroup Condition="'$(Configuration)' == 'Never'">
                <PackageReference Include="xunit" Version="2.0.0" />
              </ItemGroup>
            </Project>
            """);
        Write("Framework.props", """
            <Project><PropertyGroup><FixtureFramework>net10.0</FixtureFramework>
              <TargetFramework>$(FixtureFramework)</TargetFramework></PropertyGroup></Project>
            """);
        Write("App/Source.cs", "public class ProductionApi { }");
        Write("Verification/Verification.csproj", """
            <Project Sdk="Microsoft.NET.Sdk"><Import Project="../Framework.props" /><Import Project="Test.props" /></Project>
            """);
        Write("Verification/Test.props", "<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>");
        Write("Verification/Source.cs", "public class TestApi { }");
        var workspace = Write("Fixture.slnx", """
            <Solution><Project Path="App/App.csproj" /><Project Path="Verification/Verification.csproj" /></Solution>
            """);

        var dependencies = Serialize(await analysis.GetProjectDependenciesAsync(workspace, "App", false, 50, CancellationToken.None));
        var app = Assert.Single(dependencies.GetProperty("data").GetProperty("projects").EnumerateArray());
        Assert.Equal("net10.0", Assert.Single(app.GetProperty("targetFrameworks").EnumerateArray()).GetString());
        Assert.Empty(app.GetProperty("packageReferences").EnumerateArray());
        var overview = Serialize(await analysis.GetSolutionOverviewAsync(workspace, "Debug", null, 50, CancellationToken.None));
        Assert.All(overview.GetProperty("data").EnumerateArray(), item =>
            Assert.Equal("net10.0", Assert.Single(item.GetProperty("targetFrameworks").EnumerateArray()).GetString()));
        var api = Serialize(await analysis.GetApiCompatibilityAsync(workspace, null, null, false, null, 50, CancellationToken.None));
        Assert.Equal("App", Assert.Single(api.GetProperty("data").GetProperty("projects").EnumerateArray()).GetString());
    }

    [Fact]
    public async Task NamespaceDependenciesIncludeTypeHeaders()
    {
        var project = Write("App/App.csproj", ProjectXml);
        Write("App/Source.cs", """
            namespace Library { public class Parent { } public interface IContract { } }
            namespace Consumer { public class Child : Library.Parent, Library.IContract { } }
            """);
        var result = Serialize(await analysis.GetProjectDependenciesAsync(project, "App", true, 50, CancellationToken.None));
        var edge = Assert.Single(result.GetProperty("data").GetProperty("namespaceEdges").EnumerateArray());
        Assert.Equal("Consumer", edge.GetProperty("sourceNamespace").GetString());
        Assert.Equal("Library", edge.GetProperty("targetNamespace").GetString());
        Assert.Equal(2, edge.GetProperty("referenceCount").GetInt32());
    }

    [Fact]
    public async Task ExtensionDiscoveryUsesTheReceiverProjectsReferences()
    {
        Write("App/App.csproj", ProjectXml.Replace("</Project>",
            "<ItemGroup><ProjectReference Include=\"../Library/Library.csproj\" /></ItemGroup></Project>", StringComparison.Ordinal));
        Write("Library/Library.csproj", ProjectXml);
        Write("Noise/Noise.csproj", ProjectXml);
        Write("App/Subject.cs", "public class Subject { }");
        Write("Library/Extensions.cs", """
            public static class LibraryExtensions {
                public static void Referenced(this object value) { }
                internal static void Inaccessible(this object value) { }
            }
            """);
        Write("Noise/Extensions.cs", "public static class NoiseExtensions { public static void Unrelated(this object value) { } }");
        var workspace = Write("Fixture.slnx", """
            <Solution><Project Path="App/App.csproj" /><Project Path="Library/Library.csproj" /><Project Path="Noise/Noise.csproj" /></Solution>
            """);
        var result = Serialize(await analysis.GetMemberSurfaceAsync(workspace, "T:Subject", "App", null, "all", false,
            true, null, true, "extensions", 1_000, CancellationToken.None));
        var names = result.GetProperty("data").GetProperty("members").EnumerateArray()
            .Select(member => member.GetProperty("symbol").GetProperty("id").GetString()).ToArray();
        Assert.Contains("M:LibraryExtensions.Referenced(System.Object)", names);
        Assert.DoesNotContain("M:LibraryExtensions.Inaccessible(System.Object)", names);
        Assert.DoesNotContain("M:NoiseExtensions.Unrelated(System.Object)", names);
    }

    [Fact]
    public async Task GeneratorInventoryClearsTruncatedOnTheLastPage()
    {
        var project = Write("Fixture.csproj", ProjectXml.Replace("</PropertyGroup>",
            "<AllowUnsafeBlocks>true</AllowUnsafeBlocks></PropertyGroup>", StringComparison.Ordinal));
        Write("Source.cs", """
            using System.Runtime.InteropServices;
            using System.Text.RegularExpressions;
            public static partial class Fixture
            {
                [LibraryImport("unused")] public static partial int Entry();
                [GeneratedRegex("abc")] public static partial Regex Pattern();
            }
            """);

        async Task<JsonElement> GetPageAsync(string? cursor) => Serialize(await analysis.GetSourceGeneratorInventoryAsync(
            project, null, null, null, false, cursor, 1, CancellationToken.None));

        static string? GetHintName(JsonElement page) => Assert.Single(Assert.Single(page.GetProperty("data").GetProperty("projects")
            .EnumerateArray()).GetProperty("generatedDocuments").EnumerateArray()).GetProperty("hintName").GetString();

        var first = await GetPageAsync(null);
        Assert.True(first.GetProperty("truncated").GetBoolean());
        var cursor = Assert.IsType<string>(first.GetProperty("data").GetProperty("nextCursor").GetString());
        var last = await GetPageAsync(cursor);
        Assert.False(last.GetProperty("truncated").GetBoolean());
        Assert.Equal(JsonValueKind.Null, last.GetProperty("data").GetProperty("nextCursor").ValueKind);
        Assert.Equal(1, last.GetProperty("data").GetProperty("pageOffset").GetInt32());
        Assert.NotEqual(GetHintName(first), GetHintName(last));
    }

    [Theory]
    [InlineData("M:Fixture.Entry", 1, 1, 1, false)]
    [InlineData("M:Fixture.Entry", 2, 1, 1, true)]
    [InlineData("M:Fixture.Entry", 2, 2, 2, false)]
    [InlineData("M:Fixture.Branch", 1, 1, 1, true)]
    [InlineData("M:Fixture.Branch", 1, 2, 2, false)]
    public async Task CallHierarchyReportsTruncationOnlyWhenAnInScopeEdgeIsOmitted(
        string symbol, int depth, int limit, int returned, bool truncated)
    {
        var project = Write("Fixture.csproj", ProjectXml);
        Write("Source.cs", """
            public static class Fixture
            {
                public static void Entry() => Next();
                public static void Branch() { Branch(); Terminal(); }
                private static void Next() => Terminal();
                private static void Terminal() { }
            }
            """);

        var result = Serialize(await analysis.GetCallHierarchyAsync(project, symbol, null, "callees", depth, limit, CancellationToken.None));
        Assert.Equal(truncated, result.GetProperty("truncated").GetBoolean());
        Assert.Equal(returned, result.GetProperty("data").GetProperty("edges").GetArrayLength());
    }

    [Theory]
    [InlineData("read", 1, 1, false)]
    [InlineData("read,declaration", 1, 1, true)]
    [InlineData("read,declaration", 2, 2, false)]
    [InlineData("invocation", 1, 0, false)]
    public async Task FindReferencesCountsOnlyDeclarationsSelectedByTheFilter(string kinds, int limit, int returned, bool truncated)
    {
        var project = Write("Fixture.csproj", ProjectXml);
        Write("Source.cs", "public class Fixture { public int Value; public int Run() => Value; }");
        var result = Serialize(await analysis.FindReferencesAsync(project, "F:Fixture.Value", null, kinds, true, limit, CancellationToken.None));
        Assert.Equal(truncated, result.GetProperty("truncated").GetBoolean());
        Assert.Equal(returned, result.GetProperty("data").GetProperty("references").GetArrayLength());
    }

    [Fact]
    public async Task JsonApiBaselineReportsChangesToPublicConstantValuesAndOptionalDefaults()
    {
        const string api = """
            public static class Contract
            {
                public const int Limit = LIMIT_VALUE;
                public const string? Label = LABEL_VALUE;
                public static void Run(int count = COUNT_VALUE, string? text = null) { }
                public static void Scale(double ratio = RATIO_VALUE, double max = double.PositiveInfinity) { }
            }
            """;
        var projectXml = ProjectXml.Replace("</PropertyGroup>", "<Nullable>enable</Nullable></PropertyGroup>", StringComparison.Ordinal);
        var oldProject = Write("Old/Contract.csproj", projectXml);
        Write("Old/Api.cs", api.Replace("LIMIT_VALUE", "1").Replace("LABEL_VALUE", "null").Replace("COUNT_VALUE", "2").Replace("RATIO_VALUE", "-0.0"));
        var newProject = Write("New/Contract.csproj", projectXml);
        Write("New/Api.cs", api.Replace("LIMIT_VALUE", "8").Replace("LABEL_VALUE", "\"set\"").Replace("COUNT_VALUE", "9").Replace("RATIO_VALUE", "0.0"));
        var surface = Serialize(await analysis.GetApiCompatibilityAsync(oldProject, null, null, true, null, 50, CancellationToken.None))
            .GetProperty("data").GetProperty("currentSurface");
        var baseline = Write("Baseline.json", surface.GetRawText());
        var comparison = Serialize(await analysis.GetApiCompatibilityAsync(newProject, null, baseline, false, null, 50, CancellationToken.None))
            .GetProperty("data");

        var changes = comparison.GetProperty("changes").EnumerateArray().ToArray();
        Assert.Equal(4, changes.Length);
        Assert.All(changes, change => Assert.Equal("NonBreaking", change.GetProperty("severity").GetString()));
        Assert.Equal(0, comparison.GetProperty("counts").GetProperty("breaking").GetInt32());

        JsonElement FindChange(string kind, string id) => Assert.Single(changes, change =>
            change.GetProperty("change").GetString() == kind && change.GetProperty("current").GetProperty("id").GetString() == id);
        var limit = FindChange("constant-value-changed", "F:Contract.Limit").GetProperty("current").GetProperty("constantValue");
        Assert.Equal("int", limit.GetProperty("type").GetString());
        Assert.Equal("8", limit.GetProperty("value").GetString());
        var label = FindChange("constant-value-changed", "F:Contract.Label").GetProperty("baseline").GetProperty("constantValue");
        Assert.Equal(JsonValueKind.Null, label.GetProperty("value").ValueKind);
        var defaults = FindChange("optional-default-changed", "M:Contract.Run(System.Int32,System.String)").GetProperty("current")
            .GetProperty("optionalParameterDefaults").EnumerateArray().ToArray();
        Assert.Equal(0, defaults[0].GetProperty("ordinal").GetInt32());
        Assert.Equal("9", defaults[0].GetProperty("defaultValue").GetProperty("value").GetString());
        Assert.Equal(JsonValueKind.Null, defaults[1].GetProperty("defaultValue").GetProperty("value").ValueKind);
        var scale = FindChange("optional-default-changed", "M:Contract.Scale(System.Double,System.Double)");
        Assert.Equal("-0", scale.GetProperty("baseline").GetProperty("optionalParameterDefaults")[0].GetProperty("defaultValue").GetProperty("value").GetString());

        var oldShape = surface.EnumerateArray().Select(item => item.EnumerateObject()
            .Where(property => property.Name is not ("constantValue" or "optionalParameterDefaults"))
            .ToDictionary(property => property.Name, property => property.Value)).ToArray();
        var legacyBaseline = Write("Legacy.json", JsonSerializer.Serialize(oldShape));
        var legacy = Serialize(await analysis.GetApiCompatibilityAsync(newProject, null, legacyBaseline, false, null, 50, CancellationToken.None));
        Assert.Empty(legacy.GetProperty("data").GetProperty("changes").EnumerateArray());
    }

    private static (int Line, int Column) FindPosition(string path, string marker)
    {
        var lines = File.ReadAllLines(path);
        var line = Array.FindIndex(lines, text => text.Contains(marker, StringComparison.Ordinal));
        return (line + 1, lines[line].IndexOf(marker, StringComparison.Ordinal) + 1);
    }

    private string Write(string relativePath, string text)
    {
        var path = Path.GetFullPath(relativePath, root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private static JsonElement Serialize(object value) => JsonSerializer.SerializeToElement(value, JsonOptions);

    private static void EmitAnalyzer(string analyzerPath, string source)
    {
        var references = new[]
        {
            typeof(object).Assembly.Location,
            typeof(ImmutableArray<>).Assembly.Location,
            typeof(DiagnosticAnalyzer).Assembly.Location,
            Assembly.Load("System.Runtime").Location
        }.Distinct(StringComparer.Ordinal).Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create(Path.GetFileNameWithoutExtension(analyzerPath),
            [CSharpSyntaxTree.ParseText(source)], references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var emitted = compilation.Emit(analyzerPath);
        Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
    }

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
