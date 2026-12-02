[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)]
    [string] $ServerPath,

    [ValidateSet('Codex', 'Claude', 'Both')]
    [string] $Client = 'Both',

    [ValidateSet('', 'api', 'architecture', 'api,architecture', 'all')]
    [string] $ToolGroups = '',

    [string] $StatePath,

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
    $stateDirectory = Split-Path -Parent $resolvedStatePath
    New-Item -ItemType Directory -Force -Path $stateDirectory | Out-Null
    $temporaryStatePath = "$resolvedStatePath.$([guid]::NewGuid().ToString('N')).tmp"
    try
    {
        $state | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $temporaryStatePath -Encoding UTF8
        # Setup uses Windows PowerShell 5.1 / .NET Framework, which has no overwrite Move overload.
        if (Test-Path -LiteralPath $resolvedStatePath -PathType Leaf)
        {
            [System.IO.File]::Replace($temporaryStatePath, $resolvedStatePath, [NullString]::Value)
        }
        else
        {
            [System.IO.File]::Move($temporaryStatePath, $resolvedStatePath)
        }
    }
    finally
    {
        if (Test-Path -LiteralPath $temporaryStatePath) { Remove-Item -LiteralPath $temporaryStatePath -Force }
    }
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

        [switch] $UseUserScope
    )

    $result = Invoke-ClientCommand -Command $Command -Arguments $Arguments -UseUserScope:$UseUserScope
    if ($result.ExitCode -ne 0)
    {
        $diagnostics.Add([pscustomobject]@{
            At = [DateTimeOffset]::Now
            Command = $Command.Name
            Operation = $Arguments[0..([Math]::Min(2, $Arguments.Length - 1))] -join ' '
            ExitCode = $result.ExitCode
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
        $absent = ($lookup.Output -join "`n") -match '(?im)^\s*(?:Error:\s*)?(?:No MCP server named [''" ]*csharp_roslyn[''" ]* found\.?|No MCP server found with name:?[ ''"]*csharp_roslyn[''" ]*\.?)\s*$'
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

    $registration = Invoke-ExternalCommand -Command $command -Arguments $arguments -UseUserScope
    if ($registration.ExitCode -eq 0)
    {
        $pending = [pscustomobject]@{
            Client = $ClientName
            CommandFound = $true
            Status = 'verification-pending'
            InstalledByInstaller = $false
            AwaitingVerification = $true
            Details = 'The add command succeeded. Read-back has yet to confirm the installed server and scope.'
        }
        $clientRegistrations[$ClientName] = $pending
        Save-RegistrationState

        $verification = Get-ClientRegistration -Command $command -VerifyAdd
        if ($verification.Result.ExitCode -ne 0 -or
            -not (Test-InstalledServerRegistration -Output $verification.Result.Output -ServerPath $resolvedServerPath -Client $ClientName))
        {
            $pending.Status = 'verification-failed'
            $pending.Details = 'The add command succeeded but the installed server path and scope could not be verified. The next repair can verify ownership.'
            return $pending
        }

        return [pscustomobject]@{
            Client = $ClientName
            CommandFound = $true
            Status = 'registered'
            InstalledByInstaller = $true
            Details = 'The installer added the csharp_roslyn MCP registration.'
        }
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
            $restore = Invoke-ExternalCommand -Command $dotnet -Arguments @('tool', 'restore', '--tool-manifest', $manifestPath)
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
}

foreach ($result in @($results.ToArray()) + @($clientRegistrations.Values))
{
    Write-Host "$($result.Client): $($result.Status) - $($result.Details)"
}

# Client discovery or registration failure is deliberately non-fatal to the installer; the state file preserves exact outcomes for repair.
exit 0
