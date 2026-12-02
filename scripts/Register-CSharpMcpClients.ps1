[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)]
    [string] $ServerPath,

    [ValidateSet('Codex', 'Claude', 'Both')]
    [string] $Client = 'Both',

    [ValidateSet('', 'api', 'architecture', 'api,architecture', 'all')]
    [string] $ToolGroups = '',

    [string] $StatePath,

    [string] $RecoveryPath,

    [switch] $InstallSkills,

    [string] $SkillsUserProfilePath,

    [switch] $RestoreApiCompat
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'CSharpMcpClientRegistration.ps1')

$resolvedServerPath = [System.IO.Path]::GetFullPath($ServerPath)
if (-not (Test-Path -LiteralPath $resolvedServerPath -PathType Leaf))
{
    throw "The installed MCP server does not exist at '$resolvedServerPath'."
}

if ([string]::IsNullOrWhiteSpace($StatePath))
{
    $StatePath = Join-Path (Split-Path -Parent $resolvedServerPath) '..\config\registration-state.json'
}

$resolvedStatePath = [System.IO.Path]::GetFullPath($StatePath)
if ([System.IO.Path]::GetExtension($resolvedServerPath) -ine '.exe')
{
    throw 'ServerPath must identify the installed self-contained .exe, not a DLL, document, or source file.'
}

if ([string]::IsNullOrWhiteSpace($RecoveryPath))
{
    $RecoveryPath = Get-RegistrationRecoveryPath -ServerPath $resolvedServerPath
}
$RecoveryPath = [System.IO.Path]::GetFullPath($RecoveryPath)
if ($RecoveryPath -ieq $resolvedStatePath) { throw 'Registration state and uninstall recovery state must use separate files.' }

$previousState = $null
$clientRegistrations = [ordered]@{}
if (Test-Path -LiteralPath $resolvedStatePath -PathType Leaf)
{
    # Do not destroy ownership evidence if the previous state cannot be read.
    $previousState = Get-Content -LiteralPath $resolvedStatePath -Raw | ConvertFrom-Json
    if ([string]::Equals([string] $previousState.ServerPath, $resolvedServerPath, [StringComparison]::OrdinalIgnoreCase))
    {
        foreach ($registration in $previousState.Registrations)
        {
            if ($registration.Client -in @('Codex', 'Claude'))
            {
                $clientRegistrations[$registration.Client] = $registration
            }
        }
    }
}
$recoveryState = $null
$recoverableRegistrations = [ordered]@{}
if ([System.IO.File]::Exists($RecoveryPath))
{
    try { $recoveryState = Get-Content -LiteralPath $RecoveryPath -Raw | ConvertFrom-Json }
    catch { Write-Warning "Could not read the previous uninstall recovery record at '$RecoveryPath': $($_.Exception.Message)" }
}
if ($null -ne $recoveryState -and $recoveryState.PSObject.Properties['ServerPath'] -and
    $recoveryState.PSObject.Properties['Registrations'] -and [string] $recoveryState.ServerPath -ieq $resolvedServerPath)
{
    foreach ($registration in $recoveryState.Registrations)
    {
        if ($registration.Client -in @('Codex', 'Claude') -and
            ([bool] $registration.InstalledByInstaller -or (Test-PendingClientRegistration -Registration $registration)))
        {
            $recoverableRegistrations[$registration.Client] = $registration
            $previousRegistration = $clientRegistrations[$registration.Client]
            if ($null -eq $previousRegistration -or
                (-not $previousRegistration.InstalledByInstaller -and -not (Test-PendingClientRegistration -Registration $previousRegistration)))
            {
                $clientRegistrations[$registration.Client] = $registration
            }
        }
    }
}
$diagnostics = [System.Collections.Generic.List[object]]::new()
$results = [System.Collections.Generic.List[object]]::new()
$registrationCmdlet = $PSCmdlet

function Save-RegistrationState
{
    param([switch] $AppendHistory)

    $state = [pscustomobject]@{
        ServerPath = $resolvedServerPath
        ToolGroups = $ToolGroups
        AttemptedAt = [DateTimeOffset]::Now
        Registrations = @($results.ToArray()) + @($clientRegistrations.Values)
        Diagnostics = @($diagnostics)
    }
    Write-RegistrationJson -Path $resolvedStatePath -State $state
    if ($AppendHistory)
    {
        Add-Content -LiteralPath "$resolvedStatePath.jsonl" -Value ($state | ConvertTo-Json -Depth 6 -Compress) -Encoding UTF8
    }
}

function Invoke-ExternalCommand
{
    param(
        [Parameter(Mandatory)]
        [System.Management.Automation.CommandInfo] $Command,

        [Parameter(Mandatory)]
        [string[]] $Arguments,

        [switch] $UseUserScope,
        [int] $TimeoutMilliseconds = 20000
    )

    $result = Invoke-ClientCommand -Command $Command -Arguments $Arguments -UseUserScope:$UseUserScope -TimeoutMilliseconds $TimeoutMilliseconds
    if ($result.ExitCode -ne 0)
    {
        $diagnostics.Add([pscustomobject]@{
            At = [DateTimeOffset]::Now
            Command = $Command.Name
            Operation = $Arguments[0..([Math]::Min(2, $Arguments.Length - 1))] -join ' '
            ExitCode = $result.ExitCode
            TimedOut = $result.TimedOut
            Output = $result.Output
        })
    }
    return $result
}

function Get-ClientRegistration
{
    param(
        [System.Management.Automation.CommandInfo] $Command,
        [switch] $VerifyAdd
    )

    $allAttemptsAbsent = $true
    for ($attempt = 1; $attempt -le 3; $attempt++)
    {
        $lookup = Invoke-ExternalCommand -Command $Command -Arguments @('mcp', 'get', 'csharp_roslyn') -UseUserScope
        $absent = Test-ClientRegistrationAbsent -Result $lookup
        if ($lookup.ExitCode -eq 0 -or ($absent -and -not $VerifyAdd))
        {
            return [pscustomobject]@{ Result = $lookup; Absent = $lookup.ExitCode -ne 0 -and $absent }
        }

        $allAttemptsAbsent = $allAttemptsAbsent -and $absent
        if ($attempt -lt 3) { Start-Sleep -Milliseconds (200 * $attempt) }
    }

    return [pscustomobject]@{ Result = $lookup; Absent = $allAttemptsAbsent }
}

function Register-Client
{
    param(
        [Parameter(Mandatory)]
        [ValidateSet('Codex', 'Claude')]
        [string] $ClientName
    )

    $previousRegistration = $clientRegistrations[$ClientName]
    $previouslyOwned = $null -ne $previousRegistration -and $previousRegistration.InstalledByInstaller
    $awaitingVerification = Test-PendingClientRegistration -Registration $previousRegistration
    $commandName = if ($ClientName -eq 'Codex') { 'codex' } else { 'claude' }
    $command = Find-ClientCommand -Name $commandName
    if ($null -eq $command)
    {
        return [pscustomobject]@{
            Client = $ClientName
            CommandFound = $false
            Status = 'client-not-found'
            InstalledByInstaller = $previouslyOwned
            AwaitingVerification = $awaitingVerification
            Details = "$commandName was not found on PATH; registration was skipped."
        }
    }

    $lookup = Get-ClientRegistration -Command $command -VerifyAdd:$awaitingVerification
    $existing = $lookup.Result
    if ($existing.ExitCode -eq 0)
    {
        return [pscustomobject]@{
            Client = $ClientName
            CommandFound = $true
            Status = 'already-configured'
            InstalledByInstaller = ($previouslyOwned -or $awaitingVerification) -and
                (Test-InstalledServerRegistration -Output $existing.Output -ServerPath $resolvedServerPath -Client $ClientName)
            Details = 'An existing csharp_roslyn registration was preserved unchanged.'
        }
    }

    if (-not $lookup.Absent)
    {
        return [pscustomobject]@{
            Client = $ClientName
            CommandFound = $true
            Status = 'discovery-failed'
            InstalledByInstaller = $previouslyOwned
            AwaitingVerification = $awaitingVerification
            Details = "Could not establish whether csharp_roslyn exists after three attempts; registration was preserved. Exit code $($existing.ExitCode): $($existing.Output -join ' ')"
        }
    }

    $arguments = if ($ClientName -eq 'Codex')
    {
        @('mcp', 'add', 'csharp_roslyn')
    }
    else
    {
        @('mcp', 'add', '--transport', 'stdio', '--scope', 'user')
    }

    if (-not [string]::IsNullOrWhiteSpace($ToolGroups))
    {
        $arguments += @('--env', "CSHARPMCP_TOOL_GROUPS=$ToolGroups")
    }

    if ($ClientName -eq 'Claude')
    {
        $arguments += 'csharp_roslyn'
    }

    $arguments += @('--', $resolvedServerPath)
    if (-not $registrationCmdlet.ShouldProcess($ClientName, "Register csharp_roslyn using '$resolvedServerPath'"))
    {
        return [pscustomobject]@{
            Client = $ClientName
            CommandFound = $true
            Status = 'planned'
            InstalledByInstaller = $false
            Details = 'Registration was evaluated in WhatIf mode.'
        }
    }

    # Keep ownership evidence before the external command can change the client's configuration.
    $pending = [pscustomobject]@{
        Client = $ClientName
        CommandFound = $true
        Status = 'verification-pending'
        InstalledByInstaller = $false
        AwaitingVerification = $true
        Details = 'The user-scope lookup found no existing registration. The installer will attempt to add one.'
    }
    $clientRegistrations[$ClientName] = $pending
    Save-RegistrationState

    $registration = Invoke-ExternalCommand -Command $command -Arguments $arguments -UseUserScope
    $verification = Get-ClientRegistration -Command $command -VerifyAdd
    if ($verification.Result.ExitCode -eq 0 -and
        (Test-InstalledServerRegistration -Output $verification.Result.Output -ServerPath $resolvedServerPath -Client $ClientName))
    {
        return [pscustomobject]@{
            Client = $ClientName
            CommandFound = $true
            Status = 'registered'
            InstalledByInstaller = $true
            Details = 'The installer added the csharp_roslyn MCP registration.'
        }
    }

    if ($registration.ExitCode -eq 0 -or -not $verification.Absent -or $registration.TimedOut)
    {
        $pending.Status = 'verification-failed'
        $pending.Details = "Could not verify the installed server path and scope after add exited with code $($registration.ExitCode). The next repair can verify ownership."
        return $pending
    }

    return [pscustomobject]@{
        Client = $ClientName
        CommandFound = $true
        Status = 'registration-failed'
        InstalledByInstaller = $false
        Details = "Registration exited with code $($registration.ExitCode): $($registration.Output -join ' ')"
    }
}

if ($InstallSkills)
{
    $skillInstaller = Join-Path $PSScriptRoot 'Install-RoslynSkills.ps1'
    if (Test-Path -LiteralPath $skillInstaller -PathType Leaf)
    {
        try
        {
            $skillArguments = @{
                Client = 'Both'
                Scope = 'User'
                SkipExisting = $true
                WhatIf = $WhatIfPreference
            }
            if (-not [string]::IsNullOrWhiteSpace($SkillsUserProfilePath))
            {
                $skillArguments.UserProfilePath = $SkillsUserProfilePath
            }

            $skillSummary = @(& $skillInstaller @skillArguments)
            $installedSkillCount = 0
            $preservedSkillCount = 0
            if (-not $WhatIfPreference)
            {
                $installedSkillCount = ($skillSummary | Measure-Object -Property Installed -Sum).Sum
                $preservedSkillCount = ($skillSummary | Measure-Object -Property Preserved -Sum).Sum
            }
            $results.Add([pscustomobject]@{
                Client = 'Skills'
                CommandFound = $true
                Status = if ($WhatIfPreference) { 'planned' } elseif ($installedSkillCount -gt 0) { 'installed' } else { 'already-installed' }
                InstalledByInstaller = -not $WhatIfPreference -and $installedSkillCount -gt 0
                Details = if ($WhatIfPreference) { 'Dual-client skill installation was evaluated in WhatIf mode.' } else { "Installed $installedSkillCount and preserved $preservedSkillCount skills across Codex and Claude Code." }
            })
        }
        catch
        {
            $results.Add([pscustomobject]@{
                Client = 'Skills'
                CommandFound = $true
                Status = 'installation-failed'
                InstalledByInstaller = $false
                Details = $_.Exception.Message
            })
        }
    }
    else
    {
        $results.Add([pscustomobject]@{
            Client = 'Skills'
            CommandFound = $false
            Status = 'installer-not-found'
            InstalledByInstaller = $false
            Details = "The packaged skill installer was not found at '$skillInstaller'."
        })
    }
}

if ($RestoreApiCompat)
{
    $dotnet = Find-ClientCommand -Name 'dotnet'
    $manifestPath = Join-Path (Split-Path -Parent $resolvedServerPath) '.config\dotnet-tools.json'
    if ($null -ne $dotnet -and (Test-Path -LiteralPath $manifestPath -PathType Leaf))
    {
        if ($registrationCmdlet.ShouldProcess('ApiCompat', "Restore the optional tool manifest '$manifestPath'"))
        {
            $restore = Invoke-ExternalCommand -Command $dotnet -Arguments @('tool', 'restore', '--tool-manifest', $manifestPath) -TimeoutMilliseconds 120000
            $results.Add([pscustomobject]@{
                Client = 'ApiCompat'
                CommandFound = $true
                Status = if ($restore.ExitCode -eq 0) { 'restored' } else { 'restore-failed' }
                InstalledByInstaller = $restore.ExitCode -eq 0
                Details = if ($restore.ExitCode -eq 0) { 'The optional Microsoft ApiCompat tool was restored.' } else { $restore.Output -join ' ' }
            })
        }
    }
    else
    {
        $results.Add([pscustomobject]@{
            Client = 'ApiCompat'
            CommandFound = $null -ne $dotnet
            Status = 'restore-skipped'
            InstalledByInstaller = $false
            Details = 'dotnet or the packaged ApiCompat manifest was unavailable. Default MCP tools are unaffected.'
        })
    }
}

if ($Client -in @('Codex', 'Both'))
{
    $clientRegistrations['Codex'] = Register-Client -ClientName Codex
}

if ($Client -in @('Claude', 'Both'))
{
    $clientRegistrations['Claude'] = Register-Client -ClientName Claude
}

if ($registrationCmdlet.ShouldProcess($resolvedStatePath, 'Write MCP client registration state'))
{
    Save-RegistrationState -AppendHistory

    $hasRecoveredRegistration = $false
    foreach ($name in @($recoverableRegistrations.Keys))
    {
        if ($Client -in @('Both', $name) -and $clientRegistrations[$name].Status -in @('already-configured', 'registered'))
        {
            $recoverableRegistrations.Remove($name)
            $hasRecoveredRegistration = $true
        }
    }
    if ($hasRecoveredRegistration)
    {
        if ($recoverableRegistrations.Count -eq 0) { [System.IO.File]::Delete($RecoveryPath) }
        else
        {
            $recoveryState.Registrations = @($recoverableRegistrations.Values)
            Write-RegistrationJson -Path $RecoveryPath -State $recoveryState
        }
    }
}

foreach ($result in @($results.ToArray()) + @($clientRegistrations.Values))
{
    Write-Host "$($result.Client): $($result.Status) - $($result.Details)"
}

# Client discovery or registration failure is deliberately non-fatal to the installer; the state file preserves exact outcomes for repair.
exit 0
