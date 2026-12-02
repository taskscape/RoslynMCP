using Microsoft.Build.Locator;

namespace CSharpMcp.Infrastructure;

/// <summary>
/// Registers the installed .NET SDK before Roslyn loads any MSBuild assemblies.
/// </summary>
internal static class MsBuildBootstrap
{
    private static readonly object SyncRoot = new();

    /// <summary>
    /// Gets the SDK-backed MSBuild instance selected for this server process.
    /// </summary>
    public static VisualStudioInstance? RegisteredInstance { get; private set; }

    /// <summary>
    /// Registers the highest available SDK once for the current process.
    /// </summary>
    public static void Register()
    {
        lock (SyncRoot)
        {
            if (!MSBuildLocator.IsRegistered)
            {
                AddWindowsSdkHostFallback();
                var options = new VisualStudioInstanceQueryOptions
                {
                    DiscoveryTypes = VisualStudioInstanceQueryOptions.Default.DiscoveryTypes,
                    WorkingDirectory = AppContext.BaseDirectory
                };
                var instance = MSBuildLocator.QueryVisualStudioInstances(options).FirstOrDefault()
                    ?? throw new InvalidOperationException("No compatible .NET SDK was found for CSharpMCP.");
                MSBuildLocator.RegisterInstance(instance);
                RegisteredInstance = instance;
            }
        }
    }

    private static void AddWindowsSdkHostFallback()
    {
        if (!OperatingSystem.IsWindows() ||
            string.Equals(Path.GetFileName(Environment.ProcessPath), "dotnet.exe", StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")))
        {
            return;
        }

        string?[] configuredDirectories =
        [
            Environment.GetEnvironmentVariable(Environment.Is64BitProcess ? "DOTNET_ROOT" : "DOTNET_ROOT(x86)"),
            Environment.GetEnvironmentVariable("DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR")
        ];
        var pathDirectories = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(directory => directory.Trim('"'));
        if (configuredDirectories.Concat(pathDirectories).Any(directory =>
                !string.IsNullOrWhiteSpace(directory) && File.Exists(Path.Combine(directory, "dotnet.exe"))))
        {
            return;
        }

        string[] conventionalHosts =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "dotnet", "dotnet.exe")
        ];
        var host = conventionalHosts.FirstOrDefault(File.Exists);
        if (host is not null)
        {
            // Setup can find a conventional SDK before a running client has received the updated PATH.
            Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", host);
        }
    }
}
