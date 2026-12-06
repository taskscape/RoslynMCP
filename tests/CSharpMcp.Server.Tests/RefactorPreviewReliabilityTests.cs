using System.Diagnostics;
using System.Text.Json;
using CSharpMcp.Analysis;
using CSharpMcp.Infrastructure;
using CSharpMcp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CSharpMcp.Tests;

public sealed class RefactorPreviewReliabilityTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "CSharpMcp.Tests", Guid.NewGuid().ToString("N"));
    private readonly SolutionWorkspaceCache cache;
    private readonly RoslynAnalysisService analysis;

    public RefactorPreviewReliabilityTests()
    {
        MsBuildBootstrap.Register();
        Directory.CreateDirectory(root);
        File.WriteAllText(ProjectPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        var trust = new SolutionTrustStore(Path.Combine(root, ".trust", "trusted-paths.json"), NullLogger<SolutionTrustStore>.Instance);
        trust.Trust(root, persist: false);
        cache = new SolutionWorkspaceCache(NullLogger<SolutionWorkspaceCache>.Instance, trust);
        analysis = new RoslynAnalysisService(cache);
    }

    private string ProjectPath => Path.Combine(root, "PreviewFixture.csproj");

    [Fact]
    public async Task SignaturePreviewKeepsEvaluationOrderWhenParametersReorder()
    {
        WriteSource("Program.cs", """
            namespace PreviewFixture;
            public static class Program
            {
                public static int Run()
                {
                    int counter = 0;
                    int Next() => ++counter;
                    return Target(Next(), Next());
                }

                private static int Target(int first, int second) => 100 * first + second;
            }
            """);

        var result = await PreviewAsync("M:PreviewFixture.Program.Target(System.Int32,System.Int32)", signature: "(int second, int first)");

        Assert.False(result.GetProperty("conflicts").GetProperty("hasPotentialConflict").GetBoolean());
        Assert.Equal(102, await RunPreviewAsync(result));
    }

    [Theory]
    [InlineData("Next()", 1)]
    [InlineData("42", 0)]
    public async Task SignaturePreviewFlagsDiscardedArgumentsThatCanAffectBehavior(string argument, int expectedReviewCount)
    {
        WriteSource("Program.cs", $$"""
            namespace PreviewFixture;
            public static class Program
            {
                private static int counter;
                private static int Next() => ++counter;
                private static void Target(int keep, int discard) { }
                public static void Run() => Target(1, {{argument}});
            }
            """);

        var result = await PreviewAsync("M:PreviewFixture.Program.Target(System.Int32,System.Int32)", signature: "(int keep)");
        var conflicts = result.GetProperty("conflicts");
        Assert.Equal(expectedReviewCount != 0, conflicts.GetProperty("hasPotentialConflict").GetBoolean());
        Assert.Equal(expectedReviewCount, conflicts.GetProperty("removedArgumentReviewCount").GetInt32());
        Assert.Equal(expectedReviewCount, conflicts.GetProperty("manualReviewLocations").GetArrayLength());
        Assert.Empty(conflicts.GetProperty("introducedDiagnostics").EnumerateArray());
    }

    [Fact]
    public async Task SignaturePreviewFlagsAReboundOverloadEvenWhenTheEditCompiles()
    {
        WriteSource("Program.cs", """
            namespace PreviewFixture;
            public static class Program
            {
                public static int Run() => Pick(42);
                private static int Pick(int value) => 1;
                private static int Pick(int value, int mode = 1) => 2;
            }
            """);

        const string originalTarget = "M:PreviewFixture.Program.Pick(System.Int32)";
        var result = await PreviewAsync(originalTarget, signature: "(long value)");

        var conflicts = result.GetProperty("conflicts");
        Assert.True(conflicts.GetProperty("hasPotentialConflict").GetBoolean());
        Assert.Empty(conflicts.GetProperty("introducedDiagnostics").EnumerateArray());
        Assert.Equal(1, conflicts.GetProperty("bindingChangeCount").GetInt32());
        var binding = Assert.Single(conflicts.GetProperty("bindingChanges").EnumerateArray());
        Assert.Equal(originalTarget, binding.GetProperty("originalTarget").GetString());
        Assert.Equal("M:PreviewFixture.Program.Pick(System.Int32,System.Int32)", binding.GetProperty("actualTarget").GetString());
        Assert.Equal(2, await RunPreviewAsync(result));
    }

    [Fact]
    public async Task SignaturePreviewChecksCallsOriginallyBoundToSiblingOverloads()
    {
        WriteSource("Program.cs", """
            namespace PreviewFixture;
            public static class Program
            {
                public static int Run() => Pick(42);
                private static int Pick(long value) => 1;
                private static int Pick(int value, int mode = 1) => 2;
            }
            """);

        var result = await PreviewAsync("M:PreviewFixture.Program.Pick(System.Int64)", signature: "(int value)");

        var conflicts = result.GetProperty("conflicts");
        Assert.True(conflicts.GetProperty("hasPotentialConflict").GetBoolean());
        var binding = Assert.Single(conflicts.GetProperty("bindingChanges").EnumerateArray());
        Assert.Equal("M:PreviewFixture.Program.Pick(System.Int32,System.Int32)", binding.GetProperty("originalTarget").GetString());
        Assert.Equal("M:PreviewFixture.Program.Pick(System.Int32)", binding.GetProperty("actualTarget").GetString());
        Assert.Single(result.GetProperty("changes").EnumerateArray());
    }

    [Fact]
    public async Task SignaturePreviewChecksCallsOriginallyBoundToAnInheritedOverload()
    {
        WriteSource("Program.cs", """
            namespace PreviewFixture;
            public class Base
            {
                public int Pick(int value) => 1;
            }
            public class Derived : Base
            {
                public int Pick(string value) => 2;
            }
            public static class Program
            {
                public static int Run() => new Derived().Pick(42);
            }
            """);

        var result = await PreviewAsync("M:PreviewFixture.Derived.Pick(System.String)", signature: "(long value)");

        var conflicts = result.GetProperty("conflicts");
        Assert.True(conflicts.GetProperty("hasPotentialConflict").GetBoolean());
        Assert.Empty(conflicts.GetProperty("introducedDiagnostics").EnumerateArray());
        var binding = Assert.Single(conflicts.GetProperty("bindingChanges").EnumerateArray());
        Assert.Equal("M:PreviewFixture.Base.Pick(System.Int32)", binding.GetProperty("originalTarget").GetString());
        Assert.Equal("M:PreviewFixture.Derived.Pick(System.Int64)", binding.GetProperty("actualTarget").GetString());
        Assert.Equal("rebound", binding.GetProperty("status").GetString());
        Assert.Single(result.GetProperty("changes").EnumerateArray());
        Assert.Equal(2, await RunPreviewAsync(result));
    }

    [Theory]
    [InlineData("new Sample().Pick(1)")]
    [InlineData("(new Sample() as Sample)?.Pick(1) ?? 0")]
    public async Task SignaturePreviewDetectsRebindingFromAnExtensionToAnInstanceMethod(string call)
    {
        WriteSource("Program.cs", $$"""
            namespace PreviewFixture;
            public sealed class Sample
            {
                public int Pick(int value, bool mode) => 2;
            }
            public static class Extensions
            {
                public static int Pick(this Sample sample, int value) => 1;
            }
            public static class Program
            {
                public static int Run() => {{call}};
            }
            """);
        WriteSource("Controls.cs", """
            namespace PreviewFixture;
            public static class OtherExtensions
            {
                public static int Pick<T>(this T value, int number) => 3;
                public static int Control() => new object().Pick(1);
            }
            """);

        var result = await PreviewAsync("M:PreviewFixture.Sample.Pick(System.Int32,System.Boolean)", signature: "(int value)");

        var conflicts = result.GetProperty("conflicts");
        Assert.True(conflicts.GetProperty("hasPotentialConflict").GetBoolean());
        Assert.Empty(conflicts.GetProperty("introducedDiagnostics").EnumerateArray());
        var binding = Assert.Single(conflicts.GetProperty("bindingChanges").EnumerateArray());
        Assert.Equal("M:PreviewFixture.Extensions.Pick(PreviewFixture.Sample,System.Int32)", binding.GetProperty("originalTarget").GetString());
        Assert.Equal("M:PreviewFixture.Sample.Pick(System.Int32)", binding.GetProperty("actualTarget").GetString());
        Assert.Single(result.GetProperty("changes").EnumerateArray());
        Assert.Single(result.GetProperty("documents").EnumerateArray());
        Assert.Equal(2, await RunPreviewAsync(result));
    }

    [Fact]
    public async Task SignaturePreviewPreservesStaticAndReducedExtensionReceivers()
    {
        WriteSource("Program.cs", """
            namespace PreviewFixture;
            public static class Extensions
            {
                public static int Pick(this string sample, int value) => 10 * sample.Length + value;
            }
            public static class Program
            {
                public static int Run() => Extensions.Pick("ab", 1) + "xyz".Pick(2);
            }
            """);

        var result = await PreviewAsync("M:PreviewFixture.Extensions.Pick(System.String,System.Int32)",
            signature: "(this string sample, int value, bool mode = false)");

        var conflicts = result.GetProperty("conflicts");
        Assert.False(conflicts.GetProperty("hasPotentialConflict").GetBoolean());
        Assert.Equal(0, conflicts.GetProperty("removedArgumentReviewCount").GetInt32());
        Assert.Equal(53, await RunPreviewAsync(result));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreviewReportsPatternFailuresInAnUneditedTransitiveConsumer(bool signature)
    {
        const string projectStart = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>";
        foreach (var name in new[] { "Library", "Bridge", "Consumer" })
        {
            Directory.CreateDirectory(Path.Combine(root, name));
        }

        WriteSource("Library/Library.csproj", projectStart + "</Project>");
        WriteSource("Bridge/Bridge.csproj", projectStart + "<ItemGroup><ProjectReference Include=\"../Library/Library.csproj\" /></ItemGroup></Project>");
        WriteSource("Consumer/Consumer.csproj", projectStart + "<ItemGroup><ProjectReference Include=\"../Bridge/Bridge.csproj\" /></ItemGroup></Project>");
        WriteSource("Pattern.slnx", """
            <Solution>
              <Project Path="Library/Library.csproj" />
              <Project Path="Bridge/Bridge.csproj" />
              <Project Path="Consumer/Consumer.csproj" />
            </Solution>
            """);
        WriteSource("Library/Sequence.cs", """
            public sealed class Sequence { public Enumerator GetEnumerator() => new(); }
            public sealed class Enumerator { public int Current => 0; public bool MoveNext() => false; }
            """);
        WriteSource("Bridge/Bridge.cs", "public static class Bridge { public static Sequence Create() => new(); }");
        WriteSource("Consumer/Consumer.cs", "public class Consumer { public void Read() { foreach (var item in Bridge.Create()) { } } }");
        WriteSource("NuGet.Config", "<configuration><packageSources><clear /></packageSources></configuration>");

        var workspace = Path.Combine(root, "Pattern.slnx");
        var restore = new ProcessStartInfo(MsBuildBootstrap.GetDotNetHostPath())
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            ArgumentList = { "restore", workspace, "--disable-build-servers", "-m:1", "-nr:false" }
        };
        using var restoreTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var (exitCode, output, error) = await RoslynAnalysisService.RunApiCompatProcessAsync(restore, restoreTimeout.Token);
        Assert.True(exitCode == 0, output + Environment.NewLine + error);

        var snapshot = await cache.GetSnapshotAsync(workspace, CancellationToken.None);
        var consumer = Assert.Single(snapshot.Solution.Projects, project => project.Name == "Consumer");
        Assert.DoesNotContain((await consumer.GetCompilationAsync())!.GetDiagnostics(), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

        var result = await PreviewAsync("M:Sequence.GetEnumerator", newName: signature ? null : "Enumerate",
            signature: signature ? "(int required)" : null, workspacePath: workspace);

        Assert.All(result.GetProperty("changes").EnumerateArray(), edit => Assert.Equal("Library", edit.GetProperty("project").GetString()));
        Assert.Single(result.GetProperty("changes").EnumerateArray());
        var conflicts = result.GetProperty("conflicts");
        Assert.True(conflicts.GetProperty("hasPotentialConflict").GetBoolean());
        Assert.Contains(conflicts.GetProperty("introducedDiagnostics").EnumerateArray(), diagnostic =>
            diagnostic.GetProperty("Project").GetString() == "Consumer" &&
            diagnostic.GetProperty("Severity").GetString() == "Error");
    }

    [Fact]
    public async Task SignaturePreviewFlagsChangesToInferredMethodTypeArguments()
    {
        WriteSource("Program.cs", """
            namespace PreviewFixture;
            public static class Program
            {
                public static int Run() => Pick(1, 2L);
                private static int Pick<T>(T value, T other) => typeof(T) == typeof(long) ? 64 : 32;
            }
            """);
        const string method = "M:PreviewFixture.Program.Pick``1(``0,``0)";

        var changed = await PreviewAsync(method, signature: "(T value, long other)");

        var conflicts = changed.GetProperty("conflicts");
        Assert.True(conflicts.GetProperty("hasPotentialConflict").GetBoolean());
        Assert.Empty(conflicts.GetProperty("introducedDiagnostics").EnumerateArray());
        var binding = Assert.Single(conflicts.GetProperty("bindingChanges").EnumerateArray());
        Assert.Equal("type-arguments-changed", binding.GetProperty("status").GetString());
        Assert.Equal("long", Assert.Single(binding.GetProperty("originalTypeArguments").EnumerateArray()).GetString());
        Assert.Equal("int", Assert.Single(binding.GetProperty("actualTypeArguments").EnumerateArray()).GetString());
        Assert.Equal(32, await RunPreviewAsync(changed));

        var reordered = await PreviewAsync(method, signature: "(T other, T value)");
        Assert.False(reordered.GetProperty("conflicts").GetProperty("hasPotentialConflict").GetBoolean());
        Assert.Equal(64, await RunPreviewAsync(reordered));
    }

    [Theory]
    [InlineData("class")]
    [InlineData("struct")]
    public async Task SignaturePreviewChecksPrimaryConstructorDeclarationAndCall(string typeKind)
    {
        WriteSource("Program.cs", $$"""
            namespace PreviewFixture;
            public {{typeKind}} Subject(int value)
            {
                public long Value => value;
            }
            public static class Program
            {
                public static int Run() => (int)new Subject(42).Value;
            }
            """);

        var result = await PreviewAsync("M:PreviewFixture.Subject.#ctor(System.Int32)", signature: "(long value)");

        var conflicts = result.GetProperty("conflicts");
        Assert.False(conflicts.GetProperty("hasPotentialConflict").GetBoolean());
        Assert.Empty(conflicts.GetProperty("bindingChanges").EnumerateArray());
        Assert.Contains(result.GetProperty("changes").EnumerateArray(), edit => edit.GetProperty("line").GetInt32() == 2);
        Assert.Contains(result.GetProperty("changes").EnumerateArray(), edit => edit.GetProperty("line").GetInt32() == 8);
        Assert.Equal(42, await RunPreviewAsync(result));
    }

    [Fact]
    public async Task SignaturePreviewFlagsPositionalRecordConstructorForManualReview()
    {
        WriteSource("Program.cs", """
            namespace PreviewFixture;
            public sealed record Subject(int Value);
            public static class Program
            {
                public static int Run() => new Subject(42).Value;
            }
            """);
        const string constructor = "M:PreviewFixture.Subject.#ctor(System.Int32)";

        var result = await PreviewAsync(constructor, signature: "(long Value)");

        Assert.Empty(result.GetProperty("changes").EnumerateArray());
        var conflicts = result.GetProperty("conflicts");
        Assert.True(conflicts.GetProperty("hasPotentialConflict").GetBoolean());
        Assert.Equal(1, conflicts.GetProperty("manualReviewCount").GetInt32());
        var unsupported = Assert.Single(conflicts.GetProperty("unsupportedDeclarations").EnumerateArray());
        Assert.Contains("positional record", unsupported.GetProperty("reason").GetString(), StringComparison.Ordinal);
        Assert.Equal(2, unsupported.GetProperty("location").GetProperty("Line").GetInt32());

        var unchanged = await PreviewAsync(constructor, signature: "(int Value)");
        Assert.False(unchanged.GetProperty("conflicts").GetProperty("hasPotentialConflict").GetBoolean());
    }

    [Fact]
    public async Task SignaturePreviewReviewsAnIntentionallyDroppedNestedCallOnce()
    {
        WriteSource("Program.cs", """
            namespace PreviewFixture;
            public static class Program
            {
                public static int Run() => Target(Target(42));
                private static int Target(int value) => 1;
            }
            """);

        var result = await PreviewAsync("M:PreviewFixture.Program.Target(System.Int32)", signature: "()");

        var conflicts = result.GetProperty("conflicts");
        Assert.True(conflicts.GetProperty("hasPotentialConflict").GetBoolean());
        Assert.Equal(1, conflicts.GetProperty("removedArgumentReviewCount").GetInt32());
        Assert.Equal(1, conflicts.GetProperty("manualReviewCount").GetInt32());
        Assert.Empty(conflicts.GetProperty("bindingChanges").EnumerateArray());
    }

    [Fact]
    public async Task SignaturePreviewPreservesExpandedParamsAndComposesNestedCalls()
    {
        WriteSource("Program.cs", """
            namespace PreviewFixture;
            public static class Program
            {
                public static int Run() => Target(Target(1, 2, 3), 4, 5);
                private static int Target(params int[] values)
                {
                    int result = 0;
                    foreach (var value in values)
                    {
                        result += value;
                    }

                    return result;
                }
            }
            """);

        var result = await PreviewAsync("M:PreviewFixture.Program.Target(System.Int32[])", signature: "(int required, params int[] values)");

        Assert.False(result.GetProperty("conflicts").GetProperty("hasPotentialConflict").GetBoolean());
        Assert.Equal(15, await RunPreviewAsync(result));
    }

    [Fact]
    public async Task SignaturePreviewFlagsMethodGroupsWithoutRewritingTheirEnclosingCall()
    {
        WriteSource("Program.cs", """
            namespace PreviewFixture;
            public static class Program
            {
                public static int Run() => Invoke(Target);
                private static int Target(int value) => value;
                private static int Invoke(System.Func<int, int> handler) => handler(1);
            }
            """);
        const string method = "M:PreviewFixture.Program.Target(System.Int32)";

        var unchanged = await PreviewAsync(method, signature: "(int value)");
        Assert.Empty(unchanged.GetProperty("changes").EnumerateArray());
        Assert.False(unchanged.GetProperty("conflicts").GetProperty("hasPotentialConflict").GetBoolean());

        var changed = await PreviewAsync(method, signature: "(int value, bool flag = false)");
        var conflicts = changed.GetProperty("conflicts");
        Assert.True(conflicts.GetProperty("hasPotentialConflict").GetBoolean());
        Assert.Equal(1, conflicts.GetProperty("manualReviewCount").GetInt32());
        Assert.DoesNotContain(changed.GetProperty("changes").EnumerateArray(), edit => edit.GetProperty("line").GetInt32() == 4);
    }

    [Fact]
    public async Task RenameCursorRejectsChangesToThePreviewRequest()
    {
        WriteSource("Subject.cs", "namespace PreviewFixture; public class Subject { }");
        WriteSource("Usage.cs", "namespace PreviewFixture; public class Usage { public Subject Create() => new(); }");
        const string target = "T:PreviewFixture.Subject";
        const string replacement = "Replacement";

        var first = await PreviewAsync(target, newName: replacement, maxResults: 1);
        var cursor = first.GetProperty("nextCursor").GetString();
        Assert.NotNull(cursor);
        var next = await PreviewAsync(target, newName: replacement, cursor: cursor, maxResults: 1);
        Assert.Equal(1, next.GetProperty("pageOffset").GetInt32());
        var rejection = await Assert.ThrowsAsync<ArgumentException>(() =>
            PreviewAsync(target, newName: "Different", cursor: cursor, maxResults: 1));
        Assert.Equal("cursor", rejection.ParamName);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            PreviewAsync("T:PreviewFixture.Usage", newName: replacement, cursor: cursor, maxResults: 1));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            PreviewAsync(target, newName: replacement, cursor: cursor, maxResults: 1, renameInComments: true));
    }

    [Fact]
    public async Task RenamePreviewReturnsLocalizedEditInsideLargeFile()
    {
        var source = "namespace PreviewFixture;" + Environment.NewLine + "public class Subject { }" +
            Environment.NewLine + "// " + new string('x', 256 * 1024);
        WriteSource("Subject.cs", source);

        var result = await PreviewAsync("T:PreviewFixture.Subject", newName: "Replacement", maxResults: 1);
        var edit = Assert.Single(result.GetProperty("changes").EnumerateArray());

        var start = edit.GetProperty("start").GetInt32();
        var length = edit.GetProperty("length").GetInt32();
        var replacement = Assert.IsType<string>(edit.GetProperty("newText").GetString());
        Assert.InRange(length, 1, "Subject".Length);
        Assert.InRange(replacement.Length, 1, "Replacement".Length);
        Assert.Equal(source.Substring(start, length), edit.GetProperty("oldText").GetString());
        Assert.Equal(source.Replace("Subject", "Replacement", StringComparison.Ordinal), source.Remove(start, length).Insert(start, replacement));
        Assert.Equal(2, edit.GetProperty("line").GetInt32());
        Assert.False(edit.GetProperty("omittedDueToSize").GetBoolean());
        Assert.Equal(source, File.ReadAllText(Path.Combine(root, "Subject.cs")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RenamePreviewReportsOnePhysicalFileMove(bool linked)
    {
        const string source = "namespace PreviewFixture; public class Subject { }";
        WriteSource("Subject.cs", source);
        var workspacePath = ProjectPath;
        if (linked)
        {
            foreach (var project in new[] { "One", "Two" })
            {
                Directory.CreateDirectory(Path.Combine(root, project));
                WriteSource(Path.Combine(project, $"{project}.csproj"), """
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                      <ItemGroup><Compile Include="../Subject.cs" Link="Subject.cs" /></ItemGroup>
                    </Project>
                    """);
            }

            workspacePath = Path.Combine(root, "PreviewFixture.slnx");
            File.WriteAllText(workspacePath, """
                <Solution>
                  <Project Path="One/One.csproj" />
                  <Project Path="Two/Two.csproj" />
                </Solution>
                """);
        }

        var result = await PreviewAsync("T:PreviewFixture.Subject", newName: "Replacement", workspacePath: workspacePath,
            projectName: linked ? "One" : null, renameFile: true);
        var move = Assert.Single(result.GetProperty("documentMoves").EnumerateArray());
        Assert.Equal(Path.Combine(root, "Subject.cs"), move.GetProperty("OldFile").GetString());
        Assert.Equal(Path.Combine(root, "Replacement.cs"), move.GetProperty("NewFile").GetString());
        Assert.Equal(source, File.ReadAllText(Path.Combine(root, "Subject.cs")));
        Assert.False(File.Exists(Path.Combine(root, "Replacement.cs")));
    }

    [Fact]
    public async Task RenamePreviewPagesLinkedEditsAsOneApplicablePhysicalPatch()
    {
        var linkedFile = Path.Combine(root, "Subject.cs");
        WriteSource("Subject.cs", "namespace PreviewFixture; public class Subject { }");
        foreach (var project in new[] { "One", "Two" })
        {
            Directory.CreateDirectory(Path.Combine(root, project));
            WriteSource(Path.Combine(project, $"{project}.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><Compile Include="../Subject.cs" Link="Subject.cs" /></ItemGroup>
                </Project>
                """);
            WriteSource(Path.Combine(project, "Usage.cs"), $$"""
                namespace PreviewFixture;
                public class {{project}} { public Subject Create() => new Subject(); }
                """);
        }

        var workspacePath = Path.Combine(root, "PreviewFixture.slnx");
        File.WriteAllText(workspacePath, """
            <Solution>
              <Project Path="One/One.csproj" />
              <Project Path="Two/Two.csproj" />
            </Solution>
            """);

        var edits = new List<JsonElement>();
        string? cursor = null;
        do
        {
            var result = await PreviewAsync("T:PreviewFixture.Subject", newName: "Replacement", cursor: cursor, maxResults: 1,
                workspacePath: workspacePath, projectName: "One");
            Assert.False(result.GetProperty("conflicts").GetProperty("hasPotentialConflict").GetBoolean());
            Assert.Equal(3, result.GetProperty("changedDocuments").GetInt32());
            Assert.Equal(edits.Count, result.GetProperty("pageOffset").GetInt32());
            var total = result.GetProperty("totalChanges").GetInt32();
            Assert.InRange(total, 3, 5);
            edits.Add(Assert.Single(result.GetProperty("changes").EnumerateArray()));
            cursor = result.GetProperty("nextCursor").GetString();
            Assert.True(edits.Count <= total);
            Assert.Equal(edits.Count < total, cursor is not null);
        }
        while (cursor is not null);

        Assert.Single(edits, edit => edit.GetProperty("file").GetString() == linkedFile);
        var snapshot = await cache.GetSnapshotAsync(workspacePath, CancellationToken.None);
        var solution = snapshot.Solution;
        foreach (var editsForFile in edits.GroupBy(edit => edit.GetProperty("file").GetString()))
        {
            foreach (var document in snapshot.Solution.Projects.SelectMany(project => project.Documents)
                .Where(document => document.FilePath == editsForFile.Key))
            {
                var original = await document.GetTextAsync();
                var changes = editsForFile.Select(edit =>
                {
                    var span = new TextSpan(edit.GetProperty("start").GetInt32(), edit.GetProperty("length").GetInt32());
                    Assert.Equal(original.ToString(span), edit.GetProperty("oldText").GetString());
                    return new TextChange(span, Assert.IsType<string>(edit.GetProperty("newText").GetString()));
                });
                var changed = original.WithChanges(changes);
                Assert.Equal(original.ToString().Replace("Subject", "Replacement", StringComparison.Ordinal), changed.ToString());
                solution = solution.WithDocumentText(document.Id, changed);
            }
        }

        foreach (var project in solution.Projects)
        {
            var compilation = await project.GetCompilationAsync();
            Assert.Empty(compilation!.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        }
    }

    [Theory]
    [InlineData("M", "()")]
    [InlineData("P", "")]
    public async Task RenamePreviewReportsAReboundReferenceInAnIndependentLinkedProject(string symbolKind, string suffix)
    {
        var source = $$"""
            #if ALPHA
            using Current = Alpha.Service;
            #else
            using Current = Beta.Service;
            #endif
            public class Consumer { public int Run() => new Current().Compute{{suffix}}; }
            """;
        var workspacePath = CreateIndependentLinkedProjects(source);
        WriteSource(Path.Combine("Alpha", "Service.cs"), $$"""
            namespace Alpha;
            public class Service { public int Compute{{suffix}} => 1; }
            """);
        WriteSource(Path.Combine("Beta", "Service.cs"), $$"""
            namespace Beta;
            public class Service
            {
                public int Compute{{suffix}} => 2;
                public int Calculate{{suffix}} => 3;
            }
            """);

        var result = await PreviewAsync($"{symbolKind}:Alpha.Service.Compute", newName: "Calculate",
            workspacePath: workspacePath, projectName: "Alpha");

        var conflicts = result.GetProperty("conflicts");
        Assert.True(conflicts.GetProperty("hasPotentialConflict").GetBoolean());
        Assert.Empty(conflicts.GetProperty("introducedDiagnostics").EnumerateArray());
        Assert.Equal(1, conflicts.GetProperty("bindingChangeCount").GetInt32());
        var binding = Assert.Single(conflicts.GetProperty("bindingChanges").EnumerateArray());
        Assert.Equal("Beta", binding.GetProperty("location").GetProperty("Project").GetString());
        Assert.Equal(Path.Combine(root, "Shared.cs"), binding.GetProperty("location").GetProperty("File").GetString());
        Assert.Equal("rebound", binding.GetProperty("status").GetString());
        Assert.Equal($"{symbolKind}:Beta.Service.Compute", binding.GetProperty("originalTarget").GetString());
        Assert.Equal($"{symbolKind}:Beta.Service.Calculate", binding.GetProperty("actualTarget").GetString());
        Assert.Equal(source, File.ReadAllText(Path.Combine(root, "Shared.cs")));
    }

    [Theory]
    [InlineData("unresolved")]
    [InlineData("rebound")]
    [InlineData("unchanged")]
    public async Task SignaturePreviewChecksThePhysicalPatchInAnIndependentLinkedProject(string expectedBinding)
    {
        var betaMethods = expectedBinding switch
        {
            "rebound" => "public int Compute(int value) => value; public int Compute(int value, int extra) => extra;",
            "unchanged" => "public int Compute(int value, int extra = 0) => value;",
            _ => "public int Compute(int value) => value;"
        };
        var source = $$"""
            #if ALPHA
            using Current = Alpha.Service;
            namespace Alpha { public class Service { public int Compute(int value) => value; } }
            #else
            using Current = Beta.Service;
            namespace Beta { public class Service { {{betaMethods}} } }
            #endif
            public class Consumer { public int Run() => new Current().Compute(1); }
            """;
        var workspacePath = CreateIndependentLinkedProjects(source);

        var result = await PreviewAsync("M:Alpha.Service.Compute(System.Int32)", signature: "(int value, int extra)",
            workspacePath: workspacePath, projectName: "Alpha");
        var conflicts = result.GetProperty("conflicts");
        Assert.Equal(expectedBinding != "unchanged", conflicts.GetProperty("hasPotentialConflict").GetBoolean());
        var diagnostics = conflicts.GetProperty("introducedDiagnostics").EnumerateArray();
        if (expectedBinding == "unresolved")
        {
            Assert.Contains(diagnostics, diagnostic => diagnostic.GetProperty("Project").GetString() == "Beta" &&
                diagnostic.GetProperty("Id").GetString() == "CS1739");
        }
        else
        {
            Assert.Empty(diagnostics);
        }

        var bindings = conflicts.GetProperty("bindingChanges").EnumerateArray();
        if (expectedBinding == "unchanged")
        {
            Assert.Empty(bindings);
        }
        else
        {
            var binding = Assert.Single(bindings);
            Assert.Equal("Beta", binding.GetProperty("location").GetProperty("Project").GetString());
            Assert.Equal(expectedBinding, binding.GetProperty("status").GetString());
            Assert.Equal("M:Beta.Service.Compute(System.Int32)", binding.GetProperty("originalTarget").GetString());
            Assert.Equal(expectedBinding == "rebound" ? "M:Beta.Service.Compute(System.Int32,System.Int32)" : null,
                binding.GetProperty("actualTarget").GetString());
        }

        Assert.Equal(source, File.ReadAllText(Path.Combine(root, "Shared.cs")));
    }

    private string CreateIndependentLinkedProjects(string source)
    {
        WriteSource("Shared.cs", source);
        foreach (var project in new[] { "Alpha", "Beta" })
        {
            Directory.CreateDirectory(Path.Combine(root, project));
            WriteSource(Path.Combine(project, $"{project}.csproj"), $$"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <DefineConstants>{{project.ToUpperInvariant()}}</DefineConstants>
                  </PropertyGroup>
                  <ItemGroup><Compile Include="../Shared.cs" Link="Shared.cs" /></ItemGroup>
                </Project>
                """);
        }

        var workspacePath = Path.Combine(root, "PreviewFixture.slnx");
        File.WriteAllText(workspacePath, """
            <Solution>
              <Project Path="Alpha/Alpha.csproj" />
              <Project Path="Beta/Beta.csproj" />
            </Solution>
            """);
        return workspacePath;
    }

    [Fact]
    public async Task DiagnosticDeltaIgnoresLineMovementAndCountsDuplicateOccurrences()
    {
        const string before = """
            public static class Source
            {
                public static void Run()
                {
                    Missing();
                    Missing();
                }
            }
            """;
        WriteSource("Source.cs", before);
        var baseline = await DiagnosticsDeltaAsync();
        var token = baseline.GetProperty("baselineToken").GetString();
        Assert.Equal(2, baseline.GetProperty("diagnosticCount").GetInt32());

        var movedSource = Environment.NewLine + before;
        WriteSource("Source.cs", movedSource);
        await WaitForSourceAsync(movedSource);
        var moved = await DiagnosticsDeltaAsync(token);
        Assert.Empty(moved.GetProperty("introduced").EnumerateArray());
        Assert.Empty(moved.GetProperty("resolved").EnumerateArray());

        var edited = """
            public static class Source
            {
                public static void Run()
                {
                    Missing();
                    AlsoMissing();
                }
            }
            """;
        WriteSource("Source.cs", edited);
        await WaitForSourceAsync(edited);
        var delta = await DiagnosticsDeltaAsync(token);
        Assert.Contains("AlsoMissing", Assert.Single(delta.GetProperty("introduced").EnumerateArray())
            .GetProperty("Message").GetString(), StringComparison.Ordinal);
        var resolved = Assert.Single(delta.GetProperty("resolved").EnumerateArray());
        Assert.Contains("Missing", resolved.GetProperty("Message").GetString(), StringComparison.Ordinal);
        Assert.Equal(6, resolved.GetProperty("Line").GetInt32());
    }

    [Fact]
    public async Task DiagnosticDeltaKeepsDistinctDeclarationsAndPrioritizesErrors()
    {
        const string before = """
            public static class Source
            {
                public static void First() { Missing(); }
                public static void Second() { }
            }
            """;
        WriteSource("Source.cs", before);
        var baseline = await DiagnosticsDeltaAsync(minimumSeverity: "warning");
        var token = baseline.GetProperty("baselineToken").GetString();

        const string after = """
            public static class Source
            {
                public static void First() { }
                public static void Second() { Missing(); int unused; }
            }
            """;
        WriteSource("Source.cs", after);
        await WaitForSourceAsync(after);

        var delta = await DiagnosticsDeltaAsync(token, minimumSeverity: "warning");
        Assert.Equal(2, delta.GetProperty("introduced").GetArrayLength());
        var resolved = Assert.Single(delta.GetProperty("resolved").EnumerateArray());
        Assert.Equal(3, resolved.GetProperty("Line").GetInt32());

        var limited = await DiagnosticsDeltaAsync(token, minimumSeverity: "warning", maxResults: 1);
        var introduced = Assert.Single(limited.GetProperty("introduced").EnumerateArray());
        Assert.Equal("CS0103", introduced.GetProperty("Id").GetString());
        Assert.Equal("Error", introduced.GetProperty("Severity").GetString());
        Assert.Equal(4, introduced.GetProperty("Line").GetInt32());
    }

    private async Task<JsonElement> PreviewAsync(
        string symbol,
        string? newName = null,
        string? signature = null,
        string? cursor = null,
        int maxResults = 50,
        bool renameInComments = false,
        string? workspacePath = null,
        string? projectName = null,
        bool renameFile = false)
    {
        var result = await analysis.GetRenamePreviewAsync(
            workspacePath ?? ProjectPath, symbol, signature is null ? "rename" : "signature", newName, signature, projectName,
            renameInStrings: false, renameInComments, renameOverloads: false, renameFile, expectedFingerprint: null,
            cursor, maxResults, CancellationToken.None);
        return JsonSerializer.SerializeToElement(result).GetProperty("Data");
    }

    private async Task<JsonElement> DiagnosticsDeltaAsync(string? token = null, string minimumSeverity = "error", int maxResults = 50)
    {
        var result = await analysis.GetDiagnosticsDeltaAsync(
            ProjectPath, token, projectName: null, minimumSeverity, includeAnalyzers: false,
            maxResults, CancellationToken.None);
        return JsonSerializer.SerializeToElement(result).GetProperty("Data");
    }

    private async Task<int> RunPreviewAsync(JsonElement preview)
    {
        var snapshot = await cache.GetSnapshotAsync(ProjectPath, CancellationToken.None);
        var solution = snapshot.Solution;
        var project = Assert.Single(solution.Projects);
        foreach (var edits in preview.GetProperty("changes").EnumerateArray().GroupBy(edit => edit.GetProperty("file").GetString()))
        {
            var document = Assert.Single(project.Documents, document => document.FilePath == edits.Key);
            var source = await document.GetTextAsync();
            var changes = edits.Select(edit =>
            {
                var span = new TextSpan(edit.GetProperty("start").GetInt32(), edit.GetProperty("length").GetInt32());
                Assert.Equal(source.ToString(span), edit.GetProperty("oldText").GetString());
                return new TextChange(span, Assert.IsType<string>(edit.GetProperty("newText").GetString()));
            });
            solution = solution.WithDocumentText(document.Id, source.WithChanges(changes));
        }

        var compilation = await solution.GetProject(project.Id)!.GetCompilationAsync();
        using var output = new MemoryStream();
        var emitted = compilation!.Emit(output);
        Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
        var assembly = System.Reflection.Assembly.Load(output.ToArray());
        return Assert.IsType<int>(assembly.GetType("PreviewFixture.Program")!.GetMethod("Run")!.Invoke(null, null));
    }

    private async Task WaitForSourceAsync(string expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var snapshot = await cache.GetSnapshotAsync(ProjectPath, timeout.Token);
            var document = Assert.Single(snapshot.Solution.Projects.SelectMany(project => project.Documents), document => document.Name == "Source.cs");
            if (string.Equals((await document.GetTextAsync(timeout.Token)).ToString(), expected, StringComparison.Ordinal))
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token);
        }
    }

    private void WriteSource(string file, string source) => File.WriteAllText(Path.Combine(root, file), source);

    public void Dispose()
    {
        cache.Dispose();
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
            // A background MSBuild process can briefly hold files on shutdown.
        }
        catch (UnauthorizedAccessException)
        {
            // Antivirus scanning can briefly hold generated test assets on Windows.
        }
    }
}
