using System.Text.RegularExpressions;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Exceptions;
using Microsoft.Build.Globbing;
using Microsoft.Extensions.Logging;
using MSBuildProject = Microsoft.Build.Evaluation.Project;

namespace CSharpMcp.Workspace;

/// <summary>
/// Describes the external build inputs used by each resolved design-time project variant.
/// </summary>
internal sealed record EvaluatedProjectInputs(
    IReadOnlySet<string> Imports,
    IReadOnlySet<string> ExactPaths,
    EvaluatedInputGlob[] Globs,
    IReadOnlyDictionary<string, List<EvaluatedProjectMetadata>> Projects);

internal sealed record EvaluatedInputGlob(string Directory, IMSBuildGlob Pattern);

internal sealed record EvaluatedPackageReference(string Id, string? Version, string? PrivateAssets);

internal sealed record EvaluatedProjectMetadata(
    string TargetFramework,
    string[] TargetFrameworks,
    bool? IsTestProject,
    EvaluatedPackageReference[] PackageReferences);

internal static class EvaluatedProjectImports
{
    public static EvaluatedProjectInputs Read(
        IReadOnlyDictionary<string, string> workspaceProperties,
        IEnumerable<(string Path, string? TargetFramework)> projectVariants,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var imports = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var exactPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inputGlobs = new List<EvaluatedInputGlob>();
        var evaluatedProjects = new Dictionary<string, List<EvaluatedProjectMetadata>>(StringComparer.OrdinalIgnoreCase);
        var properties = new Dictionary<string, string>(workspaceProperties, StringComparer.OrdinalIgnoreCase)
        {
            ["DesignTimeBuild"] = "true",
            ["BuildProjectReferences"] = "false",
            ["BuildingInsideVisualStudio"] = "true",
            ["ProvideCommandLineArgs"] = "true",
            ["SkipCompilerExecution"] = "true"
        };
        using var collection = new ProjectCollection();
        foreach (var (path, targetFramework) in projectVariants)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var globalProperties = new Dictionary<string, string>(properties, StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(targetFramework))
            {
                globalProperties["TargetFramework"] = targetFramework;
            }

            try
            {
                var project = new MSBuildProject(path, globalProperties, null, collection, ProjectLoadSettings.IgnoreMissingImports);
                if (!evaluatedProjects.TryGetValue(path, out var variants))
                {
                    variants = [];
                    evaluatedProjects.Add(path, variants);
                }

                variants.Add(ReadProjectMetadata(project));
                var resolved = project.Imports;
                var importedFiles = resolved.Select(import => import.ImportedProject).ToArray();
                imports.UnionWith(importedFiles.Select(file => file.FullPath));

                // A condition such as Exists('$(FlagsFile)') can become true after evaluation.
                // Record directly identifiable paths even when MSBuild did not open them yet.
                var resolvedImports = resolved.Select(import => import.ImportingElement).ToHashSet();
                foreach (var importedFile in importedFiles.Append(project.Xml))
                {
                    ReadImportInputs(importedFile, project, resolvedImports, imports, inputGlobs);
                }

                var projectDirectory = Path.GetDirectoryName(project.FullPath)!;
                // An absent reference excluded by an Exists condition still needs a file stamp.
                var projectReferences = project.GetItemsIgnoringCondition("ProjectReference").Select(item => item.EvaluatedInclude);
                var evaluatedPaths = project.GetItems("Reference").Select(item => item.GetMetadataValue("HintPath"))
                    .Concat(project.GetItems("Analyzer").Select(item => item.EvaluatedInclude))
                    .Concat(projectReferences)
                    .Append(project.GetPropertyValue("ProjectAssetsFile"));
                foreach (var evaluatedPath in evaluatedPaths.Where(path => !string.IsNullOrWhiteSpace(path)))
                {
                    try
                    {
                        exactPaths.Add(Path.GetFullPath(evaluatedPath.Trim().Replace('\\', Path.DirectorySeparatorChar), projectDirectory));
                    }
                    catch (ArgumentException)
                    {
                        // Skip malformed item paths without losing the remaining monitored inputs.
                    }
                }

                var globs = project.GetAllGlobs("Compile")
                    .Concat(project.GetAllGlobs("AdditionalFiles"))
                    .Concat(project.GetAllGlobs("ProjectReference"));
                foreach (var glob in globs)
                {
                    var roots = glob.IncludeGlobs.Select(spec => MSBuildGlob.Parse(projectDirectory, spec))
                        .Where(pattern => pattern.IsLegal)
                        .Select(pattern => Path.TrimEndingDirectorySeparator(pattern.FixedDirectoryPart))
                        .Distinct(StringComparer.OrdinalIgnoreCase);
                    inputGlobs.AddRange(roots.Select(root => new EvaluatedInputGlob(root, glob.MsBuildGlob)));
                }

                collection.UnloadProject(project);
            }
            catch (Exception exception) when (exception is InvalidProjectFileException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
            {
                // Roslyn already reported its load state. The cache keeps its lexical monitoring as a fallback.
                logger.LogDebug(exception, "Could not read evaluated build inputs for {ProjectPath}", path);
            }
        }

        return new EvaluatedProjectInputs(imports, exactPaths, inputGlobs.ToArray(), evaluatedProjects);
    }

    private static EvaluatedProjectMetadata ReadProjectMetadata(MSBuildProject project)
    {
        var framework = project.GetPropertyValue("TargetFramework");
        var frameworks = project.GetPropertyValue("TargetFrameworks")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var isTestProject = bool.TryParse(project.GetPropertyValue("IsTestProject"), out var isTest) ||
                            bool.TryParse(project.GetPropertyValue("TestProject"), out isTest)
            ? isTest : (bool?)null;
        var centralVersions = project.GetItems("PackageVersion").GroupBy(item => item.EvaluatedInclude, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Last().GetMetadataValue("Version"), StringComparer.OrdinalIgnoreCase);
        var packages = project.GetItems("PackageReference").OrderBy(item => item.EvaluatedInclude, StringComparer.OrdinalIgnoreCase)
            .Select(item => new EvaluatedPackageReference(item.EvaluatedInclude,
                new[] { item.GetMetadataValue("VersionOverride"), item.GetMetadataValue("Version"), centralVersions.GetValueOrDefault(item.EvaluatedInclude) }
                    .FirstOrDefault(version => !string.IsNullOrEmpty(version)),
                item.HasMetadata("PrivateAssets") ? item.GetMetadataValue("PrivateAssets") : null))
            .ToArray();
        return new EvaluatedProjectMetadata(framework,
            frameworks.Length == 0 && framework.Length != 0 ? [framework] : frameworks, isTestProject, packages);
    }

    private static void ReadImportInputs(
        ProjectRootElement file,
        MSBuildProject project,
        IReadOnlySet<ProjectImportElement> resolvedImports,
        HashSet<string> paths,
        List<EvaluatedInputGlob> globs)
    {
        var directory = Path.GetDirectoryName(file.FullPath)!;
        var toolsetDirectory = project.GetPropertyValue("MSBuildToolsPath");
        // The SDK imports machine- and user-wide extension globs. Keep their resolved files
        // in Imports without adding recursive watchers over global extension directories.
        var monitorGlobs = string.IsNullOrEmpty(toolsetDirectory) ||
                           !SolutionWorkspaceCache.IsWithinDirectory(directory, toolsetDirectory);
        foreach (var import in file.Imports)
        {
            var wasResolved = resolvedImports.Contains(import);
            if (!string.IsNullOrEmpty(import.Sdk) || wasResolved && !monitorGlobs)
            {
                continue;
            }

            // Substitute simple properties in the context of the importing file.
            var expanded = Regex.Replace(import.Project, @"\$\(([\w.-]+)\)", match =>
            {
                var name = match.Groups[1].Value;
                return name.ToUpperInvariant() switch
                {
                    "MSBUILDTHISFILEDIRECTORY" => directory + Path.DirectorySeparatorChar,
                    "MSBUILDTHISFILEFULLPATH" => file.FullPath,
                    "MSBUILDTHISFILE" => Path.GetFileName(file.FullPath),
                    "MSBUILDTHISFILENAME" => Path.GetFileNameWithoutExtension(file.FullPath),
                    "MSBUILDTHISFILEEXTENSION" => Path.GetExtension(file.FullPath),
                    _ => project.GetPropertyValue(name)
                };
            });
            foreach (var value in expanded.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (value.IndexOfAny(['*', '?']) >= 0)
                {
                    if (monitorGlobs && !value.Contains("$(", StringComparison.Ordinal) && !value.Contains("@(", StringComparison.Ordinal) &&
                        !value.Contains("%(", StringComparison.Ordinal) && MSBuildGlob.Parse(directory, value) is { IsLegal: true } glob)
                    {
                        globs.Add(new EvaluatedInputGlob(Path.TrimEndingDirectorySeparator(glob.FixedDirectoryPart), glob));
                    }
                }
                else if (!wasResolved && SolutionWorkspaceCache.ResolveLiteralPath(value, directory) is { } path)
                {
                    paths.Add(path);
                }
            }
        }
    }
}
