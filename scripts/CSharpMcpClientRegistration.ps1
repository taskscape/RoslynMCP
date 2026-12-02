function Find-ClientCommand
{
    param([Parameter(Mandatory)][string] $Name)

    return Get-Command -Name $Name -All -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandType -in @('Application', 'ExternalScript') } |
        Select-Object -First 1
}

function Invoke-ClientCommand
{
    param(
        [System.Management.Automation.CommandInfo] $Command,
        [string[]] $Arguments,
        [switch] $UseUserScope
    )

    $ErrorActionPreference = 'Continue'
    $PSNativeCommandUseErrorActionPreference = $false
    if ($UseUserScope)
    {
        # Codex reads project settings from its working directory but writes to user settings.
        # Use the Windows system directory to exclude a calling project's configuration.
        Push-Location -LiteralPath ([Environment]::GetFolderPath('System'))
    }

    try
    {
        $global:LASTEXITCODE = 0
        $commandOutput = @(& $Command.Source @Arguments 2>&1)
        $commandSucceeded = $?
        $exitCode = if ($commandSucceeded) { $LASTEXITCODE } elseif ($LASTEXITCODE -ne 0) { $LASTEXITCODE } else { 1 }
    }
    catch
    {
        $commandOutput = @($_.Exception.Message)
        $exitCode = -1
    }
    finally
    {
        if ($UseUserScope) { Pop-Location }
    }

    return [pscustomobject]@{
        ExitCode = $exitCode
        Output = @($commandOutput | ForEach-Object { $_.ToString() })
    }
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
