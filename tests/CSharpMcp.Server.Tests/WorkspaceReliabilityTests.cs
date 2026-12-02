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
    public async Task ReferencedBinaryCreationReplacementAndDeletionRefreshDiagnostics()
    {
        var libraryDirectory = Directory.CreateDirectory(Path.Combine(root, "Library")).FullName;
        var reference = Path.Combine(libraryDirectory, "Feature.dll");
        var app = CreateProject("App", "public sealed class Consumer { public FixtureLibrary.Original Value { get; set; } = new(); }",
            """<ItemGroup><Reference Include="Feature"><HintPath>../Library/Feature.dll</HintPath></Reference></ItemGroup>""");
        using var cache = CreateWorkspaceCache();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var missing = await cache.GetSnapshotAsync(app, timeout.Token);
        var missingCompilation = await GetCompilationAsync(missing, "App", timeout.Token);
        Assert.Contains(missingCompilation.GetDiagnostics(timeout.Token), diagnostic => diagnostic.Id == "CS0246");

        void EmitLibrary(string filePath, string className)
        {
            var library = CSharpCompilation.Create("Feature",
                [CSharpSyntaxTree.ParseText($"namespace FixtureLibrary; public sealed class {className} {{ }}")],
                missingCompilation.References,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var emitted = library.Emit(filePath, cancellationToken: timeout.Token);
            Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
        }

        EmitLibrary(reference, "Original");
        var present = await cache.GetSnapshotAsync(app, timeout.Token);
        var presentCompilation = await GetCompilationAsync(present, "App", timeout.Token);
        Assert.DoesNotContain(presentCompilation.GetDiagnostics(timeout.Token), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

        var replacement = Path.Combine(libraryDirectory, "Replacement.dll");
        EmitLibrary(replacement, "Renamed");
        File.Move(replacement, reference, overwrite: true);
        var updated = await cache.GetSnapshotAsync(app, timeout.Token);
        var updatedCompilation = await GetCompilationAsync(updated, "App", timeout.Token);
        Assert.Contains(updatedCompilation.GetDiagnostics(timeout.Token), diagnostic => diagnostic.Id == "CS0234");

        File.Delete(reference);
        var deleted = await cache.GetSnapshotAsync(app, timeout.Token);
        var deletedCompilation = await GetCompilationAsync(deleted, "App", timeout.Token);
        Assert.Contains(deletedCompilation.GetDiagnostics(timeout.Token), diagnostic => diagnostic.Id == "CS0246");
    }

    [Fact]
    public async Task RestoringMissingSiblingProjectRefreshesPartialSolution()
    {
        CreateProject("App", "public sealed class Consumer { }");
        var solution = Path.Combine(root, "App", "Test.slnx");
        File.WriteAllText(solution, """
            <Solution>
              <Project Path="App.csproj" />
              <Project Path="../Dependency/Dependency.csproj" />
            </Solution>
            """);
        using var cache = CreateWorkspaceCache();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var partial = await cache.GetSnapshotAsync(solution, timeout.Token);
        Assert.Single(partial.Solution.Projects);
        Assert.NotEmpty(partial.LoadDiagnostics);

        CreateProject("Dependency", "public sealed class Restored { }");
        var restored = await cache.GetSnapshotAsync(solution, timeout.Token);
        Assert.Equal(2, restored.Solution.ProjectIds.Count);
        Assert.Empty(restored.LoadDiagnostics);
        Assert.NotNull((await GetCompilationAsync(restored, "Dependency", timeout.Token)).GetTypeByMetadataName("Restored"));
    }

    [Fact]
    public async Task SiblingSourceAddedDuringEvaluationIsSeenOnNextLoad()
    {
        var dependency = CreateProject("Dependency", "public sealed class Original { }",
            """
            <UsingTask TaskName="PauseDesignTimeBuild" TaskFactory="RoslynCodeTaskFactory"
                       AssemblyFile="$(MSBuildToolsPath)/Microsoft.Build.Tasks.Core.dll">
              <ParameterGroup>
                <ReleaseFile ParameterType="System.String" Required="true" />
              </ParameterGroup>
              <Task>
                <Code Type="Fragment" Language="cs"><![CDATA[
                  var elapsed = System.Diagnostics.Stopwatch.StartNew();
                  while (!System.IO.File.Exists(ReleaseFile) && elapsed.Elapsed < System.TimeSpan.FromSeconds(15))
                      System.Threading.Thread.Sleep(20);
                  if (!System.IO.File.Exists(ReleaseFile))
                      throw new System.TimeoutException("The test did not release the design-time build.");
                ]]></Code>
              </Task>
            </UsingTask>
            <Target Name="HoldEvaluation" BeforeTargets="CoreCompile" Condition="!Exists('$(MSBuildProjectDirectory)/evaluation.release')">
              <WriteLinesToFile File="$(MSBuildProjectDirectory)/evaluation.ready" Lines="ready" />
              <PauseDesignTimeBuild ReleaseFile="$(MSBuildProjectDirectory)/evaluation.release" />
            </Target>
            """);
        var dependencyDirectory = Path.GetDirectoryName(dependency)!;
        var solution = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "App")).FullName, "Test.slnx");
        File.WriteAllText(solution, """<Solution><Project Path="../Dependency/Dependency.csproj" /></Solution>""");
        using var cache = CreateWorkspaceCache();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var pending = cache.GetSnapshotAsync(solution, timeout.Token);
        while (!File.Exists(Path.Combine(dependencyDirectory, "evaluation.ready")))
        {
            if (pending.IsCompleted)
            {
                var failed = await pending;
                Assert.Fail($"Design-time build did not signal: {string.Join(Environment.NewLine, failed.LoadDiagnostics)}");
            }

            await Task.Delay(20, timeout.Token);
        }

        var source = Path.Combine(dependencyDirectory, "AddedDuringLoad.cs");
        File.WriteAllText(source, "public sealed class AddedDuringLoad { }");
        File.WriteAllText(Path.Combine(dependencyDirectory, "evaluation.release"), "release");
        var original = await pending;
        Assert.Empty(original.LoadDiagnostics);
        Assert.DoesNotContain(Assert.Single(original.Solution.Projects).Documents, document => document.FilePath == source);
        var refreshed = await WaitForFreshSnapshotAsync(cache, solution, original, timeout.Token);
        Assert.Contains(Assert.Single(refreshed.Solution.Projects).Documents, document => document.FilePath == source);
    }

    [Fact]
    public async Task IdleWorkspaceVariantsAreEvictedInUsageOrder()
    {
        var app = CreateProject("App", "public sealed class Consumer { }");
        using var cache = CreateWorkspaceCache(capacity: 2);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var release = new WorkspaceLoadOptions("Release", null);
        var debugSnapshot = await cache.GetSnapshotAsync(app, timeout.Token);
        var releaseSnapshot = await cache.GetSnapshotAsync(app, release, timeout.Token);
        Assert.Same(debugSnapshot, await cache.GetSnapshotAsync(app, timeout.Token));

        var staging = await cache.GetHealthAsync(app, new WorkspaceLoadOptions("Staging", null), timeout.Token);
        Assert.Equal(2, staging.CacheEntryCount);
        Assert.Same(debugSnapshot, await cache.GetSnapshotAsync(app, timeout.Token));
        Assert.NotSame(releaseSnapshot, await cache.GetSnapshotAsync(app, release, timeout.Token));
    }

    [Fact]
    public async Task WorkspaceUsedByPendingRequestSurvivesCompetingLoad()
    {
        var app = CreateProject("App", "public sealed class Consumer { }");
        using var cache = CreateWorkspaceCache(capacity: 1);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ready = new TaskCompletionSource<WorkspaceSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = Task.Run(async () =>
        {
            using var requestScope = cache.BeginRequest();
            var snapshot = await cache.GetSnapshotAsync(app, timeout.Token);
            ready.SetResult(snapshot);
            await resume.Task.WaitAsync(timeout.Token);
            Assert.NotNull((await GetCompilationAsync(snapshot, "App", timeout.Token)).GetTypeByMetadataName("Consumer"));
        }, timeout.Token);
        WorkspaceSnapshot pending;
        try
        {
            pending = await ready.Task.WaitAsync(timeout.Token);
            var competing = await cache.GetHealthAsync(app, new WorkspaceLoadOptions("Release", null), timeout.Token);
            Assert.Equal(2, competing.CacheEntryCount);
        }
        finally
        {
            resume.SetResult();
            await request;
        }

        var health = await cache.GetHealthAsync(app, timeout.Token);
        Assert.Equal(1, health.CacheEntryCount);
        Assert.Same(pending, health.Snapshot);
    }

    [Fact]
    public async Task AdditionalDocumentAndGeneratorReplacementRefreshOutput()
    {
        var generatorPath = Path.Combine(root, "CacheInputGenerator.dll");
        var runtimeAssembly = Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "System.Runtime.dll");
        var supportPath = Path.Combine(root, "GeneratorSupport.dll");
        EmitSupport(supportPath, "name");

        static void EmitSupport(string filePath, string nameExpression)
        {
            var support = CSharpCompilation.Create("GeneratorSupport",
                [CSharpSyntaxTree.ParseText($$"""
                    public static class GeneratorSupport
                    {
                        public static string Build(string name) => "public sealed class " + {{nameExpression}} + " { }";
                    }
                    """)],
                [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Emit(filePath);
            Assert.True(support.Success, string.Join(Environment.NewLine, support.Diagnostics));
        }

        void EmitGenerator(string filePath, string nameExpression)
        {
            var generatorCompilation = CSharpCompilation.Create("CacheInputGenerator",
                [CSharpSyntaxTree.ParseText($$"""
                    using Microsoft.CodeAnalysis;
                    [Generator]
                    public sealed class CacheInputGenerator : ISourceGenerator
                    {
                        public void Initialize(GeneratorInitializationContext context) { }
                        public void Execute(GeneratorExecutionContext context)
                        {
                            var name = {{nameExpression}};
                            context.AddSource("Generated.g.cs", GeneratorSupport.Build(name));
                        }
                    }
                    """)],
                new[] { typeof(object).Assembly.Location, runtimeAssembly, typeof(ISourceGenerator).Assembly.Location,
                        typeof(System.Collections.Immutable.ImmutableArray<>).Assembly.Location, supportPath }
                    .Select(path => MetadataReference.CreateFromFile(path)),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var emitted = generatorCompilation.Emit(filePath);
            Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
        }

        EmitGenerator(generatorPath, "context.AdditionalFiles[0].GetText(context.CancellationToken).ToString().Trim()");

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

        var replacement = Path.Combine(root, "Replacement.dll");
        EmitGenerator(replacement, "\"Original\"");
        File.Move(replacement, generatorPath, overwrite: true);
        var recompiled = await client.CallToolAsync("diagnostics", arguments, cancellationToken: timeout.Token);
        Assert.False(recompiled.IsError ?? false);
        var recompiledResult = Assert.IsType<JsonElement>(recompiled.StructuredContent);
        Assert.Empty(recompiledResult.GetProperty("data").GetProperty("diagnostics").EnumerateArray());

        var supportReplacement = Path.Combine(root, "SupportReplacement.dll");
        EmitSupport(supportReplacement, "\"FromUpdatedSupport\"");
        File.Move(supportReplacement, supportPath, overwrite: true);
        var changedSupport = await client.CallToolAsync("diagnostics", arguments, cancellationToken: timeout.Token);
        Assert.False(changedSupport.IsError ?? false);
        var changedSupportResult = Assert.IsType<JsonElement>(changedSupport.StructuredContent);
        Assert.Contains(changedSupportResult.GetProperty("data").GetProperty("diagnostics").EnumerateArray(),
            diagnostic => diagnostic.GetProperty("id").GetString() == "CS0246");
        Assert.NotEqual(recompiledResult.GetProperty("metadata").GetProperty("workspaceLoadedAt").GetDateTimeOffset(),
            changedSupportResult.GetProperty("metadata").GetProperty("workspaceLoadedAt").GetDateTimeOffset());
    }

    [Theory]
    [InlineData("ancestor")]
    [InlineData("literal")]
    [InlineData("evaluated")]
    public async Task AncestorPropsAndExternalImportsRefreshEvaluation(string importKind)
    {
        var props = Path.Combine(root, importKind == "ancestor" ? "Directory.Build.props" : "External.props");
        File.WriteAllText(props, """
            <Project><PropertyGroup><DefineConstants>FEATURE</DefineConstants></PropertyGroup></Project>
            """);
        var import = importKind switch
        {
            "ancestor" => string.Empty,
            "literal" => """<Import Project="../External.props" />""",
            _ => """
                <PropertyGroup><ImportDirectory>$(MSBuildProjectDirectory)/..</ImportDirectory></PropertyGroup>
                <Import Project="$(ImportDirectory)/External.props" />
                """
        };
        var app = CreateProject("App", """
            #if FEATURE
            public sealed class ConditionalFeature { }
            #endif
            """, import);
        using var cache = CreateWorkspaceCache();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var original = await cache.GetSnapshotAsync(app, timeout.Token);
        Assert.NotNull((await GetCompilationAsync(original, "App", timeout.Token)).GetTypeByMetadataName("ConditionalFeature"));

        File.WriteAllText(props, "<Project />");
        var updated = await WaitForFreshSnapshotAsync(cache, app, original, timeout.Token);
        Assert.Null((await GetCompilationAsync(updated, "App", timeout.Token)).GetTypeByMetadataName("ConditionalFeature"));
    }

    [Fact]
    public async Task CreatingAPropertyExpandedConditionalImportRefreshesEvaluation()
    {
        var props = Path.Combine(root, "External.props");
        var app = CreateProject("App", """
            #if FEATURE
            public sealed class ConditionalFeature { }
            #endif
            """, """
            <PropertyGroup><FlagsFile>$(MSBuildProjectDirectory)/../External.props</FlagsFile></PropertyGroup>
            <Import Project="$(FlagsFile)" Condition="Exists('$(FlagsFile)')" />
            """);
        using var cache = CreateWorkspaceCache();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var original = await cache.GetSnapshotAsync(app, timeout.Token);
        Assert.Null((await GetCompilationAsync(original, "App", timeout.Token)).GetTypeByMetadataName("ConditionalFeature"));

        File.WriteAllText(props, """
            <Project><PropertyGroup><DefineConstants>FEATURE</DefineConstants></PropertyGroup></Project>
            """);
        var updated = await cache.GetSnapshotAsync(app, timeout.Token);
        Assert.NotSame(original, updated);
        Assert.NotNull((await GetCompilationAsync(updated, "App", timeout.Token)).GetTypeByMetadataName("ConditionalFeature"));
    }

    [Fact]
    public async Task ExternalImportUsedByOnlyOneTargetFrameworkRefreshesTheWorkspace()
    {
        var props = Path.Combine(root, "External.props");
        File.WriteAllText(props, """
            <Project><PropertyGroup><DefineConstants>FEATURE</DefineConstants></PropertyGroup></Project>
            """);
        var app = CreateProject("App", """
            #if FEATURE
            public sealed class ConditionalFeature { }
            #endif
            """, """
            <PropertyGroup>
              <TargetFramework />
              <TargetFrameworks>net10.0;netstandard2.1</TargetFrameworks>
              <FlagsFile>$(MSBuildProjectDirectory)/../External.props</FlagsFile>
            </PropertyGroup>
            <Import Project="$(FlagsFile)" Condition="'$(TargetFramework)' == 'netstandard2.1'" />
            """);
        using var cache = CreateWorkspaceCache();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var original = await cache.GetSnapshotAsync(app, timeout.Token);
        Assert.Equal(2, original.Solution.ProjectIds.Count);
        var standard = Assert.Single(original.Solution.Projects, project => project.Name.Contains("netstandard2.1", StringComparison.Ordinal));
        Assert.NotNull((await GetCompilationAsync(original, standard.Name, timeout.Token)).GetTypeByMetadataName("ConditionalFeature"));

        File.WriteAllText(props, "<Project />");
        var updated = await cache.GetSnapshotAsync(app, timeout.Token);
        Assert.NotSame(original, updated);
        Assert.Null((await GetCompilationAsync(updated, standard.Name, timeout.Token)).GetTypeByMetadataName("ConditionalFeature"));
    }

    [Fact]
    public async Task InPlaceChangesToAnExplicitCompileItemRefreshConcurrentHealthChecks()
    {
        var app = CreateProject("App", "public sealed class Consumer { }",
            """<ItemGroup><Compile Include="Custom.code" /></ItemGroup>""");
        var explicitSource = Path.Combine(Path.GetDirectoryName(app)!, "Custom.code");
        File.WriteAllText(explicitSource, "public sealed class Original { }");
        using var cache = CreateWorkspaceCache();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var requestScope = cache.BeginRequest();
        var original = await cache.GetHealthAsync(app, timeout.Token);
        Assert.NotNull((await GetCompilationAsync(original.Snapshot, "App", timeout.Token)).GetTypeByMetadataName("Original"));

        File.WriteAllText(explicitSource, "public sealed class UpdatedType { }");
        var requests = Enumerable.Range(0, 3).Select(_ => cache.GetHealthAsync(app, timeout.Token)).ToArray();
        var updated = await Task.WhenAll(requests);
        Assert.Single(updated, health => health.ReloadedForThisCheck);
        foreach (var health in updated)
        {
            Assert.Equal(original.ReloadCount + 1, health.ReloadCount);
            Assert.Equal(updated[0].LastLoadDuration, health.LastLoadDuration);
            Assert.Equal(explicitSource, health.LastInvalidatedPath);
            Assert.Same(updated[0].Snapshot, health.Snapshot);
        }

        var compilation = await GetCompilationAsync(updated[0].Snapshot, "App", timeout.Token);
        Assert.NotNull(compilation.GetTypeByMetadataName("UpdatedType"));
        Assert.Null(compilation.GetTypeByMetadataName("Original"));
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

    private SolutionWorkspaceCache CreateWorkspaceCache(int capacity = SolutionWorkspaceCache.DefaultCapacity)
    {
        MsBuildBootstrap.Register();
        var trust = CreateTrustStore(Path.Combine(root, "trust.json"));
        trust.Trust(root, persist: false);
        return new SolutionWorkspaceCache(NullLogger<SolutionWorkspaceCache>.Instance, trust, capacity);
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
