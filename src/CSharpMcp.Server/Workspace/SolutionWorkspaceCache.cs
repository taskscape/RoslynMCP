using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.Extensions.Logging;

namespace CSharpMcp.Workspace;

/// <summary>
/// Caches loaded MSBuild workspaces and invalidates them when relevant repository files change.
/// </summary>
internal sealed class SolutionWorkspaceCache : IDisposable
{
    private readonly ConcurrentDictionary<string, Lazy<WorkspaceEntry>> entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger<SolutionWorkspaceCache> logger;
    private readonly SolutionTrustStore trustStore;
    private bool disposed;

    /// <summary>
    /// Initializes a workspace cache.
    /// </summary>
    public SolutionWorkspaceCache(ILogger<SolutionWorkspaceCache> logger, SolutionTrustStore trustStore)
    {
        this.logger = logger;
        this.trustStore = trustStore;
    }

    /// <summary>
    /// Gets a current immutable solution snapshot for a solution, solution filter, or project path.
    /// </summary>
    public async Task<WorkspaceSnapshot> GetSnapshotAsync(string inputPath, CancellationToken cancellationToken)
    {
        return await GetSnapshotAsync(inputPath, WorkspaceLoadOptions.Default, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets a current immutable solution snapshot for one explicit MSBuild evaluation.
    /// </summary>
    public async Task<WorkspaceSnapshot> GetSnapshotAsync(
        string inputPath,
        WorkspaceLoadOptions loadOptions,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        trustStore.EnsureTrusted(inputPath);

        var fullPath = ValidatePath(inputPath);
        var normalizedOptions = loadOptions.Normalize();
        var cacheKey = $"{fullPath}|{normalizedOptions.Configuration}|{normalizedOptions.TargetFramework}";
        var lazyEntry = entries.GetOrAdd(cacheKey, _ => new Lazy<WorkspaceEntry>(() => new WorkspaceEntry(fullPath, normalizedOptions, logger)));
        WorkspaceEntry entry;
        try
        {
            entry = lazyEntry.Value;
        }
        catch (Exception exception)
        {
            entries.TryRemove(new KeyValuePair<string, Lazy<WorkspaceEntry>>(cacheKey, lazyEntry));
            logger.LogError(exception, "Could not initialize workspace monitoring for {WorkspacePath}; the next request can retry", fullPath);
            throw;
        }

        var (snapshot, _) = await entry.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        return snapshot;
    }

    /// <summary>
    /// Gets operational metadata for a loaded cache entry without exposing environment variables or command lines.
    /// </summary>
    public async Task<WorkspaceCacheHealth> GetHealthAsync(string inputPath, CancellationToken cancellationToken)
    {
        return await GetHealthAsync(inputPath, WorkspaceLoadOptions.Default, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets operational metadata for one explicit MSBuild evaluation.
    /// </summary>
    public async Task<WorkspaceCacheHealth> GetHealthAsync(
        string inputPath,
        WorkspaceLoadOptions loadOptions,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        trustStore.EnsureTrusted(inputPath);

        var fullPath = ValidatePath(inputPath);
        var normalizedOptions = loadOptions.Normalize();
        var cacheKey = $"{fullPath}|{normalizedOptions.Configuration}|{normalizedOptions.TargetFramework}";
        var lazyEntry = entries.GetOrAdd(cacheKey, _ => new Lazy<WorkspaceEntry>(() => new WorkspaceEntry(fullPath, normalizedOptions, logger)));
        WorkspaceEntry entry;
        try
        {
            entry = lazyEntry.Value;
        }
        catch (Exception exception)
        {
            entries.TryRemove(new KeyValuePair<string, Lazy<WorkspaceEntry>>(cacheKey, lazyEntry));
            logger.LogError(exception, "Could not initialize workspace monitoring for {WorkspacePath}; the next request can retry", fullPath);
            throw;
        }
        var (snapshot, reloadedForThisCheck) = await entry.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        return entry.GetHealth(snapshot, entries.Count, reloadedForThisCheck);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        foreach (var entry in entries.Values)
        {
            if (entry.IsValueCreated)
            {
                entry.Value.Dispose();
            }
        }

        entries.Clear();
    }

    /// <summary>
    /// Validates and normalizes the caller-supplied workspace path.
    /// </summary>
    private static string ValidatePath(string inputPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);

        var fullPath = Path.GetFullPath(inputPath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("The requested solution or project does not exist.", fullPath);
        }

        var extension = Path.GetExtension(fullPath);
        if (!IsSupportedWorkspaceExtension(extension))
        {
            throw new ArgumentException("The path must identify a .sln, .slnx, .slnf, or .csproj file.", nameof(inputPath));
        }

        return fullPath;
    }

    internal static bool IsSupportedWorkspaceExtension(string extension)
    {
        return extension.ToLowerInvariant() is ".sln" or ".slnx" or ".slnf" or ".csproj";
    }

    /// <summary>
    /// Owns one load gate, workspace, change watcher, and immutable solution snapshot.
    /// </summary>
    private sealed class WorkspaceEntry : IDisposable
    {
        private static readonly HashSet<string> WatchedExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".cs", ".csproj", ".props", ".targets", ".sln", ".slnx", ".slnf", ".json", ".config", ".editorconfig", ".globalconfig", ".rsp"
        };

        private static readonly string[] AncestorInputs =
        [
            "Directory.Build.props", "Directory.Build.targets", "Directory.Build.rsp", "Directory.Packages.props",
            "global.json", "NuGet.Config", "NuGet.config", "nuget.config", ".editorconfig", ".globalconfig"
        ];

        private readonly string inputPath;
        private readonly string rootPath;
        private readonly WorkspaceLoadOptions loadOptions;
        private readonly ILogger logger;
        private readonly SemaphoreSlim loadGate = new(1, 1);
        private readonly Dictionary<string, FileSystemWatcher> watchers = new(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, InputFileStamp> inputStamps = new(StringComparer.OrdinalIgnoreCase);
        private MSBuildWorkspace? workspace;
        private WorkspaceSnapshot? snapshot;
        private int invalidated = 1;
        private volatile bool monitoringFailed;
        private long reloadCount;
        private TimeSpan lastLoadDuration;
        private DateTimeOffset? lastInvalidatedAt;
        private string? lastInvalidationReason;
        private string? lastInvalidatedPath;
        private bool disposed;

        public WorkspaceEntry(string inputPath, WorkspaceLoadOptions loadOptions, ILogger logger)
        {
            this.inputPath = inputPath;
            this.loadOptions = loadOptions;
            this.logger = logger;

            rootPath = Path.GetDirectoryName(inputPath)
                ?? throw new InvalidOperationException("The workspace path has no parent directory.");

            watchers.Add(rootPath, CreateWatcher(rootPath));
        }

        private FileSystemWatcher CreateWatcher(string directory)
        {
            var watcher = new FileSystemWatcher(directory)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                EnableRaisingEvents = false
            };
            watcher.Changed += OnFileChanged;
            watcher.Created += OnFileChanged;
            watcher.Deleted += OnFileChanged;
            watcher.Renamed += OnFileRenamed;
            watcher.Error += OnWatcherError;
            try
            {
                watcher.EnableRaisingEvents = true;
            }
            catch
            {
                watcher.Dispose();
                throw;
            }

            return watcher;
        }

        public bool IsInvalidated => monitoringFailed || Interlocked.CompareExchange(ref invalidated, 0, 0) != 0;

        public async Task<(WorkspaceSnapshot Snapshot, bool Reloaded)> GetSnapshotAsync(CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(disposed, this);

            await loadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (snapshot is not null && !IsInvalidated)
                {
                    foreach (var (path, stamp) in inputStamps)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (InputFileStamp.Read(path) != stamp)
                        {
                            Invalidate("InputChanged", path);
                            break;
                        }
                    }

                    if (!IsInvalidated)
                    {
                        return (snapshot, false);
                    }
                }

                // Clear before loading so changes arriving during evaluation remain pending.
                Interlocked.Exchange(ref invalidated, 0);
                workspace?.Dispose();
                var loadDiagnostics = new List<string>();
                var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Configuration"] = loadOptions.Configuration
                };
                if (loadOptions.TargetFramework is not null)
                {
                    properties["TargetFramework"] = loadOptions.TargetFramework;
                }

                workspace = MSBuildWorkspace.Create(properties);
                workspace.RegisterWorkspaceFailedHandler(args =>
                {
                    lock (loadDiagnostics)
                    {
                        loadDiagnostics.Add($"{args.Diagnostic.Kind}: {args.Diagnostic.Message}");
                        logger.LogWarning("Workspace {WorkspacePath}: {DiagnosticKind}: {DiagnosticMessage}",
                            inputPath, args.Diagnostic.Kind, args.Diagnostic.Message);
                    }
                });

                logger.LogInformation("Loading Roslyn workspace from {WorkspacePath}", inputPath);
                var loadStartedAt = DateTime.UtcNow;
                var stopwatch = Stopwatch.StartNew();
                var solution = Path.GetExtension(inputPath).Equals(".csproj", StringComparison.OrdinalIgnoreCase)
                    ? (await workspace.OpenProjectAsync(inputPath, cancellationToken: cancellationToken).ConfigureAwait(false)).Solution
                    : await workspace.OpenSolutionAsync(inputPath, cancellationToken: cancellationToken).ConfigureAwait(false);
                UpdateInputMonitoring(solution, loadStartedAt);
                stopwatch.Stop();

                string[] diagnostics;
                lock (loadDiagnostics)
                {
                    diagnostics = loadDiagnostics.ToArray();
                }

                snapshot = new WorkspaceSnapshot(
                    solution,
                    diagnostics,
                    DateTimeOffset.UtcNow,
                    loadOptions.Configuration,
                    loadOptions.TargetFramework);
                lastLoadDuration = stopwatch.Elapsed;
                Interlocked.Increment(ref reloadCount);
                logger.LogInformation("Loaded workspace {WorkspacePath} in {ElapsedMilliseconds} ms with {DiagnosticCount} diagnostics",
                    inputPath, stopwatch.Elapsed.TotalMilliseconds, diagnostics.Length);

                return (snapshot, true);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Interlocked.Exchange(ref invalidated, 1);
                logger.LogInformation("Workspace load cancelled for {WorkspacePath}; the next request can retry", inputPath);
                throw;
            }
            catch (Exception exception)
            {
                Interlocked.Exchange(ref invalidated, 1);
                logger.LogError(exception, "Workspace load failed for {WorkspacePath}; the next request can retry", inputPath);
                throw;
            }
            finally
            {
                loadGate.Release();
            }
        }

        /// <summary>
        /// Creates a point-in-time, credential-safe view of this cache entry.
        /// </summary>
        public WorkspaceCacheHealth GetHealth(WorkspaceSnapshot currentSnapshot, int cacheEntryCount, bool reloadedForThisCheck)
        {
            return new WorkspaceCacheHealth(
                inputPath,
                Path.GetDirectoryName(inputPath)!,
                IsInvalidated,
                reloadedForThisCheck,
                lastInvalidationReason,
                lastInvalidatedPath,
                lastInvalidatedAt,
                lastLoadDuration,
                Interlocked.Read(ref reloadCount),
                cacheEntryCount,
                currentSnapshot);
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            foreach (var watcher in watchers.Values)
            {
                watcher.Dispose();
            }

            workspace?.Dispose();
            loadGate.Dispose();
        }

        private void UpdateInputMonitoring(Solution solution, DateTime loadStartedAt)
        {
            var projects = solution.Projects.ToArray();
            var projectPaths = projects.Select(project => project.FilePath).OfType<string>().ToArray();
            var projectDirectories = projectPaths.Select(path => Path.GetDirectoryName(path)!)
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(directory => directory.Length);
            var watchedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { rootPath };
            foreach (var directory in projectDirectories)
            {
                if (!watchedDirectories.Any(root => IsWithinDirectory(directory, root)))
                {
                    watchedDirectories.Add(directory);
                }
            }

            foreach (var directory in watchedDirectories.Where(directory => !watchers.ContainsKey(directory)))
            {
                try
                {
                    watchers.Add(directory, CreateWatcher(directory));
                }
                catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException)
                {
                    monitoringFailed = true;
                    logger.LogWarning(exception, "Could not monitor project directory {Directory} for {WorkspacePath}; cache will reload", directory, inputPath);
                }
            }

            foreach (var directory in watchers.Keys.Except(watchedDirectories, StringComparer.OrdinalIgnoreCase).ToArray())
            {
                watchers.Remove(directory, out var watcher);
                watcher!.Dispose();
            }

            var inputPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var buildFiles = new HashSet<string>(projectPaths, StringComparer.OrdinalIgnoreCase);
            foreach (var directory in projectDirectories.Prepend(rootPath))
            {
                for (var ancestor = directory; ancestor is not null; ancestor = Path.GetDirectoryName(ancestor))
                {
                    foreach (var fileName in AncestorInputs)
                    {
                        var path = Path.Combine(ancestor, fileName);
                        inputPaths.Add(path);
                        if (fileName.EndsWith(".props", StringComparison.OrdinalIgnoreCase) ||
                            fileName.EndsWith(".targets", StringComparison.OrdinalIgnoreCase))
                        {
                            buildFiles.Add(path);
                        }
                    }
                }
            }

            AddImportedBuildFiles(buildFiles, inputPaths);
            AddFilteredSolutionPath(inputPaths);
            foreach (var project in projects)
            {
                foreach (var document in project.Documents)
                {
                    if (document.FilePath is { } path && !watchedDirectories.Any(directory => IsWithinDirectory(path, directory)))
                    {
                        inputPaths.Add(path);
                    }
                }

                foreach (var document in project.AdditionalDocuments.Concat<TextDocument>(project.AnalyzerConfigDocuments))
                {
                    if (document.FilePath is { } path)
                    {
                        inputPaths.Add(path);
                    }
                }
            }

            // The original watcher is already active throughout evaluation. Fingerprint inputs it cannot see.
            inputStamps = inputPaths
                .Where(path => !IsWithinDirectory(path, rootPath) || !IsRelevantPath(rootPath, path, includeUnknown: false))
                .ToDictionary(path => path, InputFileStamp.Read, StringComparer.OrdinalIgnoreCase);
            foreach (var (path, stamp) in inputStamps)
            {
                if ((stamp.LastWriteUtc > loadStartedAt || stamp.CreationUtc > loadStartedAt) && !IsIgnoredBuildPath(path))
                {
                    Invalidate("InputChanged", path);
                    break;
                }
            }
        }

        private static void AddImportedBuildFiles(HashSet<string> buildFiles, HashSet<string> inputPaths)
        {
            var pending = new Stack<string>(buildFiles);
            while (pending.TryPop(out var buildFile))
            {
                inputPaths.Add(buildFile);
                if (!File.Exists(buildFile))
                {
                    continue;
                }

                try
                {
                    var directory = Path.GetDirectoryName(buildFile)!;
                    var imports = XDocument.Load(buildFile).Descendants()
                        .Where(element => element.Name.LocalName == "Import")
                        .Select(element => (string?)element.Attribute("Project"))
                        .OfType<string>();
                    foreach (var import in imports)
                    {
                        var path = import.Replace("$(MSBuildThisFileDirectory)", directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                        if (string.IsNullOrWhiteSpace(path) || path.Contains("$(", StringComparison.Ordinal) ||
                            path.Contains('%') || path.Contains('@') || path.Contains('*') || path.Contains('?'))
                        {
                            continue;
                        }

                        path = Path.GetFullPath(path.Replace('\\', Path.DirectorySeparatorChar), directory);
                        if (buildFiles.Add(path))
                        {
                            pending.Push(path);
                        }
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or XmlException or ArgumentException)
                {
                    // MSBuild reports evaluation errors. Preserve monitoring for the paths already discovered.
                }
            }
        }

        private void AddFilteredSolutionPath(HashSet<string> inputPaths)
        {
            if (!Path.GetExtension(inputPath).Equals(".slnf", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(inputPath));
                if (document.RootElement.TryGetProperty("solution", out var solution) &&
                    solution.TryGetProperty("path", out var property) &&
                    property.GetString() is { } path)
                {
                    inputPaths.Add(Path.GetFullPath(path.Replace('\\', Path.DirectorySeparatorChar), rootPath));
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
            {
                // MSBuild is authoritative for filter validity.
            }
        }

        private void OnWatcherError(object sender, ErrorEventArgs args)
        {
            Invalidate("WatcherError", null);
            logger.LogError(args.GetException(), "Workspace watcher failed for {WorkspacePath}; cache will reload", inputPath);
            // After overflow the watcher continues; other errors may stop event delivery.
            // Never reuse a snapshot indefinitely after monitoring has failed.
            monitoringFailed = true;
        }

        private void OnFileRenamed(object sender, RenamedEventArgs args)
        {
            var directory = ((FileSystemWatcher)sender).Path;
            if (IsRelevantPath(directory, args.OldFullPath, includeUnknown: true))
            {
                Invalidate(WatcherChangeTypes.Renamed.ToString(), args.OldFullPath);
            }

            OnFileChanged(sender, args);
        }

        private static bool IsRelevantPath(string directory, string path, bool includeUnknown)
        {
            // Restore metadata changes references and must be observed even under obj.
            var fileName = Path.GetFileName(path);
            if (fileName.Equals("project.assets.json", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".nuget.g.props", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".nuget.g.targets", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (IsIgnoredBuildPath(Path.GetRelativePath(directory, path)))
            {
                return false;
            }

            var extension = Path.GetExtension(path);
            // Directory moves/deletes must invalidate all contained documents too.
            return includeUnknown || extension.Length == 0 || WatchedExtensions.Contains(extension) || Directory.Exists(path);
        }

        private void OnFileChanged(object sender, FileSystemEventArgs args)
        {
            var directory = ((FileSystemWatcher)sender).Path;
            if (IsRelevantPath(directory, args.FullPath, includeUnknown: args.ChangeType is WatcherChangeTypes.Deleted or WatcherChangeTypes.Renamed))
            {
                Invalidate(args.ChangeType.ToString(), args.FullPath);
            }
        }

        private void Invalidate(string reason, string? path)
        {
            lastInvalidationReason = reason;
            lastInvalidatedPath = path;
            lastInvalidatedAt = DateTimeOffset.UtcNow;
            Interlocked.Exchange(ref invalidated, 1);
        }

        private static bool IsWithinDirectory(string path, string directory)
        {
            var relative = Path.GetRelativePath(directory, path);
            return !Path.IsPathRooted(relative) && relative != ".." &&
                   !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
        }

        private static bool IsIgnoredBuildPath(string path)
        {
            return path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(segment => segment.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                                segment.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                                segment.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                                segment.Equals(".vs", StringComparison.OrdinalIgnoreCase));
        }

        private readonly record struct InputFileStamp(DateTime LastWriteUtc, DateTime CreationUtc, long Length)
        {
            public static InputFileStamp Read(string path)
            {
                var file = new FileInfo(path);
                return file.Exists ? new InputFileStamp(file.LastWriteTimeUtc, file.CreationTimeUtc, file.Length) : default;
            }
        }
    }
}

/// <summary>
/// Represents one immutable loaded solution and its load-time diagnostics.
/// </summary>
internal sealed record WorkspaceSnapshot(
    Solution Solution,
    IReadOnlyList<string> LoadDiagnostics,
    DateTimeOffset LoadedAt,
    string Configuration,
    string? TargetFramework);

/// <summary>
/// Selects one deterministic MSBuild configuration and optional target-framework evaluation.
/// </summary>
internal sealed record WorkspaceLoadOptions(string Configuration, string? TargetFramework)
{
    public static WorkspaceLoadOptions Default { get; } = new("Debug", null);

    /// <summary>
    /// Normalizes properties before they form part of the workspace cache identity.
    /// </summary>
    public WorkspaceLoadOptions Normalize()
    {
        var configuration = string.IsNullOrWhiteSpace(Configuration) ? "Debug" : Configuration.Trim();
        var targetFramework = string.IsNullOrWhiteSpace(TargetFramework) ? null : TargetFramework.Trim();
        return new WorkspaceLoadOptions(configuration, targetFramework);
    }
}

/// <summary>
/// Reports credential-safe operational state for one cached workspace.
/// </summary>
internal sealed record WorkspaceCacheHealth(
    string InputPath,
    string RootPath,
    bool IsInvalidated,
    bool ReloadedForThisCheck,
    string? LastInvalidationReason,
    string? LastInvalidatedPath,
    DateTimeOffset? LastInvalidatedAt,
    TimeSpan LastLoadDuration,
    long ReloadCount,
    int CacheEntryCount,
    WorkspaceSnapshot Snapshot);
