using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.SolutionPersistence.Model;
using Microsoft.VisualStudio.SolutionPersistence.Serializer;

namespace CSharpMcp.Workspace;

/// <summary>
/// Caches loaded MSBuild workspaces and invalidates them when relevant repository files change.
/// </summary>
internal sealed class SolutionWorkspaceCache : IDisposable
{
    internal const int DefaultCapacity = 8;
    private readonly object syncRoot = new();
    private readonly Dictionary<string, WorkspaceEntry> entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly AsyncLocal<WorkspaceRequest?> currentRequest = new();
    private readonly ILogger<SolutionWorkspaceCache> logger;
    private readonly SolutionTrustStore trustStore;
    private readonly int capacity;
    private readonly Func<string, FileSystemWatcher> watcherFactory;
    private long accessSequence;
    private bool disposed;

    /// <summary>
    /// Initializes a workspace cache.
    /// </summary>
    public SolutionWorkspaceCache(ILogger<SolutionWorkspaceCache> logger, SolutionTrustStore trustStore)
        : this(logger, trustStore, DefaultCapacity)
    {
    }

    internal SolutionWorkspaceCache(
        ILogger<SolutionWorkspaceCache> logger,
        SolutionTrustStore trustStore,
        int capacity,
        Func<string, FileSystemWatcher>? watcherFactory = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        this.logger = logger;
        this.trustStore = trustStore;
        this.capacity = capacity;
        this.watcherFactory = watcherFactory ?? (directory => new FileSystemWatcher(directory));
    }

    /// <summary>
    /// Pins workspaces used by this request until analysis and result serialization finish.
    /// </summary>
    internal IDisposable BeginRequest()
    {
        var request = new WorkspaceRequest(this, currentRequest.Value);
        currentRequest.Value = request;
        return request;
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
    /// Callers that analyze the snapshot concurrently with other cache users must keep a request scope open.
    /// </summary>
    public async Task<WorkspaceSnapshot> GetSnapshotAsync(
        string inputPath,
        WorkspaceLoadOptions loadOptions,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entry = AcquireEntry(inputPath, loadOptions);
        try
        {
            var result = await entry.ReadAsync(currentRequest.Value, cancellationToken).ConfigureAwait(false);
            return result.Snapshot;
        }
        finally
        {
            ReleaseEntry(entry);
        }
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
        cancellationToken.ThrowIfCancellationRequested();
        var entry = AcquireEntry(inputPath, loadOptions);
        try
        {
            var result = await entry.ReadAsync(currentRequest.Value, cancellationToken).ConfigureAwait(false);
            lock (syncRoot)
            {
                return new WorkspaceCacheHealth(
                    entry.InputPath,
                    entry.RootPath,
                    result.Invalidation.IsInvalidated,
                    result.Reloaded,
                    result.Invalidation.Reason,
                    result.Invalidation.Path,
                    result.Invalidation.At,
                    result.LoadDuration,
                    result.ReloadCount,
                    entries.Count,
                    result.Snapshot);
            }
        }
        finally
        {
            ReleaseEntry(entry);
        }
    }

    private WorkspaceEntry AcquireEntry(string inputPath, WorkspaceLoadOptions loadOptions)
    {
        trustStore.EnsureTrusted(inputPath);
        var fullPath = ValidatePath(inputPath);
        var normalizedOptions = loadOptions.Normalize();
        var cacheKey = $"{fullPath}|{normalizedOptions.Configuration}|{normalizedOptions.TargetFramework}";
        lock (syncRoot)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!entries.TryGetValue(cacheKey, out var entry))
            {
                entry = new WorkspaceEntry(fullPath, normalizedOptions, logger, watcherFactory);
                entries.Add(cacheKey, entry);
            }

            entry.LastAccess = ++accessSequence;
            entry.ActiveUsers++;
            TrimEntries();
            return entry;
        }
    }

    private void ReleaseEntry(WorkspaceEntry entry)
    {
        lock (syncRoot)
        {
            entry.ActiveUsers--;
            TrimEntries();
        }
    }

    private void TrimEntries()
    {
        var limit = disposed ? 0 : capacity;
        while (entries.Count > limit)
        {
            var idle = entries.Where(pair => pair.Value.ActiveUsers == 0).OrderBy(pair => pair.Value.LastAccess).FirstOrDefault();
            if (idle.Value is null)
            {
                // Allow temporary growth when all entries are pinned by outstanding requests.
                return;
            }

            entries.Remove(idle.Key);
            idle.Value.Dispose();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (syncRoot)
        {
            disposed = true;
            TrimEntries();
        }
    }

    private sealed class WorkspaceRequest(SolutionWorkspaceCache owner, WorkspaceRequest? parent) : IDisposable
    {
        private readonly Dictionary<WorkspaceEvaluation, WorkspaceEntry> pinnedEvaluations = [];
        private bool disposed;

        public void Pin(WorkspaceEntry entry, WorkspaceEvaluation evaluation)
        {
            lock (owner.syncRoot)
            {
                if (!disposed && pinnedEvaluations.TryAdd(evaluation, entry))
                {
                    entry.ActiveUsers++;
                    evaluation.Retain();
                }
            }
        }

        public void Dispose()
        {
            WorkspaceEvaluation[] evaluations;
            lock (owner.syncRoot)
            {
                if (disposed)
                {
                    return;
                }

                disposed = true;
                owner.currentRequest.Value = parent;
                foreach (var entry in pinnedEvaluations.Values)
                {
                    entry.ActiveUsers--;
                }

                evaluations = pinnedEvaluations.Keys.ToArray();
                pinnedEvaluations.Clear();
                owner.TrimEntries();
            }

            foreach (var evaluation in evaluations)
            {
                evaluation.Release();
            }
        }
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

    internal static string? ResolveLiteralPath(string? value, string directory)
    {
        var path = value?.Trim().Replace("$(MSBuildThisFileDirectory)", directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        return string.IsNullOrWhiteSpace(path) || path.Contains("$(", StringComparison.Ordinal) ||
               path.Contains('%') || path.Contains('@') || path.Contains('*') || path.Contains('?') || path.Contains(';')
            ? null
            : Path.GetFullPath(path.Replace('\\', Path.DirectorySeparatorChar), directory);
    }

    internal static bool IsWithinDirectory(string path, string directory)
    {
        var relative = Path.GetRelativePath(directory, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
               !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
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
        private static readonly TimeSpan IncompleteLoadRetryInterval = TimeSpan.FromSeconds(30);

        private readonly string inputPath;
        private readonly string rootPath;
        private readonly WorkspaceLoadOptions loadOptions;
        private readonly ILogger logger;
        private readonly Func<string, FileSystemWatcher> watcherFactory;
        private readonly SemaphoreSlim loadGate = new(1, 1);
        private readonly object invalidationGate = new();
        private readonly Dictionary<string, FileSystemWatcher> watchers = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<FileSystemWatcher> failedWatchers = [];
        private Dictionary<string, InputFileStamp> inputStamps = new(StringComparer.OrdinalIgnoreCase);
        private WatchInputs watchInputs = new(new HashSet<string>(StringComparer.OrdinalIgnoreCase), []);
        private WorkspaceEvaluation? workspace;
        private WorkspaceSnapshot? snapshot;
        private InvalidationState invalidation = new(true, null, null, null);
        private long reloadCount;
        private long incompleteLoadTimestamp;
        private TimeSpan lastLoadDuration;
        private bool collectingInputGlobs;
        private bool disposed;

        public WorkspaceEntry(
            string inputPath, WorkspaceLoadOptions loadOptions, ILogger logger, Func<string, FileSystemWatcher> watcherFactory)
        {
            this.inputPath = inputPath;
            this.loadOptions = loadOptions;
            this.logger = logger;
            this.watcherFactory = watcherFactory;

            rootPath = Path.GetDirectoryName(inputPath)
                ?? throw new InvalidOperationException("The workspace path has no parent directory.");
        }

        // These counters are accessed under the parent cache's lock.
        public int ActiveUsers { get; set; }
        public long LastAccess { get; set; }
        public string InputPath => inputPath;
        public string RootPath => rootPath;

        private FileSystemWatcher CreateWatcher(string directory)
        {
            var watcher = watcherFactory(directory);
            try
            {
                watcher.IncludeSubdirectories = true;
                watcher.NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size;
                watcher.Changed += OnFileChanged;
                watcher.Created += OnFileChanged;
                watcher.Deleted += OnFileChanged;
                watcher.Renamed += OnFileRenamed;
                watcher.Error += OnWatcherError;
                watcher.EnableRaisingEvents = true;
            }
            catch
            {
                watcher.Dispose();
                throw;
            }

            return watcher;
        }

        public async Task<WorkspaceRead> ReadAsync(WorkspaceRequest? request, CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(disposed, this);

            await loadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            WorkspaceEvaluation? loadedWorkspace = null;
            try
            {
                if (snapshot is not null && !Volatile.Read(ref invalidation).IsInvalidated)
                {
                    if (incompleteLoadTimestamp != 0 && Stopwatch.GetElapsedTime(incompleteLoadTimestamp) >= IncompleteLoadRetryInterval)
                    {
                        Invalidate("IncompleteLoadRetry", null);
                    }

                    foreach (var (path, stamp) in inputStamps)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (InputFileStamp.Read(path) != stamp)
                        {
                            Invalidate("InputChanged", path);
                            break;
                        }
                    }

                    if (!Volatile.Read(ref invalidation).IsInvalidated &&
                        workspace?.AnalyzerLoader.FindChangedDependency(cancellationToken) is { } changedDependency)
                    {
                        Invalidate("InputChanged", changedDependency);
                    }

                    var state = Volatile.Read(ref invalidation);
                    if (!state.IsInvalidated)
                    {
                        request?.Pin(this, workspace!);
                        return new WorkspaceRead(snapshot, false, lastLoadDuration, reloadCount, state);
                    }
                }

                ResetInvalidationAndRemoveFailedWatchers();
                var loadStartedAt = DateTime.UtcNow;
                var stopwatch = Stopwatch.StartNew();
                Volatile.Write(ref collectingInputGlobs, true);
                UpdateWatchers([], watchInputs.Globs, removeUnused: false);
                var declaredProjects = await ReadDeclaredProjectPathsAsync(cancellationToken).ConfigureAwait(false);
                var declaredProjectStamps = declaredProjects.ToDictionary(path => path, InputFileStamp.Read, StringComparer.OrdinalIgnoreCase);
                UpdateWatchers(declaredProjects, watchInputs.Globs, removeUnused: false);

                var loadDiagnostics = new List<string>();
                var loadFailed = false;
                var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Configuration"] = loadOptions.Configuration
                };
                if (loadOptions.TargetFramework is not null)
                {
                    properties["TargetFramework"] = loadOptions.TargetFramework;
                }

                loadedWorkspace = new WorkspaceEvaluation(MSBuildWorkspace.Create(properties));
                using var diagnosticRegistration = loadedWorkspace.Workspace.RegisterWorkspaceFailedHandler(args =>
                {
                    lock (loadDiagnostics)
                    {
                        loadDiagnostics.Add($"{args.Diagnostic.Kind}: {args.Diagnostic.Message}");
                        loadFailed |= args.Diagnostic.Kind == WorkspaceDiagnosticKind.Failure;
                        logger.LogWarning("Workspace {WorkspacePath}: {DiagnosticKind}: {DiagnosticMessage}",
                            inputPath, args.Diagnostic.Kind, args.Diagnostic.Message);
                    }
                });

                logger.LogInformation("Loading Roslyn workspace from {WorkspacePath}", inputPath);
                var progress = new WorkspaceLoadProgress();
                var solution = Path.GetExtension(inputPath).Equals(".csproj", StringComparison.OrdinalIgnoreCase)
                    ? (await loadedWorkspace.Workspace.OpenProjectAsync(inputPath, progress, cancellationToken).ConfigureAwait(false)).Solution
                    : await loadedWorkspace.Workspace.OpenSolutionAsync(inputPath, progress, cancellationToken).ConfigureAwait(false);
                var inputs = EvaluatedProjectImports.Read(loadedWorkspace.Workspace.Properties, progress.ResolvedProjects, logger, cancellationToken);
                solution = loadedWorkspace.AnalyzerLoader.AttachTo(solution);
                UpdateInputMonitoring(solution, declaredProjectStamps, inputs, loadStartedAt, cancellationToken);
                stopwatch.Stop();

                string[] diagnostics;
                lock (loadDiagnostics)
                {
                    diagnostics = loadDiagnostics.ToArray();
                    incompleteLoadTimestamp = loadFailed ? Stopwatch.GetTimestamp() : 0;
                }

                var previousWorkspace = workspace;
                workspace = loadedWorkspace;
                loadedWorkspace = null;
                snapshot = new WorkspaceSnapshot(
                    solution,
                    diagnostics,
                    DateTimeOffset.UtcNow,
                    loadOptions.Configuration,
                    loadOptions.TargetFramework,
                    inputs.Projects);
                lastLoadDuration = stopwatch.Elapsed;
                reloadCount++;
                previousWorkspace?.Release();
                logger.LogInformation("Loaded workspace {WorkspacePath} in {ElapsedMilliseconds} ms with {DiagnosticCount} diagnostics",
                    inputPath, stopwatch.Elapsed.TotalMilliseconds, diagnostics.Length);

                request?.Pin(this, workspace);
                return new WorkspaceRead(snapshot, true, lastLoadDuration, reloadCount, Volatile.Read(ref invalidation));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Invalidate("LoadCancelled", null);
                logger.LogInformation("Workspace load cancelled for {WorkspacePath}; the next request can retry", inputPath);
                throw;
            }
            catch (Exception exception)
            {
                Invalidate("LoadFailed", null);
                logger.LogError(exception, "Workspace load failed for {WorkspacePath}; the next request can retry", inputPath);
                throw;
            }
            finally
            {
                Volatile.Write(ref collectingInputGlobs, false);
                loadGate.Release();
                loadedWorkspace?.Release();
            }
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

            workspace?.Release();
            loadGate.Dispose();
        }

        private async Task<HashSet<string>> ReadDeclaredProjectPathsAsync(CancellationToken cancellationToken)
        {
            var projectPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var extension = Path.GetExtension(inputPath);
                if (extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    projectPaths.Add(inputPath);
                }
                else if (extension.Equals(".slnf", StringComparison.OrdinalIgnoreCase))
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(inputPath));
                    var (filter, filteredSolutionPath) = ReadSolutionFilter(document);
                    if (filteredSolutionPath is not null && filter.TryGetProperty("projects", out var projects))
                    {
                        var solutionDirectory = Path.GetDirectoryName(filteredSolutionPath)!;
                        foreach (var project in projects.EnumerateArray())
                        {
                            if (ResolveLiteralPath(project.GetString(), solutionDirectory) is { } path)
                            {
                                projectPaths.Add(path);
                            }
                        }
                    }
                }
                else if (SolutionSerializers.GetSerializerByMoniker(inputPath) is { } serializer)
                {
                    var model = await serializer.OpenAsync(inputPath, cancellationToken).ConfigureAwait(false);
                    foreach (var project in model.SolutionProjects)
                    {
                        if (ResolveLiteralPath(project.FilePath, rootPath) is { } path)
                        {
                            projectPaths.Add(path);
                        }
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SolutionException or
                                              XmlException or JsonException or ArgumentException or InvalidOperationException)
            {
                // Pre-discovery is for freshness tracking. MSBuild reports evaluation errors.
            }

            var pending = new Stack<string>(projectPaths);
            while (pending.TryPop(out var projectPath))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!File.Exists(projectPath))
                {
                    continue;
                }

                try
                {
                    var directory = Path.GetDirectoryName(projectPath)!;
                    foreach (var reference in XDocument.Load(projectPath).Descendants().Where(element => element.Name.LocalName == "ProjectReference"))
                    {
                        foreach (var item in ((string?)reference.Attribute("Include") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
                        {
                            if (ResolveLiteralPath(item, directory) is { } path && projectPaths.Add(path))
                            {
                                pending.Push(path);
                            }
                        }
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or XmlException or ArgumentException)
                {
                    // The surrounding directories and the project file still remain monitored.
                }
            }

            return projectPaths;
        }

        private IReadOnlySet<string> UpdateWatchers(
            IEnumerable<string> projectPaths, EvaluatedInputGlob[] globs, bool removeUnused)
        {
            var projectDirectories = projectPaths.Select(path => Path.GetDirectoryName(path)!)
                .Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists).OrderBy(directory => directory.Length);
            var projectWatchRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { rootPath };
            foreach (var directory in projectDirectories)
            {
                if (!projectWatchRoots.Any(root => IsWithinDirectory(directory, root)))
                {
                    projectWatchRoots.Add(directory);
                }
            }

            if (!removeUnused)
            {
                projectWatchRoots.UnionWith(watchInputs.ProjectDirectories);
            }

            var watchedDirectories = new HashSet<string>(projectWatchRoots, StringComparer.OrdinalIgnoreCase);
            foreach (var directory in globs.Select(glob => glob.Directory)
                         .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(directory => directory.Length))
            {
                var existing = directory;
                while (existing is not null && !Directory.Exists(existing))
                {
                    existing = Path.GetDirectoryName(existing);
                }

                if (existing is not null && !watchedDirectories.Any(root => IsWithinDirectory(existing, root)))
                {
                    watchedDirectories.Add(existing);
                }
            }

            Volatile.Write(ref watchInputs, new WatchInputs(projectWatchRoots, globs));
            foreach (var directory in watchedDirectories.Where(directory => !watchers.ContainsKey(directory)))
            {
                try
                {
                    var hadCoverage = watchers.Keys.Any(root => IsWithinDirectory(directory, root));
                    watchers.Add(directory, CreateWatcher(directory));
                    if (removeUnused && !hadCoverage)
                    {
                        // Validate inputs outside the pre-discovered graph with this watcher running.
                        Invalidate("NewExternalWatchRoot", directory);
                    }
                }
                catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException)
                {
                    Invalidate("WatcherStartFailed", directory);
                    logger.LogWarning(exception, "Could not monitor project directory {Directory} for {WorkspacePath}; cache will reload", directory, inputPath);
                }
            }

            if (removeUnused)
            {
                foreach (var directory in watchers.Keys.Except(watchedDirectories, StringComparer.OrdinalIgnoreCase).ToArray())
                {
                    watchers.Remove(directory, out var watcher);
                    watcher!.Dispose();
                }
            }

            return projectWatchRoots;
        }

        private void UpdateInputMonitoring(
            Solution solution,
            Dictionary<string, InputFileStamp> declaredProjectStamps,
            EvaluatedProjectInputs evaluatedInputs,
            DateTime loadStartedAt,
            CancellationToken cancellationToken)
        {
            var projects = solution.Projects.ToArray();
            var projectPaths = projects.Select(project => project.FilePath).OfType<string>()
                .Concat(declaredProjectStamps.Keys).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var watchedDirectories = UpdateWatchers(projectPaths, evaluatedInputs.Globs, removeUnused: true);
            var inputPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var buildFiles = new HashSet<string>(projectPaths, StringComparer.OrdinalIgnoreCase);
            var exactInputPaths = new HashSet<string>(projectPaths, StringComparer.OrdinalIgnoreCase);
            foreach (var directory in projectPaths.Select(Path.GetDirectoryName).OfType<string>().Prepend(rootPath).Distinct(StringComparer.OrdinalIgnoreCase))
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

            AddImportedBuildFiles(buildFiles, inputPaths, exactInputPaths, cancellationToken);
            inputPaths.UnionWith(evaluatedInputs.Imports);
            exactInputPaths.UnionWith(evaluatedInputs.ExactPaths);
            AddFilteredSolutionPath(inputPaths);
            foreach (var project in projects)
            {
                cancellationToken.ThrowIfCancellationRequested();
                exactInputPaths.UnionWith(project.MetadataReferences.OfType<PortableExecutableReference>()
                    .Select(reference => reference.FilePath).OfType<string>());
                exactInputPaths.UnionWith(project.AnalyzerReferences.Select(reference => reference.FullPath).OfType<string>());

                foreach (var document in project.Documents)
                {
                    if (document.FilePath is { } path && !watchedDirectories.Any(directory =>
                            IsWithinDirectory(path, directory) && IsRelevantPath(directory, path, includeUnknown: false)))
                    {
                        exactInputPaths.Add(path);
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

            exactInputPaths.UnionWith(solution.AnalyzerReferences.Select(reference => reference.FullPath).OfType<string>());
            exactInputPaths.UnionWith(inputPaths.Where(path => !IsWithinDirectory(path, rootPath) || !IsRelevantPath(rootPath, path, includeUnknown: false)));
            inputStamps = exactInputPaths.ToDictionary(path => path, InputFileStamp.Read, StringComparer.OrdinalIgnoreCase);
            foreach (var (path, stamp) in inputStamps)
            {
                if (declaredProjectStamps.TryGetValue(path, out var previousStamp) && previousStamp != stamp ||
                    (stamp.LastWriteUtc > loadStartedAt || stamp.CreationUtc > loadStartedAt) && !IsIgnoredBuildPath(path))
                {
                    Invalidate("InputChanged", path);
                    break;
                }
            }
        }

        private static void AddImportedBuildFiles(
            HashSet<string> buildFiles,
            HashSet<string> inputPaths,
            HashSet<string> exactInputPaths,
            CancellationToken cancellationToken)
        {
            var pending = new Stack<string>(buildFiles);
            while (pending.TryPop(out var buildFile))
            {
                cancellationToken.ThrowIfCancellationRequested();
                inputPaths.Add(buildFile);
                if (!File.Exists(buildFile))
                {
                    continue;
                }

                try
                {
                    var directory = Path.GetDirectoryName(buildFile)!;
                    var elements = XDocument.Load(buildFile).Descendants();
                    var imports = elements
                        .Where(element => element.Name.LocalName == "Import")
                        .Select(element => (string?)element.Attribute("Project"))
                        .OfType<string>();
                    foreach (var import in imports)
                    {
                        if (ResolveLiteralPath(import, directory) is { } path && buildFiles.Add(path))
                        {
                            pending.Push(path);
                        }
                    }

                    // MSBuild omits unresolved references. Track literal binary paths even while absent.
                    foreach (var item in elements.Select(element => element.Name.LocalName switch
                    {
                        "HintPath" when element.Parent?.Name.LocalName == "Reference" => element.Value,
                        "Analyzer" => (string?)element.Attribute("Include"),
                        _ => null
                    }).OfType<string>().SelectMany(value => value.Split(';', StringSplitOptions.RemoveEmptyEntries)))
                    {
                        if (ResolveLiteralPath(item, directory) is { } path)
                        {
                            exactInputPaths.Add(path);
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
                var (_, path) = ReadSolutionFilter(document);
                if (path is not null)
                {
                    inputPaths.Add(path);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
            {
                // MSBuild is authoritative for filter validity.
            }
        }

        private (JsonElement Filter, string? SolutionPath) ReadSolutionFilter(JsonDocument document)
        {
            return document.RootElement.TryGetProperty("solution", out var filter) &&
                   filter.TryGetProperty("path", out var property)
                ? (filter, ResolveLiteralPath(property.GetString(), rootPath))
                : default;
        }

        private void ResetInvalidationAndRemoveFailedWatchers()
        {
            FileSystemWatcher[] failed;
            lock (invalidationGate)
            {
                // Changes reported after the start of this evaluation must remain pending.
                Volatile.Write(ref invalidation, invalidation with { IsInvalidated = false });
                failed = failedWatchers.ToArray();
                failedWatchers.Clear();
            }

            foreach (var watcher in failed)
            {
                if (watchers.TryGetValue(watcher.Path, out var current) && ReferenceEquals(current, watcher))
                {
                    watchers.Remove(watcher.Path);
                    watcher.Dispose();
                }
            }
        }

        private void OnWatcherError(object sender, ErrorEventArgs args)
        {
            var watcher = (FileSystemWatcher)sender;
            Invalidate("WatcherError", watcher.Path, watcher);
            logger.LogError(args.GetException(), "Workspace watcher failed for {WorkspacePath}; cache will reload", inputPath);
        }

        private void OnFileRenamed(object sender, RenamedEventArgs args)
        {
            var directory = ((FileSystemWatcher)sender).Path;
            if (IsRelevantChange(directory, args.OldFullPath, WatcherChangeTypes.Renamed))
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
            if (IsRelevantChange(directory, args.FullPath, args.ChangeType))
            {
                Invalidate(args.ChangeType.ToString(), args.FullPath);
            }
        }

        private bool IsRelevantChange(string directory, string path, WatcherChangeTypes changeType)
        {
            // Directory timestamp changes also occur when a build creates its ignored output folders.
            // Recursive watchers report individual file changes and structural directory changes.
            if (changeType == WatcherChangeTypes.Changed && Directory.Exists(path))
            {
                return false;
            }

            var inputs = Volatile.Read(ref watchInputs);
            if (inputs.ProjectDirectories.Contains(directory) &&
                IsRelevantPath(directory, path, includeUnknown: changeType is WatcherChangeTypes.Deleted or WatcherChangeTypes.Renamed))
            {
                return true;
            }

            // Until MSBuild supplies the new patterns, a matching file may arrive under any active watcher.
            if (changeType != WatcherChangeTypes.Changed && Volatile.Read(ref collectingInputGlobs) &&
                !IsIgnoredBuildPath(Path.GetRelativePath(directory, path)))
            {
                return true;
            }

            // Only project watchers use the general extension list. An extra watcher can cover the
            // nearest existing ancestor of a missing glob root and must ignore unrelated siblings.
            foreach (var glob in inputs.Globs)
            {
                var insideGlob = IsWithinDirectory(path, glob.Directory);
                if (insideGlob && glob.Pattern.IsMatch(path))
                {
                    return true;
                }

                if (changeType != WatcherChangeTypes.Changed &&
                    (IsWithinDirectory(glob.Directory, path) ||
                     insideGlob && !IsIgnoredBuildPath(Path.GetRelativePath(glob.Directory, path)) &&
                     (changeType != WatcherChangeTypes.Created || Directory.Exists(path))))
                {
                    return true;
                }
            }

            return false;
        }

        private void Invalidate(string reason, string? path, FileSystemWatcher? failedWatcher = null)
        {
            lock (invalidationGate)
            {
                if (failedWatcher is not null)
                {
                    failedWatchers.Add(failedWatcher);
                }

                Volatile.Write(ref invalidation, new InvalidationState(true, reason, path, DateTimeOffset.UtcNow));
            }
        }

        private static bool IsIgnoredBuildPath(string path)
        {
            return path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(segment => segment.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                                segment.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                                segment.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                                segment.Equals(".vs", StringComparison.OrdinalIgnoreCase));
        }

        private sealed record WatchInputs(IReadOnlySet<string> ProjectDirectories, EvaluatedInputGlob[] Globs);
    }

    private sealed class WorkspaceEvaluation(MSBuildWorkspace workspace)
    {
        private int references = 1;

        public MSBuildWorkspace Workspace { get; } = workspace;
        public ReloadableAnalyzerAssemblyLoader AnalyzerLoader { get; } = new();

        public void Retain() => Interlocked.Increment(ref references);

        public void Release()
        {
            if (Interlocked.Decrement(ref references) == 0)
            {
                Workspace.Dispose();
                AnalyzerLoader.Dispose();
            }
        }
    }

    private sealed class WorkspaceLoadProgress : IProgress<ProjectLoadProgress>
    {
        private readonly ConcurrentDictionary<(string Path, string? TargetFramework), byte> projects = new();

        public IEnumerable<(string Path, string? TargetFramework)> ResolvedProjects => projects.Keys;

        public void Report(ProjectLoadProgress value)
        {
            if (value.Operation == ProjectLoadOperation.Resolve)
            {
                projects.TryAdd((value.FilePath, value.TargetFramework), 0);
            }
        }
    }

    private readonly record struct WorkspaceRead(
        WorkspaceSnapshot Snapshot,
        bool Reloaded,
        TimeSpan LoadDuration,
        long ReloadCount,
        InvalidationState Invalidation);

    private sealed record InvalidationState(bool IsInvalidated, string? Reason, string? Path, DateTimeOffset? At);
}

internal readonly record struct InputFileStamp(DateTime LastWriteUtc, DateTime CreationUtc, long Length)
{
    public static InputFileStamp Read(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? new InputFileStamp(file.LastWriteTimeUtc, file.CreationTimeUtc, file.Length) : default;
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
    string? TargetFramework,
    IReadOnlyDictionary<string, List<EvaluatedProjectMetadata>> EvaluatedProjects)
{
    public EvaluatedProjectMetadata? GetProjectMetadata(Project project)
    {
        if (project.FilePath is null || !EvaluatedProjects.TryGetValue(project.FilePath, out var variants))
        {
            return null;
        }

        return variants.Count == 1 ? variants[0] : variants.FirstOrDefault(variant =>
            !string.IsNullOrEmpty(variant.TargetFramework) &&
            (project.Name.EndsWith($"({variant.TargetFramework})", StringComparison.OrdinalIgnoreCase) ||
             variant.TargetFramework.Equals(TargetFramework, StringComparison.OrdinalIgnoreCase)));
    }
}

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
