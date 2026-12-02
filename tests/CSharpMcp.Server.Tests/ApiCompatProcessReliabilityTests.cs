using System.Diagnostics;
using System.Globalization;
using System.Text;
using CSharpMcp.Analysis;
using Xunit;

namespace CSharpMcp.Tests;

public sealed class ApiCompatProcessReliabilityTests
{
    [Fact]
    public async Task CancellingApiCompatReapsTheChildHoldingItsInput()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var directory = Directory.CreateTempSubdirectory("CSharpMCP-ApiCompatProcess-");
        try
        {
            var inputPath = Path.Combine(directory.FullName, "Input.dll");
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
                    [IO.File]::WriteAllText($env:CSHARPMCP_TEST_MARKER, [string] $PID)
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

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            var invocation = RoslynAnalysisService.RunApiCompatProcessAsync(startInfo, cancellation.Token);
            try
            {
                int processId;
                while (!File.Exists(childMarker) ||
                       !int.TryParse(File.ReadAllText(childMarker), CultureInfo.InvariantCulture, out processId))
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token);
                }

                using var child = Process.GetProcessById(processId);
                Assert.False(child.HasExited);
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => invocation.WaitAsync(TimeSpan.FromSeconds(8)));
                await child.WaitForExitAsync(timeout.Token);
                using var input = File.Open(inputPath, FileMode.Open, FileAccess.Read, FileShare.None);
                Assert.True(input.CanRead);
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
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static string Encode(string command) => Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
}
