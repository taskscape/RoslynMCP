[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)]
    [string] $StatePath,

    [string] $RecoveryPath,

    [switch] $RemoveInstallerState
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'CSharpMcpClientRegistration.ps1')

if (-not (Test-Path -LiteralPath $StatePath -PathType Leaf))
{
    Write-Host 'No installer registration state exists; no MCP client registrations will be removed.'
    exit 0
}

$state = Get-Content -LiteralPath $StatePath -Raw | ConvertFrom-Json
$serverPath = [System.IO.Path]::GetFullPath([string] $state.ServerPath)
$unregistrationCmdlet = $PSCmdlet

if ([string]::IsNullOrWhiteSpace($RecoveryPath))
{
    $RecoveryPath = Get-RegistrationRecoveryPath -ServerPath $serverPath
}
$RecoveryPath = [System.IO.Path]::GetFullPath($RecoveryPath)
$resolvedStatePath = [System.IO.Path]::GetFullPath($StatePath)

function Remove-OwnedRegistration
{
    param([string] $Client, [psobject] $ExpectedConfiguration)

    if ($null -eq $ExpectedConfiguration)
    {
        Write-Host "${Client}: preserved the legacy registration because its original settings were never recorded."
        return
    }

    $commandName = if ($Client -eq 'Codex') { 'codex' } else { 'claude' }
    $command = Find-ClientCommand -Name $commandName
    if ($null -eq $command)
    {
        return "$commandName is unavailable on PATH."
    }

    $lookupArguments = @(Get-ClientRegistrationArguments -Client $Client)
    for ($attempt = 1; $attempt -le 3; $attempt++)
    {
        $lookup = Invoke-ClientCommand -Command $command -Arguments $lookupArguments -UseUserScope
        if (Test-ClientRegistrationAbsent -Result $lookup) { return }
        if ($lookup.ExitCode -ne 0)
        {
            $failure = "Lookup exited with code $($lookup.ExitCode): $($lookup.Output -join ' ')"
        }
        else
        {
            $ownership = Get-InstalledServerRegistrationStatus -Output $lookup.StandardOutput -ExpectedConfiguration $ExpectedConfiguration -Client $Client
            if ($ownership -eq 'unreadable')
            {
                $failure = 'Client configuration could not be read to verify installer ownership.'
            }
            elseif ($ownership -eq 'changed')
            {
                Write-Host "${Client}: preserved the registration because its current settings differ from the installer configuration."
                return
            }
            elseif (-not $unregistrationCmdlet.ShouldProcess($Client, 'Remove installer-owned csharp_roslyn registration'))
            {
                return
            }
            else
            {
                $arguments = @('mcp', 'remove', 'csharp_roslyn')
                if ($Client -eq 'Claude') { $arguments += @('--scope', 'user') }
                $removal = Invoke-ClientCommand -Command $command -Arguments $arguments -UseUserScope
                if ($removal.ExitCode -eq 0)
                {
                    Write-Host "${Client}: removed installer-owned csharp_roslyn registration."
                    return
                }
                $failure = "Removal exited with code $($removal.ExitCode): $($removal.Output -join ' ')"
            }
        }

        if ($attempt -lt 3) { Start-Sleep -Milliseconds (200 * $attempt) }
    }
    return $failure
}

$unresolved = @(
    foreach ($registration in @($state.Registrations))
    {
        if ($registration.Client -notin @('Codex', 'Claude') -or
            (-not [bool] $registration.InstalledByInstaller -and -not (Test-PendingClientRegistration -Registration $registration)))
        {
            continue
        }

        $expectedConfiguration = Get-InstallerClientConfiguration -Registration $registration
        $failure = Remove-OwnedRegistration -Client $registration.Client -ExpectedConfiguration $expectedConfiguration
        if ($failure)
        {
            [pscustomobject]@{
                Client = $registration.Client
                Status = 'cleanup-pending'
                InstalledByInstaller = [bool] $registration.InstalledByInstaller
                AwaitingVerification = Test-PendingClientRegistration -Registration $registration
                ExpectedConfiguration = $expectedConfiguration
                Details = $failure
            }
        }
    }
)

if ($unresolved.Count -gt 0)
{
    if ($PSCmdlet.ShouldProcess($RecoveryPath, 'Retain unresolved client cleanup state'))
    {
        Write-RegistrationJson -Path $RecoveryPath -State ([pscustomobject]@{
            ServerPath = $serverPath
            AttemptedAt = [DateTimeOffset]::Now
            Registrations = $unresolved
        })
        if ($RemoveInstallerState -and $resolvedStatePath -ine $RecoveryPath)
        {
            [System.IO.File]::Delete($resolvedStatePath)
        }
        Write-Warning "Client cleanup remains pending. After restoring the client CLI, run Unregister-CSharpMcpClients.ps1 from a source checkout or current installation with -StatePath '$RecoveryPath'."
        exit 1
    }
}
elseif (($RemoveInstallerState -or $resolvedStatePath -ieq $RecoveryPath) -and
    $PSCmdlet.ShouldProcess($resolvedStatePath, 'Remove completed client cleanup state'))
{
    [System.IO.File]::Delete($resolvedStatePath)
}

# Installed skills are intentionally retained because users may have modified or referenced them after installation.
exit 0
