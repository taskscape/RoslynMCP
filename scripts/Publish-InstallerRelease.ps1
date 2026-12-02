[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Determine', 'Publish', 'RepairChecksum')]
    [string] $Operation,

    [Parameter(Mandatory)]
    [ValidatePattern('^v\d+\.\d+\.\d+$')]
    [string] $Tag,

    [Parameter(Mandatory)]
    [string] $Repository,

    [Parameter(Mandatory)]
    [string] $Revision,

    [string] $Installer,

    [string] $Checksum
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

$version = $Tag.Substring(1)
$installerName = "CSharpMCP-$version-win-x64-Setup.exe"
$checksumName = "$installerName.sha256"

function Invoke-ReleaseCommand
{
    param([string[]] $Arguments, [switch] $AllowAbsent)

    $ErrorActionPreference = 'Continue'
    $output = @(& gh release @Arguments --repo $Repository 2>&1) -join "`n"
    $exitCode = $LASTEXITCODE
    if ($exitCode -eq 0) { return $output }
    if ($AllowAbsent -and $output.Trim() -eq 'release not found') { return $null }

    throw "gh release $($Arguments[0]) for $Tag failed (exit $exitCode): $output"
}

function Get-Release
{
    param([switch] $AllowAbsent)

    $output = Invoke-ReleaseCommand -Arguments @('view', $Tag, '--json', 'isDraft,targetCommitish,assets') -AllowAbsent:$AllowAbsent
    if ($null -eq $output) { return $null }
    return $output | ConvertFrom-Json
}

function Get-UploadedAsset
{
    param([psobject] $Release, [string] $Name)

    return $Release.assets | Where-Object { $_.name -ceq $Name -and $_.state -eq 'uploaded' -and $_.size -gt 0 } |
        Select-Object -First 1
}

function Test-ReleaseTag
{
    param([psobject] $Release)

    git show-ref --verify --quiet "refs/tags/$Tag"
    if ($LASTEXITCODE -eq 0)
    {
        $tagCommit = git rev-parse --verify "refs/tags/${Tag}^{commit}"
        if ($LASTEXITCODE -ne 0)
        {
            throw "Could not resolve tag $Tag to a commit."
        }
        if ($tagCommit.Trim() -ne $Revision)
        {
            throw "Tag $Tag points to $tagCommit instead of release revision $Revision."
        }
        return $true
    }

    if ($LASTEXITCODE -ne 1)
    {
        throw "Could not read tag $Tag (git exit $LASTEXITCODE)."
    }
    if ($null -ne $Release -and $Release.targetCommitish -ne $Revision)
    {
        throw "Draft release $Tag targets $($Release.targetCommitish) instead of release revision $Revision."
    }
    return $false
}

function Assert-ReleaseAssets
{
    param([psobject] $Release, [System.IO.FileInfo[]] $Files)

    foreach ($file in $Files)
    {
        $asset = Get-UploadedAsset -Release $Release -Name $file.Name
        if ($null -eq $asset -or $asset.size -ne $file.Length)
        {
            throw "Release $Tag is missing a complete upload of '$($file.Name)'."
        }
        $digest = $asset.PSObject.Properties['digest']
        if ($null -ne $digest -and $digest.Value -and
            $digest.Value -ne "sha256:$((Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash)")
        {
            throw "Release $Tag has the wrong SHA-256 for '$($file.Name)'."
        }
    }
}

$release = Get-Release -AllowAbsent
if ($Operation -eq 'Determine')
{
    if ($null -eq $release -or $release.isDraft)
    {
        $null = Test-ReleaseTag -Release $release
        $state = if ($null -eq $release) { 'create' } else { 'resume' }
    }
    elseif ($null -eq (Get-UploadedAsset -Release $release -Name $installerName))
    {
        throw "Published release $Tag is missing '$installerName'. Restore its original verified installer or publish a new version."
    }
    elseif ($null -eq (Get-UploadedAsset -Release $release -Name $checksumName))
    {
        if (-not (Test-ReleaseTag -Release $release)) { throw "Published release $Tag has no corresponding Git tag." }
        $state = 'repair-checksum'
    }
    else
    {
        $state = 'skip'
    }

    $global:LASTEXITCODE = 0
    return $state
}

if ($Operation -eq 'RepairChecksum')
{
    if ($null -eq $release -or $release.isDraft -or -not (Test-ReleaseTag -Release $release))
    {
        throw "Checksum repair requires an existing published release and matching tag for $Tag."
    }
    $installerAsset = Get-UploadedAsset -Release $release -Name $installerName
    if ($null -eq $installerAsset) { throw "Published release $Tag has no installer to checksum." }
    if ($null -ne (Get-UploadedAsset -Release $release -Name $checksumName)) { return }

    $directory = [System.IO.Directory]::CreateDirectory((Join-Path ([System.IO.Path]::GetTempPath()) "CSharpMCP-Checksum-$([guid]::NewGuid().ToString('N'))"))
    $downloadPath = Join-Path $directory.FullName $installerName
    $manifestPath = Join-Path $directory.FullName $checksumName
    try
    {
        $digest = $installerAsset.PSObject.Properties['digest']
        if ($null -ne $digest -and $digest.Value -match '^sha256:([a-f0-9]{64})$')
        {
            $hash = $Matches[1]
        }
        else
        {
            $null = Invoke-ReleaseCommand -Arguments @('download', $Tag, '--pattern', $installerName, '--dir', $directory.FullName)
            $hash = (Get-FileHash -LiteralPath $downloadPath -Algorithm SHA256).Hash
        }

        "$($hash.ToLowerInvariant())  $installerName" | Set-Content -LiteralPath $manifestPath -Encoding ascii
        $null = Invoke-ReleaseCommand -Arguments @('upload', $Tag, $manifestPath, '--clobber')
        Assert-ReleaseAssets -Release (Get-Release) -Files @(Get-Item -LiteralPath $manifestPath)
        Write-Host "Restored '$checksumName' from the published installer in $Tag."
    }
    finally
    {
        [System.IO.File]::Delete($manifestPath)
        [System.IO.File]::Delete($downloadPath)
        $directory.Delete()
    }
    return
}

if ($null -ne $release -and -not $release.isDraft)
{
    throw "Release $Tag was published after the release gate. Rerun to check its assets."
}

$files = @(Get-Item -LiteralPath $Installer, $Checksum)
if ($files[0].Name -cne $installerName -or $files[1].Name -cne $checksumName -or
    $files[0].Length -eq 0 -or $files[1].Length -eq 0)
{
    throw "Expected a verified installer '$installerName' and its SHA-256 manifest."
}

$installerHash = (Get-FileHash -LiteralPath $files[0].FullName -Algorithm SHA256).Hash
$manifest = Get-Content -LiteralPath $files[1].FullName -Raw
if ($manifest -notmatch '\A(?<digest>[0-9a-f]{64}) [ *](?<filename>[^\r\n]+)(?:\r?\n)?\z' -or
    $Matches.digest -ine $installerHash -or $Matches.filename -cne $installerName)
{
    throw "The SHA-256 manifest '$checksumName' must contain the installer digest and filename."
}

$tagExists = Test-ReleaseTag -Release $release
if ($null -eq $release)
{
    $target = if ($tagExists) { @('--verify-tag') } else { @('--target', $Revision) }
    $null = Invoke-ReleaseCommand -Arguments (@('create', $Tag, '--draft', '--generate-notes', '--title', "CSharpMCP $version") + $target)
}

$null = Invoke-ReleaseCommand -Arguments @('upload', $Tag, $files[0].FullName, $files[1].FullName, '--clobber')
$draft = Get-Release
if (-not $draft.isDraft) { throw "Release $Tag stopped being a draft before its uploads were verified." }
Assert-ReleaseAssets -Release $draft -Files $files

$null = Invoke-ReleaseCommand -Arguments @('edit', $Tag, '--draft=false')
$published = Get-Release
if ($published.isDraft) { throw "Release $Tag is still a draft." }
Assert-ReleaseAssets -Release $published -Files $files
Write-Host "Published and verified release $Tag."
