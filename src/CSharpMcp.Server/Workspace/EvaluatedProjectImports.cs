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
    IReadOnlySet<string> BinaryPaths,
    EvaluatedCompileGlob[] CompileGlobs);

internal sealed record EvaluatedCompileGlob(string Directory, IMSBuildGlob Pattern);

internal static class EvaluatedProjectImports
{
    public static EvaluatedProjectInputs Read(
        IReadOnlyDictionary<string, string> workspaceProperties,
        IEnumerable<(string Path, string? TargetFramework)> projectVariants,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var imports = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var binaryPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var compileGlobs = new List<EvaluatedCompileGlob>();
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
                var resolved = project.Imports;
                var importedFiles = resolved.Select(import => import.ImportedProject).ToArray();
                imports.UnionWith(importedFiles.Select(file => file.FullPath));

                // A condition such as Exists('$(FlagsFile)') can become true after evaluation.
                // Record directly identifiable paths even when MSBuild did not open them yet.
                var resolvedImports = resolved.Select(import => import.ImportingElement).ToHashSet();
                foreach (var importedFile in importedFiles.Append(project.Xml))
                {
                    ReadUnresolvedImports(importedFile, project, resolvedImports, imports);
                }

                var projectDirectory = Path.GetDirectoryName(project.FullPath)!;
                var evaluatedBinaryPaths = project.GetItems("Reference").Select(item => item.GetMetadataValue("HintPath"))
                    .Concat(project.GetItems("Analyzer").Select(item => item.EvaluatedInclude));
                foreach (var evaluatedPath in evaluatedBinaryPaths.Where(path => !string.IsNullOrWhiteSpace(path)))
                {
                    try
                    {
                        binaryPaths.Add(Path.GetFullPath(evaluatedPath.Trim().Replace('\\', Path.DirectorySeparatorChar), projectDirectory));
                    }
                    catch (ArgumentException)
                    {
                        // Skip malformed item paths without losing the remaining monitored inputs.
                    }
                }

                foreach (var glob in project.GetAllGlobs("Compile"))
                {
                    var roots = glob.IncludeGlobs.Select(spec => MSBuildGlob.Parse(projectDirectory, spec))
                        .Where(pattern => pattern.IsLegal)
                        .Select(pattern => Path.TrimEndingDirectorySeparator(pattern.FixedDirectoryPart))
                        .Distinct(StringComparer.OrdinalIgnoreCase);
                    compileGlobs.AddRange(roots.Select(root => new EvaluatedCompileGlob(root, glob.MsBuildGlob)));
                }

                collection.UnloadProject(project);
            }
            catch (Exception exception) when (exception is InvalidProjectFileException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
            {
                // Roslyn already reported its load state. The cache keeps its lexical monitoring as a fallback.
                logger.LogDebug(exception, "Could not read evaluated build inputs for {ProjectPath}", path);
            }
        }

        return new EvaluatedProjectInputs(imports, binaryPaths, compileGlobs.ToArray());
    }

    private static void ReadUnresolvedImports(
        ProjectRootElement file,
        MSBuildProject project,
        IReadOnlySet<ProjectImportElement> resolvedImports,
        HashSet<string> paths)
    {
        var directory = Path.GetDirectoryName(file.FullPath)!;
        foreach (var import in file.Imports)
        {
            if (resolvedImports.Contains(import) || !string.IsNullOrEmpty(import.Sdk))
            {
                continue;
            }

            // Only substitute simple properties in an import that MSBuild did not evaluate.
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
            foreach (var value in expanded.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var path = SolutionWorkspaceCache.ResolveLiteralPath(value, directory);
                if (path is not null)
                {
                    paths.Add(path);
                }
            }
        }
    }
}
