using System.Diagnostics;
using System.IO.Compression;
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReferencedBinaryCreationReplacementAndDeletionRefreshDiagnostics(bool useExpandedHintPath)
    {
        var libraryDirectory = Directory.CreateDirectory(Path.Combine(root, "Library", "Debug")).FullName;
        var reference = Path.Combine(libraryDirectory, "Feature.dll");
        var app = CreateProject("App", "public sealed class Consumer { public FixtureLibrary.Original Value { get; set; } = new(); }",
            useExpandedHintPath
                ? """
                  <PropertyGroup>
                    <ReferenceDirectory>$(MSBuildProjectDirectory)/../Library/$(Configuration)</ReferenceDirectory>
                  </PropertyGroup>
                  <ItemGroup><Reference Include="Feature"><HintPath>$(ReferenceDirectory)/Feature.dll</HintPath></Reference></ItemGroup>
                  """
                : """<ItemGroup><Reference Include="Feature"><HintPath>../Library/Debug/Feature.dll</HintPath></Reference></ItemGroup>""");
        using var cache = CreateWorkspaceCache();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var missing = await cache.GetSnapshotAsync(app, timeout.Token);
        var missingCompilation = await GetCompilationAsync(missing, "App", timeout.Token);
        Assert.Contains(missingCompilation.GetDiagnostics(timeout.Token), diagnostic => diagnostic.Id == "CS0246");
        var release = new WorkspaceLoadOptions("Release", null);
        var releaseSnapshot = useExpandedHintPath ? await cache.GetSnapshotAsync(app, release, timeout.Token) : null;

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
        if (releaseSnapshot is not null)
        {
            Assert.Same(releaseSnapshot, await cache.GetSnapshotAsync(app, release, timeout.Token));
        }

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
    public async Task RetiredEvaluationIsDisposedWhenItsOwnReadersFinish()
    {
        var app = CreateProject("App", "public sealed class Original { }");
        using var cache = CreateWorkspaceCache();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var firstRequest = cache.BeginRequest();
        var first = await cache.GetSnapshotAsync(app, timeout.Token);

        File.WriteAllText(Path.ChangeExtension(app, ".cs"), "public sealed class Intermediate { }");
        WorkspaceSnapshot intermediate;
        using (cache.BeginRequest())
        {
            intermediate = await WaitForFreshSnapshotAsync(cache, app, first, timeout.Token);
            File.WriteAllText(Path.ChangeExtension(app, ".cs"), "public sealed class Current { }");
            using (cache.BeginRequest())
            {
                var current = await WaitForFreshSnapshotAsync(cache, app, intermediate, timeout.Token);
                Assert.NotNull((await GetCompilationAsync(current, "App", timeout.Token)).GetTypeByMetadataName("Current"));
            }

            Assert.Single(intermediate.Solution.Workspace.CurrentSolution.Projects);
            Assert.Single(first.Solution.Workspace.CurrentSolution.Projects);
        }

        // A retired workspace clears its current solution when disposed. Its cached immutable solution
        // still exists, so checking that immutable solution alone would miss retained workspace state.
        Assert.Empty(intermediate.Solution.Workspace.CurrentSolution.Projects);
        Assert.Single(first.Solution.Workspace.CurrentSolution.Projects);
        firstRequest.Dispose();
        Assert.Empty(first.Solution.Workspace.CurrentSolution.Projects);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkspaceWatcherRecoversAndCachesUnchangedRequests(bool recoverableOverflow)
    {
        var app = CreateProject("App", "public sealed class Consumer { }");
        var watchers = new List<TestFileSystemWatcher>();
        using var cache = CreateWorkspaceCache(watcherFactory: directory =>
        {
            var watcher = new TestFileSystemWatcher(directory);
            watchers.Add(watcher);
            return watcher;
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var original = await cache.GetHealthAsync(app, timeout.Token);
        Assert.False(original.IsInvalidated);
        var firstWatcher = Assert.Single(watchers);

        firstWatcher.ReportError(recoverableOverflow ? new InternalBufferOverflowException("overflow") : new IOException("watch failed"));
        var recovered = await cache.GetHealthAsync(app, timeout.Token);
        Assert.True(recovered.ReloadedForThisCheck);
        Assert.False(recovered.IsInvalidated);
        Assert.Equal("WatcherError", recovered.LastInvalidationReason);
        Assert.Equal(2, watchers.Count);
        Assert.NotSame(firstWatcher, watchers[1]);

        var reused = await cache.GetHealthAsync(app, timeout.Token);
        Assert.False(reused.ReloadedForThisCheck);
        Assert.Equal(original.ReloadCount + 1, reused.ReloadCount);
        Assert.Same(recovered.Snapshot, reused.Snapshot);

        File.WriteAllText(Path.ChangeExtension(app, ".cs"), "public sealed class Changed { }");
        var afterChange = await WaitForFreshSnapshotAsync(cache, app, reused.Snapshot, timeout.Token);
        Assert.NotNull((await GetCompilationAsync(afterChange, "App", timeout.Token)).GetTypeByMetadataName("Changed"));
    }

    [Fact]
    public async Task WorkspaceWatcherStartupRetriesAfterTransientFailure()
    {
        var app = CreateProject("App", "public sealed class Consumer { }");
        var watcherAvailable = false;
        using var cache = CreateWorkspaceCache(watcherFactory: directory => watcherAvailable
            ? new FileSystemWatcher(directory)
            : throw new IOException("watch unavailable"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var failed = await cache.GetHealthAsync(app, timeout.Token);
        Assert.True(failed.IsInvalidated);
        Assert.Equal("WatcherStartFailed", failed.LastInvalidationReason);

        watcherAvailable = true;
        var recovered = await cache.GetHealthAsync(app, timeout.Token);
        Assert.False(recovered.IsInvalidated);
        Assert.True(recovered.ReloadedForThisCheck);
        Assert.Same(recovered.Snapshot, await cache.GetSnapshotAsync(app, timeout.Token));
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddingFilesMatchedByExternalImportGlobsRefreshesEvaluation(bool existingMatch)
    {
        var shared = Path.Combine(root, "Shared");
        if (existingMatch)
        {
            Directory.CreateDirectory(shared);
            File.WriteAllText(Path.Combine(shared, "001.Base.props"), "<Project />");
        }

        var app = CreateProject("App", """
            #if FEATURE
            public sealed class ConditionalFeature { }
            #endif
            """, """
            <PropertyGroup><SharedImports>$(MSBuildProjectDirectory)/../Shared</SharedImports></PropertyGroup>
            <Import Project="$(SharedImports)/*.props" />
            """);
        using var cache = CreateWorkspaceCache();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var initial = await cache.GetHealthAsync(app, timeout.Token);
        var original = initial.IsInvalidated ? await cache.GetSnapshotAsync(app, timeout.Token) : initial.Snapshot;
        Assert.Null((await GetCompilationAsync(original, "App", timeout.Token)).GetTypeByMetadataName("ConditionalFeature"));

        File.WriteAllText(Path.Combine(root, "Unrelated.props"), "<Project />");
        await Task.Delay(200, timeout.Token);
        Assert.Same(original, await cache.GetSnapshotAsync(app, timeout.Token));

        Directory.CreateDirectory(shared);
        File.WriteAllText(Path.Combine(shared, "002.Flags.props"),
            "<Project><PropertyGroup><DefineConstants>FEATURE</DefineConstants></PropertyGroup></Project>");
        var updated = await WaitForFreshSnapshotAsync(cache, app, original, timeout.Token);
        Assert.NotNull((await GetCompilationAsync(updated, "App", timeout.Token)).GetTypeByMetadataName("ConditionalFeature"));
    }

    [Fact]
    public async Task AddingGlobbedAdditionalFilesRefreshesSourceGeneratorInputs()
    {
        var generatorPath = Path.Combine(root, "AdditionalFileGenerator.dll");
        var runtimeAssembly = Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "System.Runtime.dll");
        var generator = CSharpCompilation.Create("AdditionalFileGenerator",
            [CSharpSyntaxTree.ParseText("""
                using Microsoft.CodeAnalysis;

                [Generator]
                public sealed class AdditionalFileGenerator : ISourceGenerator
                {
                    public void Initialize(GeneratorInitializationContext context) { }

                    public void Execute(GeneratorExecutionContext context)
                    {
                        foreach (var file in context.AdditionalFiles)
                        {
                            var name = file.GetText(context.CancellationToken).ToString().Trim();
                            context.AddSource(name + ".g.cs", "public sealed class " + name + " { }");
                        }
                    }
                }
                """)],
            new[] { typeof(object).Assembly.Location, runtimeAssembly, typeof(ISourceGenerator).Assembly.Location,
                    typeof(System.Collections.Immutable.ImmutableArray<>).Assembly.Location }
                .Select(path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var emitted = generator.Emit(generatorPath);
        Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));

        var app = CreateProject("App", "public sealed class Consumer { public Later Value { get; set; } = new(); }",
            $"""
             <ItemGroup>
               <Analyzer Include="{SecurityElement.Escape(generatorPath)}" />
               <AdditionalFiles Include="Definitions/*.txt" />
             </ItemGroup>
             """);
        var definitions = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(app)!, "Definitions")).FullName;
        using var cache = CreateWorkspaceCache();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var initial = await cache.GetHealthAsync(app, timeout.Token);
        var original = initial.IsInvalidated ? await cache.GetSnapshotAsync(app, timeout.Token) : initial.Snapshot;
        var originalCompilation = await GetCompilationAsync(original, "App", timeout.Token);
        Assert.Contains(originalCompilation.GetDiagnostics(timeout.Token), diagnostic => diagnostic.Id == "CS0246");

        File.WriteAllText(Path.Combine(definitions, "Unrelated.md"), "Notes");
        await Task.Delay(200, timeout.Token);
        Assert.Same(original, await cache.GetSnapshotAsync(app, timeout.Token));

        File.WriteAllText(Path.Combine(definitions, "Later.txt"), "Later");
        var updated = await WaitForFreshSnapshotAsync(cache, app, original, timeout.Token);
        var updatedCompilation = await GetCompilationAsync(updated, "App", timeout.Token);
        Assert.NotNull(updatedCompilation.GetTypeByMetadataName("Later"));
        Assert.DoesNotContain(updatedCompilation.GetDiagnostics(timeout.Token), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task RestoringPackagesIntoRedirectedAssetsDirectoryRefreshesReferences()
    {
        const string packageName = "RestoreFixture";
        var feed = Directory.CreateDirectory(Path.Combine(root, "Feed")).FullName;
        var packages = Path.Combine(root, "Packages");
        var intermediate = Path.Combine(root, "Intermediate");
        var app = CreateProject("App", "public sealed class Consumer { public Fixture.Feature Value { get; set; } = new(); }",
            $"""<ItemGroup><PackageReference Include="{packageName}" Version="1.*" /></ItemGroup>""");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(app)!, "Directory.Build.props"), """
            <Project>
              <PropertyGroup><BaseIntermediateOutputPath>../Intermediate/</BaseIntermediateOutputPath></PropertyGroup>
            </Project>
            """);
        var library = CreateProject("Library", "public sealed class Library { }");
        using var cache = CreateWorkspaceCache();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var librarySnapshot = await cache.GetSnapshotAsync(library, timeout.Token);
        var libraryCompilation = await GetCompilationAsync(librarySnapshot, "Library", timeout.Token);

        void WritePackage(string version, string type)
        {
            var compilation = CSharpCompilation.Create(packageName,
                [CSharpSyntaxTree.ParseText($"namespace Fixture; public sealed class {type} {{ }}")],
                libraryCompilation.References,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var archive = ZipFile.Open(Path.Combine(feed, $"{packageName}.{version}.nupkg"), ZipArchiveMode.Create);
            using (var specification = new StreamWriter(archive.CreateEntry(packageName + ".nuspec").Open()))
            {
                specification.Write($"""
                    <?xml version="1.0"?>
                    <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
                      <metadata><id>{packageName}</id><version>{version}</version><authors>Test</authors><description>Local test package</description></metadata>
                    </package>
                    """);
            }

            using var assembly = new MemoryStream();
            var emitted = compilation.Emit(assembly, cancellationToken: timeout.Token);
            Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
            using var destination = archive.CreateEntry($"lib/net10.0/{packageName}.dll").Open();
            assembly.Position = 0;
            assembly.CopyTo(destination);
        }

        async Task RestoreAsync(string version)
        {
            var startInfo = new ProcessStartInfo(MsBuildBootstrap.GetDotNetHostPath())
            {
                WorkingDirectory = Path.GetDirectoryName(app)!,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var argument in new[] { "restore", app, "--source", feed, "--packages", packages, "--force-evaluate" })
            {
                startInfo.ArgumentList.Add(argument);
            }

            using var process = Process.Start(startInfo)!;
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                Assert.True(process.ExitCode == 0, (await output) + (await errors));
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }

            using var assets = JsonDocument.Parse(File.ReadAllText(Path.Combine(intermediate, "project.assets.json")));
            Assert.True(assets.RootElement.GetProperty("libraries").TryGetProperty($"{packageName}/{version}", out _));
        }

        WritePackage("1.0.0", "Earlier");
        await RestoreAsync("1.0.0");
        var initial = await cache.GetHealthAsync(app, timeout.Token);
        var original = initial.IsInvalidated ? await cache.GetSnapshotAsync(app, timeout.Token) : initial.Snapshot;
        var originalCompilation = await GetCompilationAsync(original, "App", timeout.Token);
        Assert.Contains(originalCompilation.GetDiagnostics(timeout.Token), diagnostic => diagnostic.Id == "CS0234");
        var imports = new[] { "App.csproj.nuget.g.props", "App.csproj.nuget.g.targets" }
            .Select(name => Path.Combine(intermediate, name))
            .ToDictionary(path => path, InputFileStamp.Read);

        WritePackage("1.1.0", "Feature");
        await RestoreAsync("1.1.0");
        Assert.All(imports, import => Assert.Equal(import.Value, InputFileStamp.Read(import.Key)));
        var updated = await cache.GetSnapshotAsync(app, timeout.Token);
        Assert.NotSame(original, updated);
        var updatedCompilation = await GetCompilationAsync(updated, "App", timeout.Token);
        Assert.DoesNotContain(updatedCompilation.GetDiagnostics(timeout.Token), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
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

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task AddingFilesMatchedByEvaluatedCompileGlobsRefreshesCompilation(bool external, bool existingMatch)
    {
        var extension = external ? "cs" : "code";
        var glob = external ? "../Shared/**/*.cs" : "Shared/**/*.code";
        var app = CreateProject("App", "public sealed class Consumer { public Later Value { get; set; } = new(); }",
            $"""
             <PropertyGroup><SharedCompileGlob>{glob}</SharedCompileGlob></PropertyGroup>
             <ItemGroup><Compile Include="$(SharedCompileGlob)" LinkBase="Shared" /></ItemGroup>
             """);
        var shared = Path.Combine(external ? root : Path.GetDirectoryName(app)!, "Shared");
        if (existingMatch || !external)
        {
            Directory.CreateDirectory(shared);
        }

        if (existingMatch)
        {
            File.WriteAllText(Path.Combine(shared, $"Existing.{extension}"), "public sealed class Existing { }");
        }

        using var cache = CreateWorkspaceCache();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var initial = await cache.GetHealthAsync(app, timeout.Token);
        var before = initial.IsInvalidated ? await cache.GetSnapshotAsync(app, timeout.Token) : initial.Snapshot;
        var originalCompilation = await GetCompilationAsync(before, "App", timeout.Token);
        Assert.Contains(originalCompilation.GetDiagnostics(timeout.Token), diagnostic => diagnostic.Id == "CS0246");
        if (external)
        {
            File.WriteAllText(Path.Combine(root, "Unrelated.cs"), "public sealed class Unrelated { }");
            await Task.Delay(200, timeout.Token);
            Assert.Same(before, await cache.GetSnapshotAsync(app, timeout.Token));
        }

        Directory.CreateDirectory(shared);
        File.WriteAllText(Path.Combine(shared, $"New.{extension}"), "public sealed class Later { }");
        var after = await WaitForFreshSnapshotAsync(cache, app, before, timeout.Token);
        var refreshed = await GetCompilationAsync(after, "App", timeout.Token);
        Assert.NotNull(refreshed.GetTypeByMetadataName("Later"));
        Assert.DoesNotContain(refreshed.GetDiagnostics(timeout.Token), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task AddingTheFirstMatchForAnExternalProjectReferenceGlobRefreshesTheWorkspace()
    {
        var app = CreateProject("App", "public sealed class Consumer { }",
            """
            <PropertyGroup><SiblingProjects>../References/*/*.csproj</SiblingProjects></PropertyGroup>
            <ItemGroup><ProjectReference Include="$(SiblingProjects)" /></ItemGroup>
            """);
        var libraryDirectory = Directory.CreateDirectory(Path.Combine(root, "References", "Library")).FullName;
        using var cache = CreateWorkspaceCache();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var initial = await cache.GetHealthAsync(app, timeout.Token);
        var before = initial.IsInvalidated ? await cache.GetSnapshotAsync(app, timeout.Token) : initial.Snapshot;
        Assert.Single(before.Solution.Projects);
        Assert.Null((await GetCompilationAsync(before, "App", timeout.Token)).GetTypeByMetadataName("Library.Component"));

        File.WriteAllText(Path.Combine(libraryDirectory, "Component.cs"), "namespace Library; public sealed class Component { }");
        File.WriteAllText(Path.Combine(libraryDirectory, "Library.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
            </Project>
            """);

        var refreshed = await WaitForFreshSnapshotAsync(cache, app, before, timeout.Token);
        Assert.Equal(2, refreshed.Solution.ProjectIds.Count);
        Assert.NotNull((await GetCompilationAsync(refreshed, "App", timeout.Token)).GetTypeByMetadataName("Library.Component"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreatingAConditionalExternalProjectReferenceRefreshesTheWorkspace(bool importedItemGroup)
    {
        var app = CreateProject("App", "public sealed class Consumer { }", importedItemGroup ? """
            <Import Project="References.props" />
            """ : """
            <PropertyGroup><SiblingProject>../Library/Library.csproj</SiblingProject></PropertyGroup>
            <ItemGroup><ProjectReference Include="$(SiblingProject)" Condition="Exists('$(SiblingProject)')" /></ItemGroup>
            """);
        if (importedItemGroup)
        {
            File.WriteAllText(Path.Combine(root, "App", "References.props"), """
                <Project>
                  <PropertyGroup><SiblingProject>../Library/Library.csproj</SiblingProject></PropertyGroup>
                  <ItemGroup Condition="Exists('$(SiblingProject)')">
                    <ProjectReference Include="$(SiblingProject)" />
                  </ItemGroup>
                </Project>
                """);
        }

        using var cache = CreateWorkspaceCache();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var initial = await cache.GetHealthAsync(app, timeout.Token);
        Assert.Single(initial.Snapshot.Solution.Projects);
        Assert.Empty(initial.Snapshot.LoadDiagnostics);
        Assert.Same(initial.Snapshot, await cache.GetSnapshotAsync(app, timeout.Token));

        CreateProject("Library", "namespace Library; public sealed class Component { }");
        var refreshed = await cache.GetHealthAsync(app, timeout.Token);

        Assert.True(refreshed.ReloadedForThisCheck);
        Assert.Equal(initial.ReloadCount + 1, refreshed.ReloadCount);
        Assert.Equal(2, refreshed.Snapshot.Solution.ProjectIds.Count);
        Assert.NotNull((await GetCompilationAsync(refreshed.Snapshot, "App", timeout.Token))
            .GetTypeByMetadataName("Library.Component"));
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

    private SolutionWorkspaceCache CreateWorkspaceCache(
        int capacity = SolutionWorkspaceCache.DefaultCapacity, Func<string, FileSystemWatcher>? watcherFactory = null)
    {
        MsBuildBootstrap.Register();
        var trust = CreateTrustStore(Path.Combine(root, "trust.json"));
        trust.Trust(root, persist: false);
        return new SolutionWorkspaceCache(NullLogger<SolutionWorkspaceCache>.Instance, trust, capacity, watcherFactory);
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

    private sealed class TestFileSystemWatcher(string path) : FileSystemWatcher(path)
    {
        public void ReportError(Exception exception) => OnError(new ErrorEventArgs(exception));
    }
}
