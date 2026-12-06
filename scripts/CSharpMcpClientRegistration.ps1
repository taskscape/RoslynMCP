function Get-ClaudeDesktopCliPaths
{
    param([psobject] $Package)

    if (-not $env:LOCALAPPDATA -or -not $Package.PackageFamilyName) { return }

    try
    {
        # Setup can inherit another PowerShell version's module search path.
        Import-Module (Join-Path $PSHOME 'Modules\Microsoft.PowerShell.Security\Microsoft.PowerShell.Security.psd1') -ErrorAction Stop
    }
    catch
    {
        return
    }

    $bundleRoots = @(
        (Join-Path $env:LOCALAPPDATA "Claude-Data\$($Package.PackageFamilyName)\claude-code"),
        (Join-Path $env:LOCALAPPDATA "Packages\$($Package.PackageFamilyName)\LocalCache\Roaming\Claude\claude-code")
    )
    foreach ($bundleRoot in $bundleRoots)
    {
        $bundledClients = Get-ChildItem -LiteralPath $bundleRoot -Filter 'claude.exe' -File -Depth 2 -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTimeUtc -Descending
        foreach ($client in $bundledClients)
        {
            # Desktop downloads the CLI to a user-writable cache. Verify its publisher before using it.
            $signature = Get-AuthenticodeSignature -LiteralPath $client.FullName -ErrorAction SilentlyContinue
            if ($signature -and $signature.Status -eq 'Valid' -and
                $signature.SignerCertificate.Subject -eq $Package.Publisher)
            {
                $client.FullName
            }
        }
    }
}

function Get-ClientCommands
{
    param([Parameter(Mandatory)][string] $Name)

    $seen = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($command in (Get-Command -Name $Name -All -ErrorAction SilentlyContinue))
    {
        if ($command.CommandType -in @('Application', 'ExternalScript') -and $seen.Add($command.Source))
        {
            $command
        }
    }
    if ($Name -notin @('codex', 'claude')) { return }

    $candidatePaths = @(
        if ($Name -eq 'codex' -and $env:LOCALAPPDATA)
        {
            Join-Path $env:LOCALAPPDATA 'Programs\OpenAI\Codex\bin\codex.exe'
        }
        if ($Name -eq 'claude' -and $env:USERPROFILE)
        {
            Join-Path $env:USERPROFILE '.local\bin\claude.exe'
        }
        if ($env:LOCALAPPDATA)
        {
            Join-Path $env:LOCALAPPDATA "Microsoft\WinGet\Links\$Name.exe"
        }
        if ($env:ProgramFiles)
        {
            Join-Path $env:ProgramFiles "WinGet\Links\$Name.exe"
        }
        if ($env:APPDATA)
        {
            Join-Path $env:APPDATA "npm\$Name.cmd"
        }
    )

    foreach ($candidatePath in $candidatePaths)
    {
        $command = Get-Command -Name $candidatePath -CommandType Application -ErrorAction SilentlyContinue
        if ($command -and $seen.Add($command.Source)) { $command }
    }

    $packageName = if ($Name -eq 'codex') { 'OpenAI.Codex' } else { 'Claude' }
    try
    {
        $packages = Get-AppxPackage -Name $packageName -ErrorAction Stop
    }
    catch
    {
        # AppX discovery may be unavailable in the current PowerShell session.
        return
    }

    foreach ($package in $packages)
    {
        $desktopPaths = if ($Name -eq 'claude')
        {
            Get-ClaudeDesktopCliPaths -Package $package
        }
        elseif ($package.InstallLocation)
        {
            Join-Path $package.InstallLocation 'app\resources\codex.exe'
        }

        foreach ($candidatePath in $desktopPaths)
        {
            $command = Get-Command -Name $candidatePath -CommandType Application -ErrorAction SilentlyContinue
            if ($command -and $seen.Add($command.Source)) { $command }
        }
    }
}

function Find-ClientCommand
{
    param([Parameter(Mandatory)][string] $Name)

    Get-ClientCommands -Name $Name | Select-Object -First 1
}

function Enter-ClientRegistrationLock
{
    # Each client has one user-level csharp_roslyn entry. The lock also covers
    # retries against a recovery file and works across Windows user sessions.
    $identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
    try { $userSid = $identity.User.Value }
    finally { $identity.Dispose() }
    $mutex = [System.Threading.Mutex]::new($false, "Global\CSharpMCP.ClientRegistration.$userSid")
    try
    {
        try
        {
            if (-not $mutex.WaitOne([TimeSpan]::FromMinutes(10)))
            {
                throw 'Timed out waiting for another CSharpMCP client registration or cleanup operation.'
            }
        }
        catch [System.Threading.AbandonedMutexException]
        {
            # WaitOne transferred ownership. The state already records any in-flight add.
        }
        return $mutex
    }
    catch
    {
        $mutex.Dispose()
        throw
    }
}

function Exit-ClientRegistrationLock
{
    param([System.Threading.Mutex] $Mutex)

    try { $Mutex.ReleaseMutex() }
    finally { $Mutex.Dispose() }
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
        [string] $WorkingDirectory,
        [ValidateRange(1, 2147483647)]
        [int] $TimeoutMilliseconds = 20000
    )

    $processWorkingDirectory = if ($UseUserScope) {
        # Codex reads project settings from its working directory but writes to user settings.
        # Use the Windows system directory to exclude a calling project's configuration.
        [Environment]::GetFolderPath('System')
    }
    elseif ($WorkingDirectory) { $WorkingDirectory }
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
# Windows PowerShell can receive a BOM from the redirected input writer.
$startupInput = [IO.StreamReader]::new([Console]::OpenStandardInput(), [Text.Encoding]::UTF8, $true, 1024, $true)
try { $startSignal = $startupInput.ReadLine() }
finally { $startupInput.Dispose() }
if ($startSignal -cne 'start')
{
    [Console]::Error.WriteLine('The client command worker did not receive its startup signal.')
    exit -1
}
$invocation = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__INVOCATION__')) | ConvertFrom-Json
[string[]] $clientArguments = $invocation.Arguments
try {
    $global:LASTEXITCODE = 0
    $commandOutput = @(& $invocation.Command @clientArguments 2>&1)
    $commandSucceeded = $?
    $exitCode = if ($commandSucceeded -or $LASTEXITCODE -ne 0) { $LASTEXITCODE } else { 1 }
    if ($commandOutput | Where-Object {
        $_ -is [System.Management.Automation.ErrorRecord] -and
        $_.Exception -is [System.Management.Automation.ApplicationFailedException]
    })
    {
        $exitCode = 25304
    }
    foreach ($line in $commandOutput)
    {
        if ($line -is [System.Management.Automation.ErrorRecord]) { [Console]::Error.WriteLine($line.ToString()) }
        else { [Console]::WriteLine($line.ToString()) }
    }
    exit $exitCode
}
catch [System.Management.Automation.ApplicationFailedException], [System.Management.Automation.CommandNotFoundException] {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 25304
}
catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit -1
}
'@
    $workerBody = $workerBody.Replace('__INVOCATION__', $invocationData)
    $encodedWorker = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($workerBody))
    $shellName = if ($PSVersionTable.PSEdition -eq 'Desktop') { 'powershell.exe' } else { 'pwsh.exe' }
    $startInfo = [System.Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME $shellName))
    $startInfo.Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand $encodedWorker"
    $startInfo.WorkingDirectory = $processWorkingDirectory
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
    $stdoutLines = @()
    $stderrLines = @()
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
            $stdoutLines = @($standardOutput.Result -split '\r?\n' | Where-Object { $_ -ne '' })
            $stderrLines = @($standardError.Result -split '\r?\n' | Where-Object { $_ -ne '' })
            $commandOutput = $stdoutLines + $stderrLines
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

    # A missing npm CLI entry point is a broken shim. Ordinary client errors retain ownership safeguards.
    $missingNpmEntryPoint = $exitCode -ne 0 -and [IO.Path]::GetExtension($Command.Source) -in @('.cmd', '.ps1') -and
        ($stderrLines -join " ") -match '(?im)Cannot find module [''"][^\r\n]*[\\/]node_modules[\\/](?:@openai[\\/]codex|@anthropic-ai[\\/]claude-code)[\\/]'
    return [pscustomobject]@{
        ExitCode = $exitCode
        LaunchFailed = $exitCode -eq 25304 -or $missingNpmEntryPoint
        Output = $commandOutput
        StandardOutput = $stdoutLines
        TimedOut = $timedOut
    }
}

function Test-ClientRegistrationAbsent
{
    param([psobject] $Result)

    $missingServerResponse = '(?im)^[ \t]*(?:Error:[ \t]*)?(?:' +
        'No MCP server named [''" ]*csharp_roslyn[''" ]* found\.?' +
        '|No MCP server found with name:?[ ''"]*csharp_roslyn[''" ]*\.?' +
        '|No MCP server named "csharp_roslyn"\.(?:[ \t]+(?:Configured servers:[^\r\n]*|Run `claude mcp add` to add one\.))?' +
        ')[ \t\r]*$'
    return $Result.ExitCode -ne 0 -and -not $Result.TimedOut -and
        ($Result.Output -join "`n") -match $missingServerResponse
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

function Get-ClientRegistrationArguments
{
    param([string] $Client)

    $arguments = @('mcp', 'get', 'csharp_roslyn')
    if ($Client -eq 'Codex') { $arguments += '--json' }
    return $arguments
}

function New-InstallerClientConfiguration
{
    param([string] $ServerPath, [string] $ToolGroups)

    $environment = [ordered]@{}
    if (-not [string]::IsNullOrWhiteSpace($ToolGroups))
    {
        $environment['CSHARPMCP_TOOL_GROUPS'] = $ToolGroups
    }
    return [pscustomobject]@{
        Command = $ServerPath
        Scope = 'user'
        Arguments = @()
        Environment = [pscustomobject] $environment
    }
}

function Get-InstallerClientConfiguration
{
    param([psobject] $Registration)

    if ($null -ne $Registration -and $Registration.PSObject.Properties['ExpectedConfiguration'])
    {
        return $Registration.ExpectedConfiguration
    }
}

function Get-ClaudeClientConfiguration
{
    param([string[]] $Output)

    $commands = @($Output -match '^[ \t]*command:')
    $scopes = @($Output -match '^[ \t]*scope:')
    $types = @($Output -match '^[ \t]*type:')
    $arguments = @($Output -match '^[ \t]*args:')
    $environments = @($Output -match '^[ \t]*environment:')
    if (($scopes.Count -eq 1 -and $scopes[0] -match '^[ \t]*scope:[ \t]*(?:local|project)(?:[ \t]|$)') -or
        ($types.Count -eq 1 -and $types[0] -match '^[ \t]*type:[ \t]*(?:http|sse)[ \t]*$') -or
        ($arguments.Count -eq 1 -and $arguments[0] -match '^[ \t]*args:[ \t]*\S'))
    {
        return [pscustomobject]@{ Customized = $true }
    }
    if ($commands.Count -ne 1 -or $scopes.Count -ne 1 -or $types.Count -ne 1 -or $arguments.Count -ne 1 -or
        $environments.Count -ne 1 -or $types[0] -notmatch '^[ \t]*type:[ \t]*stdio[ \t]*$' -or
        $scopes[0] -notmatch '^[ \t]*scope:[ \t]*(?:user|global)(?:[ \t]+config)?(?:[ \t]+\([^)]*\))?[ \t]*$' -or
        $environments[0] -notmatch '^([ \t]*)environment:[ \t]*$')
    {
        return
    }

    $indent = $Matches[1]
    $environment = [ordered]@{}
    $index = [Array]::IndexOf($Output, $environments[0]) + 1
    for (; $index -lt $Output.Count; $index++)
    {
        $line = $Output[$index]
        if ($line -notmatch ('^' + [regex]::Escape($indent) + '[ \t]+')) { break }
        if ($line -cnotmatch '^[ \t]+([^=\s]+)=(.*)$' -or $environment.Contains($Matches[1])) { return }
        $environment[$Matches[1]] = $Matches[2]
    }

    return [pscustomobject]@{
        Customized = $false
        Command = ($commands[0] -replace '^[ \t]*command:[ \t]*', '').Trim().Trim('"')
        Scope = 'user'
        Arguments = @()
        Environment = [pscustomobject] $environment
    }
}

function Get-CodexClientConfiguration
{
    param([string[]] $Output)

    try { $configuration = ($Output -join "`n") | ConvertFrom-Json -ErrorAction Stop }
    catch { return }
    if ($null -eq $configuration -or -not $configuration.PSObject.Properties['transport'] -or
        -not $configuration.PSObject.Properties['enabled'] -or $configuration.enabled -isnot [bool])
    {
        return
    }

    $transport = $configuration.transport
    if ($null -eq $transport -or -not $transport.PSObject.Properties['type'] -or $transport.type -isnot [string])
    {
        return
    }
    if (-not $configuration.enabled -or $transport.type -cne 'stdio' -or
        ($configuration.PSObject.Properties['scope'] -and $configuration.scope -ne 'user'))
    {
        return [pscustomobject]@{ Customized = $true }
    }
    if (-not $transport.PSObject.Properties['command'] -or $transport.command -isnot [string] -or
        -not $transport.PSObject.Properties['args'] -or $transport.args -isnot [array] -or
        -not $transport.PSObject.Properties['env'] -or ($null -ne $transport.env -and $transport.env -isnot [pscustomobject]))
    {
        return
    }

    # Keep registrations that were disabled, scoped, or customized after setup.
    foreach ($key in @('enabled_tools', 'disabled_tools', 'startup_timeout_sec', 'tool_timeout_sec', 'disabled_reason'))
    {
        if ($configuration.PSObject.Properties[$key] -and $null -ne $configuration.$key)
        {
            return [pscustomobject]@{ Customized = $true }
        }
    }
    if (($transport.PSObject.Properties['cwd'] -and $null -ne $transport.cwd) -or
        ($transport.PSObject.Properties['env_vars'] -and $null -ne $transport.env_vars -and @($transport.env_vars).Count -gt 0))
    {
        return [pscustomobject]@{ Customized = $true }
    }

    return [pscustomobject]@{
        Customized = $false
        Command = $transport.command
        Scope = 'user' # The lookup runs outside any project, in the system directory.
        Arguments = $transport.args
        Environment = $transport.env
    }
}

function ConvertFrom-CodexTomlKeyOrString
{
    param([string] $Literal)

    if ($Literal.StartsWith("'''")) { return $Literal.Substring(3, $Literal.Length - 6) }
    if ($Literal.StartsWith('"'))
    {
        # TOML basic strings in Codex's generated entry use JSON-compatible
        # escapes. Unsupported forms cannot establish installer ownership.
        return (('{"value":' + $Literal + '}') | ConvertFrom-Json -ErrorAction Stop).value
    }
    if ($Literal.StartsWith("'")) { return $Literal.Substring(1, $Literal.Length - 2) }
    return $Literal
}

function Get-CodexUserRegistrationStatus
{
    param([psobject] $ExpectedConfiguration)

    $codexDirectory = $env:CODEX_HOME
    if ([string]::IsNullOrWhiteSpace($codexDirectory))
    {
        $codexDirectory = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.codex'
    }
    try
    {
        if (-not [System.IO.Path]::IsPathRooted($codexDirectory)) { return 'unreadable' }
        $configuration = [System.IO.File]::ReadAllText((Join-Path $codexDirectory 'config.toml'))
    }
    catch
    {
        return 'unreadable'
    }

    # mcp get omits settings such as required. Verify the small TOML shape
    # written by mcp add before trusting its JSON projection for ownership.
    # Mask comments and multiline string values so a header in a value never
    # looks like a table. Retain single-line strings for quoted table keys.
    $tokens = @'
(?xs)
(?<multiline> """(?:\\[\s\S]|(?!"{3})[^\\])*"{3,5} | '''(?:(?!'{3})[\s\S])*'{3,5} )
| "(?:\\.|[^"\\\r\n])*"
| '[^'\r\n]*'
| (?<comment>\#[^\r\n]*)
'@
    try
    {
        $configuration = [regex]::Replace($configuration, $tokens, {
            param($token)
            if ($token.Groups['comment'].Success) { return '' }
            if ($token.Groups['multiline'].Success -and $token.Value.IndexOfAny([char[]] @(10, 13)) -ge 0) { return '<multiline>' }
            return $token.Value
        }, [Text.RegularExpressions.RegexOptions]::None, [TimeSpan]::FromSeconds(2))
    }
    catch
    {
        return 'unreadable'
    }

    $targetTable = ''
    $hasCommand = $false
    $hasEnvironment = $false
    $expectedEnvironment = $ExpectedConfiguration.Environment.PSObject.Properties['CSHARPMCP_TOOL_GROUPS']
    $singleLineString = '"(?:\\.|[^"\\])*"|''[^'']*'''
    $stringPattern = "'''(?:(?!'{3}).)*'{3,5}|$singleLineString"
    $keyPattern = "[A-Za-z0-9_-]+|$singleLineString"
    foreach ($rawLine in ($configuration -split '\r?\n'))
    {
        $line = $rawLine.Trim()
        if ($line.Length -eq 0) { continue }
        if ($line -cmatch '^\[(?<array>\[)?[ \t]*(?<key>.+?)[ \t]*\](?(array)\])$')
        {
            $tableKey = $Matches['key']
            $isArrayTable = $Matches.ContainsKey('array')
            if ($tableKey -cnotmatch "^(?:$keyPattern)(?:[ \t]*\.[ \t]*(?:$keyPattern))*$") { continue }

            $targetTable = ''
            try
            {
                $parts = @([regex]::Matches($tableKey, $keyPattern) | ForEach-Object { ConvertFrom-CodexTomlKeyOrString $_.Value })
            }
            catch { return 'unreadable' }
            if ($parts.Count -lt 2 -or $parts[0] -cne 'mcp_servers' -or $parts[1] -cne 'csharp_roslyn') { continue }

            if (-not $isArrayTable -and $parts.Count -eq 2) { $targetTable = 'server' }
            elseif (-not $isArrayTable -and $parts.Count -eq 3 -and $parts[2] -ceq 'env' -and $null -ne $expectedEnvironment)
            {
                $targetTable = 'environment'
            }
            else { return 'changed' }
            continue
        }

        switch ($targetTable)
        {
            'server' {
                if ($hasCommand -or $line -cnotmatch "^command[ \t]*=[ \t]*(?<value>$stringPattern)$") { return 'changed' }
                try { $command = ConvertFrom-CodexTomlKeyOrString $Matches['value'] }
                catch { return 'unreadable' }
                if ($command -ine $ExpectedConfiguration.Command) { return 'changed' }
                $hasCommand = $true
            }
            'environment' {
                if ($hasEnvironment -or $line -cnotmatch "^CSHARPMCP_TOOL_GROUPS[ \t]*=[ \t]*(?<value>$stringPattern)$")
                {
                    return 'changed'
                }
                try { $toolGroups = ConvertFrom-CodexTomlKeyOrString $Matches['value'] }
                catch { return 'unreadable' }
                if ($toolGroups -cne $expectedEnvironment.Value) { return 'changed' }
                $hasEnvironment = $true
            }
        }
    }

    if (-not $hasCommand -or ($null -ne $expectedEnvironment) -ne $hasEnvironment) { return 'unreadable' }
    return 'match'
}

function Get-InstalledServerRegistrationStatus
{
    param(
        [string[]] $Output,
        [psobject] $ExpectedConfiguration,
        [string] $Client
    )

    if ($null -eq $ExpectedConfiguration) { return 'changed' }
    $current = if ($Client -eq 'Codex') { Get-CodexClientConfiguration -Output $Output }
        else { Get-ClaudeClientConfiguration -Output $Output }
    if ($null -eq $current) { return 'unreadable' }
    if ($current.Customized -or $current.Command -ine $ExpectedConfiguration.Command -or
        $current.Scope -ne $ExpectedConfiguration.Scope -or @($current.Arguments).Count -ne 0)
    {
        return 'changed'
    }

    $currentEnvironment = if ($null -ne $current.Environment) { $current.Environment.PSObject.Properties }
    $expectedEnvironment = $ExpectedConfiguration.Environment.PSObject.Properties
    if (@($expectedEnvironment).Count -ne @($currentEnvironment | Where-Object { $null -ne $_ }).Count)
    {
        return 'changed'
    }

    foreach ($entry in $expectedEnvironment)
    {
        $actual = $current.Environment.PSObject.Properties[$entry.Name]
        if ($null -eq $actual -or $actual.Name -cne $entry.Name -or $actual.Value -cne $entry.Value) { return 'changed' }
    }
    if ($Client -eq 'Codex') { return (Get-CodexUserRegistrationStatus -ExpectedConfiguration $ExpectedConfiguration) }
    return 'match'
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
