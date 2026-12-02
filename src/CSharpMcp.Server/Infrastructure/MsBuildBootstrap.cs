using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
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
                SelectWindowsSdkHost();
                var options = new VisualStudioInstanceQueryOptions
                {
                    DiscoveryTypes = VisualStudioInstanceQueryOptions.Default.DiscoveryTypes,
                    WorkingDirectory = AppContext.BaseDirectory
                };
                var instance = MSBuildLocator.QueryVisualStudioInstances(options).FirstOrDefault()
                    ?? throw new InvalidOperationException("No compatible .NET SDK was found for CSharpMCP.");
                MSBuildLocator.RegisterInstance(instance);
                RegisteredInstance = instance;
                AddBuildHostExecutableToSearchPath();
            }
        }
    }

    /// <summary>
    /// Finds the CLI host associated with the selected SDK for SDK-backed child processes.
    /// </summary>
    internal static string GetDotNetHostPath() =>
        FindRegisteredDotNetHost()
        ?? throw new InvalidOperationException("The .NET SDK command-line host could not be found for CSharpMCP.");

    private static string? FindRegisteredDotNetHost()
    {
        var executable = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var selectedSdkHost = RegisteredInstance is { DiscoveryType: DiscoveryType.DotNetSdk } instance
            ? Path.GetFullPath(Path.Combine(instance.MSBuildPath, "..", "..", executable))
            : null;
        return FindDotNetHost(EnumerateDotNetHosts(executable).Prepend(selectedSdkHost).Concat(GetConventionalWindowsHosts()));
    }

    private static void AddBuildHostExecutableToSearchPath()
    {
        var executable = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var path = Environment.GetEnvironmentVariable("PATH");
        var firstHost = FindDotNetHost(GetPathDirectories(path).Select(directory => Path.Combine(directory, executable)));
        if (FindRegisteredDotNetHost() is { } sdkHost && !string.Equals(firstHost, sdkHost,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            // MSBuildWorkspace launches its initial build host by executable name before it selects a project SDK.
            var sdkDirectory = Path.GetDirectoryName(sdkHost);
            Environment.SetEnvironmentVariable("PATH", string.IsNullOrEmpty(path) ? sdkDirectory : sdkDirectory + Path.PathSeparator + path);
        }
    }

    private static void SelectWindowsSdkHost()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var host = EnumerateDotNetHosts("dotnet.exe").Concat(GetConventionalWindowsHosts())
            .OfType<string>()
            .Where(path => Path.IsPathFullyQualified(path) && File.Exists(path))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(CanResolveSdk);
        if (host is not null)
        {
            // MSBuildLocator honors this host before consulting the inherited PATH.
            Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", host);
        }
    }

    private static bool CanResolveSdk(string host)
    {
        try
        {
            using (var executable = new PEReader(File.OpenRead(host)))
            {
                var machine = executable.PEHeaders.CoffHeader.Machine;
                var matchingArchitecture = RuntimeInformation.ProcessArchitecture switch
                {
                    Architecture.X64 => machine == Machine.Amd64,
                    Architecture.X86 => machine == Machine.I386,
                    Architecture.Arm64 => machine == Machine.Arm64,
                    Architecture.Arm => machine == Machine.ArmThumb2,
                    _ => true
                };
                if (!matchingArchitecture)
                {
                    return false;
                }
            }

            using var process = Process.Start(new ProcessStartInfo(host, "--version")
            {
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (process is null)
            {
                return false;
            }

            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(5_000) || !Task.WaitAll([output, error], TimeSpan.FromSeconds(1)))
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }

                return false;
            }

            return process.ExitCode == 0 && Version.TryParse(output.Result.Trim().Split('-', 2)[0], out var version) &&
                version.Major >= Environment.Version.Major;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or BadImageFormatException or
            System.ComponentModel.Win32Exception or InvalidOperationException or AggregateException)
        {
            return false;
        }
    }

    private static string? FindDotNetHost(IEnumerable<string?> candidates) =>
        candidates.FirstOrDefault(path => path is not null && Path.IsPathFullyQualified(path) && File.Exists(path));

    private static IEnumerable<string?> EnumerateDotNetHosts(string executable)
    {
        yield return Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (string.Equals(Path.GetFileName(Environment.ProcessPath), executable, StringComparison.OrdinalIgnoreCase))
        {
            yield return Environment.ProcessPath;
        }

        string?[] configuredDirectories =
        [
            Environment.GetEnvironmentVariable("DOTNET_ROOT_" + RuntimeInformation.ProcessArchitecture.ToString().ToUpperInvariant()),
            Environment.GetEnvironmentVariable(Environment.Is64BitProcess ? "DOTNET_ROOT" : "DOTNET_ROOT(x86)"),
            Environment.GetEnvironmentVariable("DOTNET_ROOT"),
            Environment.GetEnvironmentVariable("DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR")
        ];
        foreach (var directory in configuredDirectories.Concat(GetPathDirectories(Environment.GetEnvironmentVariable("PATH"))))
        {
            if (!string.IsNullOrWhiteSpace(directory))
            {
                yield return Path.Combine(directory, executable);
            }
        }
    }

    private static IEnumerable<string> GetPathDirectories(string? path) =>
        (path ?? string.Empty)
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(directory => directory.Trim('"'));

    private static string[] GetConventionalWindowsHosts() => OperatingSystem.IsWindows()
        ?
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "dotnet", "dotnet.exe")
        ]
        : [];
}
