function Find-ClientCommand
{
    param([Parameter(Mandatory)][string] $Name)

    return Get-Command -Name $Name -All -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandType -in @('Application', 'ExternalScript') } |
        Select-Object -First 1
}

function New-ClientCommandJob
{
    if (-not ('CSharpMcp.Installer.ClientCommandJob' -as [type]))
    {
        # Windows PowerShell 5.1 has no Process.Kill(entireProcessTree).
        Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CSharpMcp.Installer
{
    public static class ClientCommandJob
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct BasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimitInformation
        {
            public BasicLimitInformation BasicLimits;
            public IoCounters Io;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, ref ExtendedLimitInformation limits, uint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);

        public static SafeFileHandle Create()
        {
            var job = CreateJobObject(IntPtr.Zero, null);
            if (job.IsInvalid) throw new Win32Exception();
            const int extendedLimitInformation = 9;
            const uint killOnJobClose = 0x2000;
            var limits = new ExtendedLimitInformation();
            limits.BasicLimits.LimitFlags = killOnJobClose;
            if (SetInformationJobObject(job, extendedLimitInformation, ref limits, (uint)Marshal.SizeOf(typeof(ExtendedLimitInformation))))
            {
                return job;
            }
            var error = Marshal.GetLastWin32Error();
            job.Dispose();
            throw new Win32Exception(error);
        }

        public static void Attach(SafeFileHandle job, IntPtr process)
        {
            if (!AssignProcessToJobObject(job, process)) throw new Win32Exception();
        }
    }
}
'@
    }
    return [CSharpMcp.Installer.ClientCommandJob]::Create()
}

function Invoke-ClientCommand
{
    param(
        [System.Management.Automation.CommandInfo] $Command,
        [string[]] $Arguments,
        [switch] $UseUserScope,
        [ValidateRange(1, 2147483647)]
        [int] $TimeoutMilliseconds = 20000
    )

    $workingDirectory = if ($UseUserScope) {
        # Codex reads project settings from its working directory but writes to user settings.
        # Use the Windows system directory to exclude a calling project's configuration.
        [Environment]::GetFolderPath('System')
    }
    else { $ExecutionContext.SessionState.Path.CurrentFileSystemLocation.Path }

    # A worker keeps PowerShell's argument handling for native clients and .cmd/.ps1
    # shims while allowing Setup to terminate a command that fails to return.
    $invocation = @{ Command = $Command.Source; Arguments = $Arguments } | ConvertTo-Json -Compress
    $invocationData = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($invocation))
    $workerBody = @'
$ErrorActionPreference = 'Continue'
$ProgressPreference = 'SilentlyContinue'
$PSNativeCommandUseErrorActionPreference = $false
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
if ([Console]::ReadLine() -cne 'start') { exit -1 }
$invocation = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__INVOCATION__')) | ConvertFrom-Json
[string[]] $clientArguments = $invocation.Arguments
try {
    $global:LASTEXITCODE = 0
    $commandOutput = @(& $invocation.Command @clientArguments 2>&1)
    $commandSucceeded = $?
    $exitCode = if ($commandSucceeded -or $LASTEXITCODE -ne 0) { $LASTEXITCODE } else { 1 }
    foreach ($line in $commandOutput) { [Console]::WriteLine($line.ToString()) }
    exit $exitCode
}
catch {
    [Console]::WriteLine($_.Exception.Message)
    exit -1
}
'@
    $workerBody = $workerBody.Replace('__INVOCATION__', $invocationData)
    $encodedWorker = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($workerBody))
    $shellName = if ($PSVersionTable.PSEdition -eq 'Desktop') { 'powershell.exe' } else { 'pwsh.exe' }
    $startInfo = [System.Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME $shellName))
    $startInfo.Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand $encodedWorker"
    $startInfo.WorkingDirectory = $workingDirectory
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardInput = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $startInfo.StandardOutputEncoding = [Text.Encoding]::UTF8
    $startInfo.StandardErrorEncoding = [Text.Encoding]::UTF8

    $process = $null
    $job = $null
    $timedOut = $false
    try
    {
        $job = New-ClientCommandJob
        $process = [System.Diagnostics.Process]::Start($startInfo)
        $standardOutput = $process.StandardOutput.ReadToEndAsync()
        $standardError = $process.StandardError.ReadToEndAsync()
        # Wait to run the client until the worker is in the job, so descendants inherit it.
        [CSharpMcp.Installer.ClientCommandJob]::Attach($job, $process.Handle)
        $process.StandardInput.WriteLine('start')
        $process.StandardInput.Close()
        if (-not $process.WaitForExit($TimeoutMilliseconds))
        {
            $timedOut = $true
            $commandOutput = @("$($Command.Name) timed out after $TimeoutMilliseconds ms.")
            $exitCode = -1
        }
        elseif ($standardOutput.Wait(2000) -and $standardError.Wait(2000))
        {
            $commandOutput = @($standardOutput.Result -split '\r?\n' | Where-Object { $_ -ne '' }) +
                @($standardError.Result -split '\r?\n' | Where-Object { $_ -ne '' })
            $exitCode = $process.ExitCode
        }
        else
        {
            $commandOutput = @("$($Command.Name) exited without closing its output streams.")
            $exitCode = -1
        }
    }
    catch
    {
        $commandOutput = @($_.Exception.Message)
        $exitCode = -1
    }
    finally
    {
        if ($null -ne $job) { $job.Dispose() }
        if ($null -ne $process)
        {
            $process.StandardInput.Close()
            $null = $process.WaitForExit(2000)
            $process.Dispose()
        }
    }

    return [pscustomobject]@{
        ExitCode = $exitCode
        Output = $commandOutput
        TimedOut = $timedOut
    }
}

function Test-ClientRegistrationAbsent
{
    param([psobject] $Result)

    return $Result.ExitCode -ne 0 -and -not $Result.TimedOut -and
        ($Result.Output -join "`n") -match '(?im)^\s*(?:Error:\s*)?(?:No MCP server named [''" ]*csharp_roslyn[''" ]* found\.?|No MCP server found with name:?[ ''"]*csharp_roslyn[''" ]*\.?)\s*$'
}

function Write-RegistrationJson
{
    param([string] $Path, [psobject] $State)

    $directory = Split-Path -Parent $Path
    $null = [System.IO.Directory]::CreateDirectory($directory)
    $temporaryPath = "$Path.$([guid]::NewGuid().ToString('N')).tmp"
    try
    {
        $State | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $temporaryPath -Encoding UTF8
        # Setup uses Windows PowerShell 5.1 / .NET Framework, which has no overwrite Move overload.
        if ([System.IO.File]::Exists($Path))
        {
            [System.IO.File]::Replace($temporaryPath, $Path, [NullString]::Value)
        }
        else
        {
            [System.IO.File]::Move($temporaryPath, $Path)
        }
    }
    finally
    {
        [System.IO.File]::Delete($temporaryPath)
    }
}

function Get-RegistrationRecoveryPath
{
    param([string] $ServerPath)

    $sha256 = [System.Security.Cryptography.SHA256]::Create()
    try
    {
        $serverId = [BitConverter]::ToString($sha256.ComputeHash([Text.Encoding]::UTF8.GetBytes($ServerPath.ToUpperInvariant()))).Replace('-', '').ToLowerInvariant()
    }
    finally { $sha256.Dispose() }

    $recoveryDirectory = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'CSharpMCP\registration-cleanup'
    return Join-Path $recoveryDirectory "$serverId.json"
}

function Test-InstalledServerRegistration
{
    param(
        [string[]] $Output,
        [string] $ServerPath,
        [string] $Client
    )

    $path = [regex]::Escape($ServerPath)
    $commandFields = @($Output -match '^[ \t]*command:')
    if ($commandFields.Count -ne 1 -or $commandFields[0] -notmatch ('^[ \t]*command:[ \t]*(?:"' + $path + '"|' + $path + ')[ \t]*$'))
    {
        return $false
    }

    $scopeFields = @($Output -match '^[ \t]*scope:')
    if ($Client -eq 'Codex' -and $scopeFields.Count -eq 0)
    {
        return $true
    }

    return $scopeFields.Count -eq 1 -and $scopeFields[0] -match '^[ \t]*scope:[ \t]*(?:user|global)(?:[ \t]+config)?(?:[ \t]+\([^)]*\))?[ \t]*$'
}

function Test-PendingClientRegistration
{
    param([psobject] $Registration)

    if ($null -eq $Registration) { return $false }
    if ($null -ne $Registration.PSObject.Properties['AwaitingVerification'])
    {
        return [bool] $Registration.AwaitingVerification
    }

    # Older installers recorded this status only after their add command succeeded.
    return $Registration.Status -eq 'verification-failed'
}
