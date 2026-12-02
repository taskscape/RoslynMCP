using System.Diagnostics;
using System.Globalization;
using System.Text;
using CSharpMcp.Analysis;
using Xunit;

namespace CSharpMcp.Tests;

public sealed class ApiCompatProcessReliabilityTests
{
    private const int WindowsSharingViolation = unchecked((int)0x80070020);

    [Fact]
    public async Task CancellingApiCompatReapsTheChildHoldingItsInput()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var directory = Directory.CreateTempSubdirectory("CSharpMCP-ApiCompatProcess-");
        Exception? testFailure = null;
        try
        {
            var inputPath = Path.Combine(directory.FullName, "fixture.input");
            var childMarker = Path.Combine(directory.FullName, "child.txt");
            File.WriteAllText(inputPath, "Fixture input");
            var executable = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            var startInfo = new ProcessStartInfo(executable)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.Environment["CSHARPMCP_TEST_INPUT"] = inputPath;
            startInfo.Environment["CSHARPMCP_TEST_MARKER"] = childMarker;
            startInfo.Environment["CSHARPMCP_TEST_CHILD"] = Encode("""
                $ErrorActionPreference = 'Stop'
                $inputFile = [IO.File]::Open($env:CSHARPMCP_TEST_INPUT, 'Open', 'Read', 'None')
                try {
                    # Publish readiness only after closing the marker's write handle.
                    $pendingMarker = "$env:CSHARPMCP_TEST_MARKER.tmp"
                    [IO.File]::WriteAllText($pendingMarker, [string] $PID)
                    [IO.File]::Move($pendingMarker, $env:CSHARPMCP_TEST_MARKER)
                    Start-Sleep -Seconds 30
                } finally {
                    $inputFile.Dispose()
                }
                """);
            foreach (var argument in new[]
                     {
                         "-NoProfile", "-NonInteractive", "-EncodedCommand", Encode("""
                             $ErrorActionPreference = 'Stop'
                             & "$PSHOME\powershell.exe" -NoProfile -NonInteractive -EncodedCommand $env:CSHARPMCP_TEST_CHILD
                             """)
                     })
            {
                startInfo.ArgumentList.Add(argument);
            }

            using var readyTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var cancellation = new CancellationTokenSource();
            var invocation = RoslynAnalysisService.RunApiCompatProcessAsync(startInfo, cancellation.Token);
            Process? child = null;
            try
            {
                int processId;
                while (!File.Exists(childMarker) ||
                       !int.TryParse(File.ReadAllText(childMarker), CultureInfo.InvariantCulture, out processId))
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(50), readyTimeout.Token);
                }

                child = Process.GetProcessById(processId);
                Assert.False(child.HasExited);
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => invocation.WaitAsync(TimeSpan.FromSeconds(8)));
                using var exitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                await child.WaitForExitAsync(exitTimeout.Token);
                await VerifyInputReleasedAsync(inputPath);
            }
            finally
            {
                cancellation.Cancel();
                try
                {
                    await invocation;
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    // Await cancellation before deleting the file the fixture had open.
                }
                finally
                {
                    using (child)
                    {
                        if (child is { HasExited: false })
                        {
                            // A failing assertion must still release the fixture's file lock.
                            child.Kill();
                            using var cleanupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                            await child.WaitForExitAsync(cleanupTimeout.Token);
                        }
                    }
                }
            }
        }
        catch (Exception exception)
        {
            testFailure = exception;
            throw;
        }
        finally
        {
            try
            {
                directory.Delete(recursive: true);
            }
            catch (IOException cleanupFailure) when (testFailure is not null)
            {
                // Preserve the assertion failure that led to cleanup.
                testFailure.Data["FixtureCleanupFailure"] = cleanupFailure.ToString();
            }
        }
    }

    private static async Task VerifyInputReleasedAsync(string inputPath)
    {
        var retry = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                // Delete under the same exclusive handle used to verify release.
                using var input = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.None, 4096, FileOptions.DeleteOnClose);
                Assert.True(input.CanRead);
                return;
            }
            catch (IOException exception) when (exception.HResult == WindowsSharingViolation && retry.Elapsed < TimeSpan.FromSeconds(5))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50));
            }
        }
    }

    private static string Encode(string command) => Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
}
