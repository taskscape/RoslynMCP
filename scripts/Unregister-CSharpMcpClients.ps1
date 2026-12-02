[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)]
    [string] $StatePath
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

foreach ($registration in @($state.Registrations))
{
    if ($registration.Client -notin @('Codex', 'Claude') -or
        (-not [bool] $registration.InstalledByInstaller -and -not (Test-PendingClientRegistration -Registration $registration)))
    {
        continue
    }

    $commandName = if ($registration.Client -eq 'Codex') { 'codex' } else { 'claude' }
    $command = Find-ClientCommand -Name $commandName
    if ($null -eq $command)
    {
        Write-Host "$($registration.Client): client command is unavailable; registration was preserved."
        continue
    }

    $lookup = Invoke-ClientCommand -Command $command -Arguments @('mcp', 'get', 'csharp_roslyn') -UseUserScope
    if ($lookup.ExitCode -ne 0 -or
        -not (Test-InstalledServerRegistration -Output $lookup.Output -ServerPath $serverPath -Client $registration.Client))
    {
        Write-Host "$($registration.Client): the installed server could not be verified in user scope. The registration was preserved."
        continue
    }

    if ($PSCmdlet.ShouldProcess($registration.Client, 'Remove installer-owned csharp_roslyn registration'))
    {
        $arguments = @('mcp', 'remove', 'csharp_roslyn')
        if ($registration.Client -eq 'Claude') { $arguments += @('--scope', 'user') }
        $removal = Invoke-ClientCommand -Command $command -Arguments $arguments -UseUserScope
        if ($removal.ExitCode -eq 0)
        {
            Write-Host "$($registration.Client): removed installer-owned csharp_roslyn registration."
        }
        else
        {
            Write-Warning "$($registration.Client): registration removal failed with exit code $($removal.ExitCode): $($removal.Output -join ' ')"
        }
    }
}

# Installed skills are intentionally retained because users may have modified or referenced them after installation.
exit 0
