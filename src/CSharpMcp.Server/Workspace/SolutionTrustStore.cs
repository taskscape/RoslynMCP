using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace CSharpMcp.Workspace;

/// <summary>
/// Maintains explicit session and persistent trust for directories containing Roslyn workspaces.
/// </summary>
internal sealed class SolutionTrustStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly object syncRoot = new();
    private readonly HashSet<string> sessionRoots = new(StringComparer.OrdinalIgnoreCase);
    private readonly string storePath;
    private readonly string storeMutexName;
    private readonly ILogger<SolutionTrustStore> logger;

    /// <summary>
    /// Initializes the trust store at the per-user application-data location.
    /// </summary>
    public SolutionTrustStore(ILogger<SolutionTrustStore> logger)
        : this(
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CSharpMCP",
                "trusted-paths.json"),
            logger)
    {
    }

    /// <summary>
    /// Initializes a trust store at an explicit path, primarily for isolated tests.
    /// </summary>
    internal SolutionTrustStore(string storePath, ILogger<SolutionTrustStore> logger)
    {
        this.storePath = Path.GetFullPath(storePath);
        var pathIdentity = OperatingSystem.IsWindows() ? this.storePath.ToUpperInvariant() : this.storePath;
        var crossSessionPrefix = OperatingSystem.IsWindows() ? @"Global\" : string.Empty;
        storeMutexName = $"{crossSessionPrefix}CSharpMCP.Trust.{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(pathIdentity)))}";
        this.logger = logger;
    }

    /// <summary>
    /// Adds a workspace root to session trust and optionally persists the decision.
    /// </summary>
    public TrustEntry Trust(string workspaceOrDirectoryPath, bool persist)
    {
        var root = NormalizeRoot(workspaceOrDirectoryPath, requireExisting: true);
        lock (syncRoot)
        {
            sessionRoots.Add(root);
            if (persist)
            {
                try
                {
                    UpdatePersistentRoots(roots => roots.Add(root));
                }
                catch (Exception exception)
                {
                    logger.LogError(exception, "Could not persist trust at {TrustStorePath}; session trust remains available", storePath);
                    throw;
                }
            }

            return new TrustEntry(root, SessionTrusted: true, Persisted: persist || ReadPersistentRoots().Contains(root));
        }
    }

    /// <summary>
    /// Removes matching session and persistent trust entries.
    /// </summary>
    public TrustRevocation Revoke(string workspaceOrDirectoryPath)
    {
        var fullPath = NormalizeDirectoryPath(workspaceOrDirectoryPath);
        lock (syncRoot)
        {
            var root = fullPath;
            bool persistentRemoved;
            try
            {
                persistentRemoved = UpdatePersistentRoots(roots =>
                {
                    if (!roots.Contains(fullPath) && !sessionRoots.Contains(fullPath))
                    {
                        root = NormalizeRoot(fullPath, requireExisting: false);
                    }

                    return roots.Remove(root);
                });
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Could not persist trust revocation at {TrustStorePath}; revocation can be retried", storePath);
                throw;
            }

            return new TrustRevocation(root, sessionRoots.Remove(root), persistentRemoved);
        }
    }

    /// <summary>
    /// Lists all trust roots without exposing other process or environment state.
    /// </summary>
    public IReadOnlyList<TrustEntry> List()
    {
        lock (syncRoot)
        {
            var persistentRoots = ReadPersistentRoots();
            return sessionRoots.Concat(persistentRoots)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .Select(root => new TrustEntry(root, sessionRoots.Contains(root), persistentRoots.Contains(root)))
                .ToArray();
        }
    }

    /// <summary>
    /// Throws when a workspace is outside every explicitly trusted root.
    /// </summary>
    public void EnsureTrusted(string workspacePath)
    {
        if (!IsTrusted(workspacePath))
        {
            throw new UntrustedWorkspaceException(Path.GetFullPath(workspacePath));
        }
    }

    /// <summary>
    /// Reports whether a workspace is covered by a session or persistent trust root.
    /// </summary>
    public bool IsTrusted(string workspacePath)
    {
        var fullPath = Path.GetFullPath(workspacePath);
        lock (syncRoot)
        {
            return sessionRoots.Any(root => IsWithinRoot(fullPath, root)) ||
                   ReadPersistentRoots().Any(root => IsWithinRoot(fullPath, root));
        }
    }

    private HashSet<string> ReadPersistentRoots(bool requireAvailable = false)
    {
        try
        {
            using var stream = File.Open(storePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var model = JsonSerializer.Deserialize<TrustStoreModel>(stream, JsonOptions);
            if (model?.Roots is not { } roots)
            {
                throw new JsonException("The CSharpMCP trust store must contain a roots array.");
            }

            return roots.Select(NormalizeDirectoryPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (!requireAvailable && exception is
            (JsonException or ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException))
        {
            logger.LogWarning(exception, "Could not load the CSharpMCP trust store at {TrustStorePath}; no persistent trust was granted. Session trust is available", storePath);
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private bool UpdatePersistentRoots(Func<HashSet<string>, bool> update)
    {
        using var storeMutex = new Mutex(initiallyOwned: false, storeMutexName);
        try
        {
            if (!storeMutex.WaitOne(TimeSpan.FromSeconds(5)))
            {
                throw new IOException("Timed out waiting to update the CSharpMCP trust store.");
            }
        }
        catch (AbandonedMutexException)
        {
            // Ownership transfers here. Each previous update committed through atomic replacement.
        }

        try
        {
            var roots = ReadPersistentRoots(requireAvailable: true);
            var changed = update(roots);
            if (changed)
            {
                SavePersistentRoots(roots);
            }

            return changed;
        }
        finally
        {
            storeMutex.ReleaseMutex();
        }
    }

    private void SavePersistentRoots(HashSet<string> persistentRoots)
    {
        var directory = Path.GetDirectoryName(storePath)
            ?? throw new InvalidOperationException("The trust-store path has no parent directory.");
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(storePath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(
                temporaryPath,
                JsonSerializer.Serialize(new TrustStoreModel(persistentRoots.Order(StringComparer.OrdinalIgnoreCase).ToArray()), JsonOptions));
            File.Move(temporaryPath, storePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private static string NormalizeRoot(string workspaceOrDirectoryPath, bool requireExisting)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceOrDirectoryPath);
        var fullPath = Path.GetFullPath(workspaceOrDirectoryPath);
        if (Directory.Exists(fullPath))
        {
            return Path.TrimEndingDirectorySeparator(fullPath);
        }

        var extension = Path.GetExtension(fullPath);
        if (File.Exists(fullPath) || !requireExisting && SolutionWorkspaceCache.IsSupportedWorkspaceExtension(extension))
        {
            return Path.TrimEndingDirectorySeparator(
                Path.GetDirectoryName(fullPath)
                ?? throw new ArgumentException("The workspace path has no parent directory.", nameof(workspaceOrDirectoryPath)));
        }

        if (requireExisting)
        {
            throw new DirectoryNotFoundException($"The trust target '{fullPath}' does not exist.");
        }

        return Path.TrimEndingDirectorySeparator(fullPath);
    }

    private static string NormalizeDirectoryPath(string directoryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));
    }

    private static bool IsWithinRoot(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative.Equals(".", StringComparison.Ordinal) ||
               !relative.Equals("..", StringComparison.Ordinal) &&
               !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
               !Path.IsPathRooted(relative);
    }

    private sealed record TrustStoreModel(IReadOnlyList<string> Roots);
}

/// <summary>
/// Describes one normalized trusted root and its lifetime.
/// </summary>
internal sealed record TrustEntry(string RootPath, bool SessionTrusted, bool Persisted);

/// <summary>
/// Describes which trust scopes were removed.
/// </summary>
internal sealed record TrustRevocation(string RootPath, bool SessionTrustRemoved, bool PersistentTrustRemoved);

/// <summary>
/// Indicates that a Roslyn workspace must be explicitly trusted before it can be evaluated.
/// </summary>
internal sealed class UntrustedWorkspaceException : InvalidOperationException
{
    /// <summary>
    /// Initializes an actionable error without exposing unrelated environment state.
    /// </summary>
    public UntrustedWorkspaceException(string workspacePath)
        : base($"Workspace '{workspacePath}' is not trusted. Call trust_solution for this solution or its repository directory before loading it.")
    {
    }
}
