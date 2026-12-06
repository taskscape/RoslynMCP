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

$unregistrationCmdlet = $PSCmdlet

function Remove-OwnedRegistration
{
    param([string] $Client, [psobject] $ExpectedConfiguration)

    if ($null -eq $ExpectedConfiguration)
    {
        Write-Host "${Client}: preserved the legacy registration because its original settings were never recorded."
        return
    }

    $commandName = if ($Client -eq 'Codex') { 'codex' } else { 'claude' }
    $lookupArguments = @(Get-ClientRegistrationArguments -Client $Client)
    $command = $null
    foreach ($candidate in (Get-ClientCommands -Name $commandName))
    {
        $command = $candidate
        $lookup = Invoke-ClientCommand -Command $command -Arguments $lookupArguments -UseUserScope
        if (-not $lookup.LaunchFailed) { break }
    }
    if ($null -eq $command)
    {
        return "$commandName was not found on PATH or in its default Windows installation locations."
    }

    for ($attempt = 1; $attempt -le 3; $attempt++)
    {
        if ($attempt -gt 1) { $lookup = Invoke-ClientCommand -Command $command -Arguments $lookupArguments -UseUserScope }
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
                return 'Removal was skipped.'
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

$registrationLock = Enter-ClientRegistrationLock
try
{
    $resolvedStatePath = [System.IO.Path]::GetFullPath($StatePath)
    if (-not (Test-Path -LiteralPath $resolvedStatePath -PathType Leaf))
    {
        Write-Host 'No installer registration state exists; no MCP client registrations will be removed.'
        exit 0
    }

    $state = Get-Content -LiteralPath $resolvedStatePath -Raw | ConvertFrom-Json
    $serverPath = [System.IO.Path]::GetFullPath([string] $state.ServerPath)
    if ([string]::IsNullOrWhiteSpace($RecoveryPath))
    {
        $RecoveryPath = Get-RegistrationRecoveryPath -ServerPath $serverPath
    }
    $RecoveryPath = [System.IO.Path]::GetFullPath($RecoveryPath)
    $isRecoveryRetry = $resolvedStatePath -ieq $RecoveryPath

    $recoveryState = $null
    $canUpdateRecovery = $true
    if (-not $isRecoveryRetry -and [System.IO.File]::Exists($RecoveryPath))
    {
        $canUpdateRecovery = $false
        try
        {
            $previousRecovery = Get-Content -LiteralPath $RecoveryPath -Raw | ConvertFrom-Json
            if ($null -ne $previousRecovery -and $previousRecovery.PSObject.Properties['ServerPath'] -and
                $previousRecovery.PSObject.Properties['Registrations'] -and [string] $previousRecovery.ServerPath -ieq $serverPath)
            {
                $recoveryState = $previousRecovery
                $canUpdateRecovery = $true
            }
        }
        catch { Write-Warning "Could not read the previous uninstall recovery record at '$RecoveryPath': $($_.Exception.Message)" }
    }

    # A repair may have copied an ownership record from recovery into active state.
    # Attempt cleanup once per client and keep recovery-only clients in the retry set.
    $ownedRegistrations = [ordered]@{}
    foreach ($record in @($recoveryState, $state))
    {
        if ($null -eq $record) { continue }
        foreach ($registration in $record.Registrations)
        {
            if ($registration.Client -in @('Codex', 'Claude') -and
                ([bool] $registration.InstalledByInstaller -or (Test-PendingClientRegistration -Registration $registration)))
            {
                $ownedRegistrations[$registration.Client] = $registration
            }
        }
    }

    $unresolved = @(
        foreach ($registration in $ownedRegistrations.Values)
        {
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
            if (-not $canUpdateRecovery)
            {
                throw "Could not update the existing uninstall recovery record at '$RecoveryPath'. The installer state was retained at '$resolvedStatePath'."
            }
            Write-RegistrationJson -Path $RecoveryPath -State ([pscustomobject]@{
                ServerPath = $serverPath
                AttemptedAt = [DateTimeOffset]::Now
                Registrations = $unresolved
            })
            if ($RemoveInstallerState -and -not $isRecoveryRetry)
            {
                [System.IO.File]::Delete($resolvedStatePath)
            }
            Write-Warning "Client cleanup remains pending. After restoring the client CLI, run Unregister-CSharpMcpClients.ps1 from a source checkout or current installation with -StatePath '$RecoveryPath'."
            exit 1
        }
    }
    else
    {
        if (($isRecoveryRetry -or $null -ne $recoveryState) -and $PSCmdlet.ShouldProcess($RecoveryPath, 'Remove completed client cleanup state'))
        {
            [System.IO.File]::Delete($RecoveryPath)
        }
        if ($RemoveInstallerState -and -not $isRecoveryRetry -and $PSCmdlet.ShouldProcess($resolvedStatePath, 'Remove installer registration state'))
        {
            [System.IO.File]::Delete($resolvedStatePath)
        }
    }
}
finally
{
    Exit-ClientRegistrationLock -Mutex $registrationLock
}

# Installed skills are intentionally retained because users may have modified or referenced them after installation.
exit 0
