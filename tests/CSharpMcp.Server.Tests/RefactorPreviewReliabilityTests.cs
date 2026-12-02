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

    private async Task<JsonElement> PreviewAsync(
        string symbol,
        string? newName = null,
        string? signature = null,
        string? cursor = null,
        int maxResults = 50,
        bool renameInComments = false)
    {
        var result = await analysis.GetRenamePreviewAsync(
            ProjectPath, symbol, signature is null ? "rename" : "signature", newName, signature, projectName: null,
            renameInStrings: false, renameInComments, renameOverloads: false, renameFile: false, expectedFingerprint: null,
            cursor, maxResults, CancellationToken.None);
        return JsonSerializer.SerializeToElement(result).GetProperty("Data");
    }

    private async Task<JsonElement> DiagnosticsDeltaAsync(string? token = null)
    {
        var result = await analysis.GetDiagnosticsDeltaAsync(
            ProjectPath, token, projectName: null, minimumSeverity: "error", includeAnalyzers: false,
            maxResults: 50, CancellationToken.None);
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
