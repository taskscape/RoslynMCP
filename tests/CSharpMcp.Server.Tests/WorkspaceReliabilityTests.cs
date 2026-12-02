using System.Security;
using System.Text.Json;
using CSharpMcp.Infrastructure;
using CSharpMcp.Tools;
using CSharpMcp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using Xunit;

namespace CSharpMcp.Tests;

public sealed class WorkspaceReliabilityTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("CSharpMcp-reliability-").FullName;

    [Fact]
    public async Task ServerInitializesFromIncompatibleLaunchDirectoryAndLoadsAnExternalProject()
    {
        var launchDirectory = Directory.CreateDirectory(Path.Combine(root, "launch")).FullName;
        File.WriteAllText(Path.Combine(launchDirectory, "global.json"), """
            {"sdk":{"version":"10.0.999","rollForward":"disable"}}
            """);
        var project = CreateProject("Project", "public sealed class Service { }");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var client = await McpClient.CreateAsync(CreateTransport(launchDirectory), cancellationToken: timeout.Token);
        Assert.Equal("csharp-roslyn", client.ServerInfo.Name);
        var arguments = new Dictionary<string, object?> { ["workspacePath"] = project };
        var trust = await client.CallToolAsync("trust_solution", arguments, cancellationToken: timeout.Token);
        Assert.False(trust.IsError ?? false);
        var health = await client.CallToolAsync("workspace_health", arguments, cancellationToken: timeout.Token);
        Assert.False(health.IsError ?? false);
        Assert.Equal(1, Assert.IsType<JsonElement>(health.StructuredContent).GetProperty("data").GetProperty("projectCount").GetInt32());
    }

    [Fact]
    public async Task SiblingProjectSourceChangeRefreshesDependents()
    {
        var dependency = CreateProject("Dependency", "namespace Dependency; public sealed class Original { }");
        var app = CreateProject("App", "public sealed class Consumer { public Dependency.Original Value { get; set; } = new(); }",
            """<ItemGroup><ProjectReference Include="../Dependency/Dependency.csproj" /></ItemGroup>""");
        using var cache = CreateWorkspaceCache();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var original = await cache.GetSnapshotAsync(app, timeout.Token);
        var originalCompilation = await GetCompilationAsync(original, "App", timeout.Token);
        Assert.DoesNotContain(originalCompilation.GetDiagnostics(timeout.Token), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

        File.WriteAllText(Path.ChangeExtension(dependency, ".cs"), "namespace Dependency; public sealed class Renamed { }");
        var updated = await WaitForFreshSnapshotAsync(cache, app, original, timeout.Token);
        var updatedCompilation = await GetCompilationAsync(updated, "App", timeout.Token);
        Assert.Contains(updatedCompilation.GetDiagnostics(timeout.Token), diagnostic => diagnostic.Id == "CS0234");
    }

    [Fact]
    public async Task AdditionalDocumentChangeRefreshesSourceGeneratorOutput()
    {
        var generatorPath = Path.Combine(root, "CacheInputGenerator.dll");
        var runtimeAssembly = Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "System.Runtime.dll");
        var generatorCompilation = CSharpCompilation.Create("CacheInputGenerator",
            [CSharpSyntaxTree.ParseText("""
                using Microsoft.CodeAnalysis;
                [Generator]
                public sealed class CacheInputGenerator : ISourceGenerator
                {
                    public void Initialize(GeneratorInitializationContext context) { }
                    public void Execute(GeneratorExecutionContext context)
                    {
                        var name = context.AdditionalFiles[0].GetText(context.CancellationToken).ToString().Trim();
                        context.AddSource("Generated.g.cs", "public sealed class " + name + " { }");
                    }
                }
                """)],
            new[] { typeof(object).Assembly.Location, runtimeAssembly, typeof(ISourceGenerator).Assembly.Location,
                    typeof(System.Collections.Immutable.ImmutableArray<>).Assembly.Location }
                .Select(path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var emitted = generatorCompilation.Emit(generatorPath);
        Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));

        var app = CreateProject("App", "public sealed class Consumer { public Original Value { get; set; } = new(); }",
            $"""
            <ItemGroup>
              <Analyzer Include="{SecurityElement.Escape(generatorPath)}" />
              <AdditionalFiles Include="GeneratedType.txt" />
            </ItemGroup>
            """);
        var additionalPath = Path.Combine(Path.GetDirectoryName(app)!, "GeneratedType.txt");
        File.WriteAllText(additionalPath, "Original");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var client = await McpClient.CreateAsync(CreateTransport(root), cancellationToken: timeout.Token);
        var trust = await client.CallToolAsync("trust_solution", new Dictionary<string, object?>
        {
            ["workspacePath"] = app
        }, cancellationToken: timeout.Token);
        Assert.False(trust.IsError ?? false);
        var arguments = new Dictionary<string, object?>
        {
            ["workspacePath"] = app,
            ["minimumSeverity"] = "error",
            ["includeAnalyzers"] = false
        };
        var original = await client.CallToolAsync("diagnostics", arguments, cancellationToken: timeout.Token);
        Assert.False(original.IsError ?? false);
        var originalResult = Assert.IsType<JsonElement>(original.StructuredContent);
        Assert.Empty(originalResult.GetProperty("data").GetProperty("diagnostics").EnumerateArray());

        File.WriteAllText(additionalPath, "RenamedType");
        var updated = await client.CallToolAsync("diagnostics", arguments, cancellationToken: timeout.Token);
        Assert.False(updated.IsError ?? false);
        var updatedResult = Assert.IsType<JsonElement>(updated.StructuredContent);
        Assert.Contains(updatedResult.GetProperty("data").GetProperty("diagnostics").EnumerateArray(),
            diagnostic => diagnostic.GetProperty("id").GetString() == "CS0246");
        Assert.NotEqual(originalResult.GetProperty("metadata").GetProperty("workspaceLoadedAt").GetDateTimeOffset(),
            updatedResult.GetProperty("metadata").GetProperty("workspaceLoadedAt").GetDateTimeOffset());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AncestorPropsAndExternalImportsRefreshEvaluation(bool useAncestorProps)
    {
        var props = Path.Combine(root, useAncestorProps ? "Directory.Build.props" : "External.props");
        File.WriteAllText(props, """
            <Project><PropertyGroup><DefineConstants>FEATURE</DefineConstants></PropertyGroup></Project>
            """);
        var app = CreateProject("App", """
            #if FEATURE
            public sealed class ConditionalFeature { }
            #endif
            """, useAncestorProps ? string.Empty : """<Import Project="../External.props" />""");
        using var cache = CreateWorkspaceCache();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var original = await cache.GetSnapshotAsync(app, timeout.Token);
        Assert.NotNull((await GetCompilationAsync(original, "App", timeout.Token)).GetTypeByMetadataName("ConditionalFeature"));

        File.WriteAllText(props, "<Project />");
        var updated = await WaitForFreshSnapshotAsync(cache, app, original, timeout.Token);
        Assert.Null((await GetCompilationAsync(updated, "App", timeout.Token)).GetTypeByMetadataName("ConditionalFeature"));
    }

    [Fact]
    public async Task LinkedDocumentOutsideTheProjectDirectoryRefreshesCompilation()
    {
        var linkedSource = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "Shared")).FullName, "Linked.cs");
        File.WriteAllText(linkedSource, "public sealed class Original { }");
        var app = CreateProject("App", "public sealed class Consumer { }",
            """<ItemGroup><Compile Include="../Shared/Linked.cs" Link="Linked.cs" /></ItemGroup>""");
        using var cache = CreateWorkspaceCache();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var original = await cache.GetSnapshotAsync(app, timeout.Token);
        Assert.NotNull((await GetCompilationAsync(original, "App", timeout.Token)).GetTypeByMetadataName("Original"));

        File.WriteAllText(linkedSource, "public sealed class RenamedType { }");
        var updated = await WaitForFreshSnapshotAsync(cache, app, original, timeout.Token);
        Assert.NotNull((await GetCompilationAsync(updated, "App", timeout.Token)).GetTypeByMetadataName("RenamedType"));
    }

    [Fact]
    public async Task WindowsProjectLoadsWithAnUppercaseExtension()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var app = CreateProject("App", "public sealed class Consumer { }");
        var uppercase = Path.ChangeExtension(app, ".CSPROJ");
        using var cache = CreateWorkspaceCache();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var snapshot = await cache.GetSnapshotAsync(uppercase, timeout.Token);
        Assert.NotNull((await GetCompilationAsync(snapshot, "App", timeout.Token)).GetTypeByMetadataName("Consumer"));
        Assert.Same(snapshot, await cache.GetSnapshotAsync(app, timeout.Token));
    }

    [Fact]
    public async Task LiveTrustStoresMergeGrantsAndObserveRevocation()
    {
        var firstRoot = Directory.CreateDirectory(Path.Combine(root, "First")).FullName;
        var secondRoot = Directory.CreateDirectory(Path.Combine(root, "Second")).FullName;
        var thirdRoot = Directory.CreateDirectory(Path.Combine(root, "Third")).FullName;
        var path = Path.Combine(root, "trust.json");
        var first = CreateTrustStore(path);
        var second = CreateTrustStore(path);
        var grants = await Task.WhenAll(
            Task.Run(() => first.Trust(firstRoot, persist: true)),
            Task.Run(() => second.Trust(secondRoot, persist: true)));
        Assert.All(grants, grant => Assert.True(grant.Persisted));
        var observer = CreateTrustStore(path);
        Assert.Equal(new[] { firstRoot, secondRoot }, observer.List().Select(entry => entry.RootPath).ToArray());
        Assert.True(observer.IsTrusted(firstRoot));

        Assert.True(first.Revoke(firstRoot).PersistentTrustRemoved);
        Assert.False(observer.IsTrusted(firstRoot));
        Assert.True(observer.Trust(thirdRoot, persist: true).Persisted);
        Assert.Equal(new[] { secondRoot, thirdRoot }, CreateTrustStore(path).List().Select(entry => entry.RootPath).ToArray());
        Assert.False(CreateTrustStore(path).IsTrusted(firstRoot));
    }

    [Fact]
    public void MissingDottedRootRetainsItsDirectoryBoundaryAndCanBeRevoked()
    {
        var dotted = Directory.CreateDirectory(Path.Combine(root, "nested.v2")).FullName;
        var renamed = Path.Combine(root, "renamed");
        var path = Path.Combine(root, "trust.json");
        Assert.True(CreateTrustStore(path).Trust(dotted, persist: true).Persisted);
        Directory.Move(dotted, renamed);

        var reopened = CreateTrustStore(path);
        Assert.Equal(dotted, Assert.Single(reopened.List()).RootPath);
        Assert.False(reopened.IsTrusted(Path.Combine(renamed, "App.csproj")));
        Assert.False(reopened.IsTrusted(Path.Combine(root, "App.csproj")));
        Assert.True(reopened.Revoke(dotted).PersistentTrustRemoved);
        Assert.Empty(CreateTrustStore(path).List());
    }

    public void Dispose()
    {
        Directory.Delete(root, recursive: true);
    }

    private StdioClientTransport CreateTransport(string workingDirectory)
    {
        return new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "csharp-roslyn-workspace-reliability-test",
            Command = "dotnet",
            Arguments = [typeof(McpToolResponse).Assembly.Location],
            WorkingDirectory = workingDirectory,
            EnvironmentVariables = new Dictionary<string, string?>
            {
                ["CSHARPMCP_LOG_DIRECTORY"] = Path.Combine(root, "logs")
            },
            ShutdownTimeout = TimeSpan.FromSeconds(10)
        });
    }

    private string CreateProject(string name, string source, string extraProjectContent = "")
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        var projectPath = Path.Combine(directory, name + ".csproj");
        File.WriteAllText(projectPath, $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              {extraProjectContent}
            </Project>
            """);
        File.WriteAllText(Path.Combine(directory, name + ".cs"), source);
        return projectPath;
    }

    private SolutionWorkspaceCache CreateWorkspaceCache()
    {
        MsBuildBootstrap.Register();
        var trust = CreateTrustStore(Path.Combine(root, "trust.json"));
        trust.Trust(root, persist: false);
        return new SolutionWorkspaceCache(NullLogger<SolutionWorkspaceCache>.Instance, trust);
    }

    private static SolutionTrustStore CreateTrustStore(string path)
    {
        return new SolutionTrustStore(path, NullLogger<SolutionTrustStore>.Instance);
    }

    private static async Task<WorkspaceSnapshot> WaitForFreshSnapshotAsync(
        SolutionWorkspaceCache cache, string path, WorkspaceSnapshot original, CancellationToken cancellationToken)
    {
        WorkspaceSnapshot snapshot;
        do
        {
            await Task.Delay(25, cancellationToken);
            snapshot = await cache.GetSnapshotAsync(path, cancellationToken);
        }
        while (ReferenceEquals(original, snapshot));

        return snapshot;
    }

    private static async Task<Compilation> GetCompilationAsync(WorkspaceSnapshot snapshot, string projectName, CancellationToken cancellationToken)
    {
        var project = Assert.Single(snapshot.Solution.Projects, project => project.Name == projectName);
        var compilation = await project.GetCompilationAsync(cancellationToken);
        Assert.NotNull(compilation);
        return compilation;
    }
}
