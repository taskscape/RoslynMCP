using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace CSharpMcp.Workspace;

/// <summary>
/// Loads each snapshot's managed analyzers without holding their original files open.
/// </summary>
internal sealed class ReloadableAnalyzerAssemblyLoader : IAnalyzerAssemblyLoader, IDisposable
{
    private readonly ConcurrentDictionary<string, byte> dependencyPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, InputFileStamp> dependencyStamps = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Lazy<AnalyzerLoadContext>> contexts = new(StringComparer.OrdinalIgnoreCase);

    public Solution AttachTo(Solution solution)
    {
        foreach (var reference in solution.AnalyzerReferences.Concat(solution.Projects.SelectMany(project => project.AnalyzerReferences))
                     .OfType<AnalyzerFileReference>())
        {
            AddDependencyLocation(reference.FullPath);
        }

        AnalyzerReference ReplaceReference(AnalyzerReference reference) =>
            reference is AnalyzerFileReference fileReference
                ? new AnalyzerFileReference(fileReference.FullPath, this)
                : reference;

        solution = solution.WithAnalyzerReferences(solution.AnalyzerReferences.Select(ReplaceReference));
        foreach (var project in solution.Projects)
        {
            if (project.AnalyzerReferences.Count > 0)
            {
                solution = solution.WithProjectAnalyzerReferences(project.Id, project.AnalyzerReferences.Select(ReplaceReference));
            }
        }

        return solution;
    }

    public void AddDependencyLocation(string fullPath) => dependencyPaths.TryAdd(fullPath, 0);

    public Assembly LoadFromPath(string fullPath)
    {
        var directory = Path.GetDirectoryName(fullPath)!;
        var context = contexts.GetOrAdd(directory, path => new Lazy<AnalyzerLoadContext>(() => new AnalyzerLoadContext(path, dependencyPaths, dependencyStamps)));
        return context.Value.LoadFile(fullPath);
    }

    public string? FindChangedDependency(CancellationToken cancellationToken)
    {
        foreach (var (path, stamp) in dependencyStamps)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (InputFileStamp.Read(path) != stamp)
            {
                return path;
            }
        }

        return null;
    }

    public void Dispose()
    {
        foreach (var context in contexts.Values)
        {
            if (context.IsValueCreated)
            {
                context.Value.Unload();
            }
        }

        contexts.Clear();
    }

    private sealed class AnalyzerLoadContext(
        string directory,
        ConcurrentDictionary<string, byte> dependencyPaths,
        ConcurrentDictionary<string, InputFileStamp> dependencyStamps) : AssemblyLoadContext(isCollectible: true)
    {
        private readonly object syncRoot = new();

        public Assembly LoadFile(string path)
        {
            // Multiple projects may share a reference. Avoid loading the same assembly twice in this context.
            lock (syncRoot)
            {
                var name = AssemblyName.GetAssemblyName(path);
                var loaded = Assemblies.FirstOrDefault(assembly => assembly.FullName == name.FullName);
                if (loaded is not null)
                {
                    return loaded;
                }

                using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                return LoadFromStream(stream);
            }
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            // Share host assemblies across analyzer contexts as Roslyn's compiler resolver does.
            try
            {
                return Default.LoadFromAssemblyName(assemblyName);
            }
            catch (Exception exception) when (exception is FileNotFoundException or FileLoadException or BadImageFormatException)
            {
                // Continue with the analyzer's own dependencies when the host cannot bind the reference.
            }

            var name = assemblyName.Name;
            if (name is null)
            {
                return null;
            }

            var culture = assemblyName.CultureName;
            var dependencyDirectory = string.IsNullOrEmpty(culture) ? directory : Path.Combine(directory, culture);
            var localPath = Path.Combine(dependencyDirectory, name + ".dll");
            dependencyStamps.GetOrAdd(localPath, InputFileStamp.Read);
            if (ReadMatchingName(localPath, assemblyName) is not null)
            {
                return LoadFile(localPath);
            }

            var registered = dependencyPaths.Keys
                .Where(path => Path.GetFileNameWithoutExtension(path).Equals(name, StringComparison.OrdinalIgnoreCase))
                .Select(path => (Path: path, Name: ReadMatchingName(path, assemblyName)))
                .Where(candidate => candidate.Name is not null)
                .OrderByDescending(candidate => candidate.Name!.Version == assemblyName.Version)
                .ThenByDescending(candidate => candidate.Name!.Version)
                .ThenBy(candidate => candidate.Path, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();

            return registered.Name is null ? null : LoadFile(registered.Path);
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            var fileName = unmanagedDllName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? unmanagedDllName
                : unmanagedDllName + ".dll";
            var path = Path.Combine(directory, fileName);
            return dependencyPaths.ContainsKey(path) ? LoadUnmanagedDllFromPath(path) : IntPtr.Zero;
        }

        private static AssemblyName? ReadMatchingName(string path, AssemblyName requested)
        {
            if (!File.Exists(path))
            {
                return null;
            }

            try
            {
                var actual = AssemblyName.GetAssemblyName(path);
                return AssemblyName.ReferenceMatchesDefinition(requested, actual) &&
                       (requested.Version is null || actual.Version >= requested.Version) &&
                       (actual.CultureName ?? "") == (requested.CultureName ?? "") &&
                       (actual.GetPublicKeyToken() ?? []).AsSpan().SequenceEqual(requested.GetPublicKeyToken() ?? [])
                    ? actual
                    : null;
            }
            catch (Exception exception) when (exception is IOException or BadImageFormatException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }
}
