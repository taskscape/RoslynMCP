[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repositoryRoot = Split-Path -Parent $PSScriptRoot
$versionPath = Join-Path $repositoryRoot 'VERSION'
$workflowPath = Join-Path $repositoryRoot '.github\workflows\publish-installer.yml'
$publishScriptPath = Join-Path $PSScriptRoot 'Publish-InstallerRelease.ps1'
$buildScriptPath = Join-Path $repositoryRoot 'scripts\Build-Installer.ps1'
$packageTestPath = Join-Path $repositoryRoot 'scripts\Test-InstallerPackage.ps1'

foreach ($requiredPath in @($versionPath, $workflowPath, $publishScriptPath, $buildScriptPath, $packageTestPath))
{
    if (-not (Test-Path -LiteralPath $requiredPath -PathType Leaf))
    {
        throw "Release workflow asset '$requiredPath' is missing."
    }
}

$version = (Get-Content -LiteralPath $versionPath -Raw).Trim()
if ($version -notmatch '^\d+\.\d+\.\d+$')
{
    throw "VERSION '$version' is not a stable three-component release version."
}

$workflow = Get-Content -LiteralPath $workflowPath -Raw
$triggers = [regex]::Match($workflow, '(?ms)^on:\r?\n(?<body>.*?)(?=^\S|\z)').Groups['body'].Value
$jobs = [regex]::Match($workflow, '(?ms)^jobs:\r?\n(?<body>.*?)(?=^\S|\z)').Groups['body'].Value
$verifyJob = [regex]::Match($jobs, '(?ms)^  verify:\r?\n(?<body>.*?)(?=^  \S|\z)').Groups['body'].Value
$releaseJob = [regex]::Match($jobs, '(?ms)^  release:\r?\n(?<body>.*?)(?=^  \S|\z)').Groups['body'].Value
$resolveVersion = [regex]::Match($verifyJob, '(?ms)^        id: version\r?\n(?<body>.*?)(?=^      -|\z)').Groups['body'].Value

if ($triggers -notmatch '(?m)^  push:\r?\n    branches:\r?\n      - main\r?$' -or
    !$triggers.Contains("      - 'v[0-9]+.[0-9]+.[0-9]+'") -or
    $triggers -notmatch '(?m)^  pull_request:\r?$' -or
    $triggers -notmatch '(?m)^  workflow_dispatch:\r?\n    inputs:\r?\n      release_tag:\r?$' -or
    $triggers -match '(?m)^\s+(?:paths|paths-ignore):')
{
    throw 'Verification must run on pushes to main, pushes of stable version tags, pull requests, and manual release requests.'
}

if ($workflow -match '(?m)^concurrency:' -or
    $workflow -notmatch '(?m)^permissions:\r?\n  contents: read\r?$' -or
    $verifyJob -match '(?m)^    (?:if|needs|concurrency):' -or
    $verifyJob -notmatch '(?m)^        run: \./scripts/Test-CSharpMcp\.ps1\r?$' -or
    $verifyJob -notmatch '(?m)^        run: \./scripts/Build-Installer\.ps1 -Version \$env:RELEASE_VERSION -SkipTests\r?$' -or
    $verifyJob -match '(?m)\s-SkipInstallerSmokeTest\b' -or
    $verifyJob -match '(?m)^\s+contents: write\r?$')
{
    throw 'Verification must run the full suite and the installer smoke test independently of release state and write permissions.'
}

if ($releaseJob -notmatch '(?m)^    needs: verify\r?$' -or
    !$resolveVersion.Contains("if: (github.event_name == 'push' && github.ref_type == 'tag' && github.event.created) || (github.event_name == 'workflow_dispatch' && github.ref == 'refs/heads/main')") -or
    !$resolveVersion.Contains("github.ref_name || inputs.release_tag") -or
    !$verifyJob.Contains("format('refs/tags/{0}', inputs.release_tag)") -or
    !$releaseJob.Contains("if: needs.verify.outputs.tag != ''") -or
    !$releaseJob.Contains('ref: ${{ needs.verify.outputs.revision }}') -or
    !$releaseJob.Contains('group: csharpmcp-release-${{ needs.verify.outputs.tag }}') -or
    !$releaseJob.Contains('git rev-parse --verify "refs/tags/${env:RELEASE_TAG}^{commit}"') -or
    $releaseJob -notmatch '(?m)^        run: \./scripts/Build-Installer\.ps1 -Version \$env:RELEASE_VERSION -SkipTests\r?$' -or
    $releaseJob -match '(?m)\s-SkipInstallerSmokeTest\b')
{
    throw 'Publishing must depend on verification of the same tagged commit, serialize by tag, and keep the installer smoke test.'
}

$requiredWorkflowEvidence = @(
    'branches:',
    '- main',
    'permissions:',
    'contents: write',
    'runs-on: windows-2025',
    'actions/checkout@v6',
    'actions/setup-dotnet@v5',
    'global-json-file: global.json',
    './scripts/Build-Installer.ps1 -Version',
    'Get-FileHash',
    './scripts/Publish-InstallerRelease.ps1 -Operation Determine',
    './scripts/Publish-InstallerRelease.ps1 -Operation Publish',
    './scripts/Publish-InstallerRelease.ps1 -Operation RepairChecksum'
)

foreach ($evidence in $requiredWorkflowEvidence)
{
    if ($workflow.IndexOf($evidence, [StringComparison]::Ordinal) -lt 0)
    {
        throw "Release workflow is missing required evidence '$evidence'."
    }
}

$buildScript = Get-Content -LiteralPath $buildScriptPath -Raw
$packageTest = Get-Content -LiteralPath $packageTestPath -Raw
if ($buildScript.IndexOf("Join-Path `$repositoryRoot 'VERSION'", [StringComparison]::Ordinal) -lt 0)
{
    throw 'Build-Installer.ps1 does not default to the repository VERSION file.'
}

if ($packageTest.IndexOf("Join-Path `$repositoryRoot 'VERSION'", [StringComparison]::Ordinal) -lt 0)
{
    throw 'Test-InstallerPackage.ps1 does not derive its default artifact name from VERSION.'
}

$version = if ($version -eq '9.8.7') { '9.8.6' } else { '9.8.7' }
$tag = "v$version"
$revision = '01a4b854bf103f005bf7ff5f15a0d03848872904'
$installerName = "CSharpMCP-$version-win-x64-Setup.exe"
$checksumName = "$installerName.sha256"
$fixture = @{
    Release = $null
    TagCommit = $null
    UploadResult = 'complete'
    LastManifest = ''
    Calls = [System.Collections.Generic.List[string]]::new()
}

function git
{
    $global:LASTEXITCODE = 0
    switch ($args[0])
    {
        'show-ref' {
            if ($args[3] -cne "refs/tags/$tag") { throw 'The tag lookup must use a full ref.' }
            if ($null -eq $fixture.TagCommit) { $global:LASTEXITCODE = 1 }
        }
        'rev-parse' {
            if ($args[2] -ceq 'HEAD') { return $revision }
            if ($args[2] -cne "refs/tags/${tag}^{commit}") { throw 'The tag must be peeled to a commit.' }
            return $fixture.TagCommit
        }
        default { throw "Unexpected git call: $args" }
    }
}

function gh
{
    if ($args[0] -ne 'release' -or $args[2] -ne $tag -or $args[-1] -ne 'fixture/local')
    {
        throw "Unexpected gh call: $args"
    }
    $global:LASTEXITCODE = 0
    $operation = $args[1]
    $fixture.Calls.Add($operation)
    switch ($operation)
    {
        'view' {
            if ($null -eq $fixture.Release)
            {
                $global:LASTEXITCODE = 1
                return 'release not found'
            }
            return $fixture.Release | ConvertTo-Json -Depth 5 -Compress
        }
        'create' {
            $fixture.Release = [pscustomobject]@{
                isDraft = $true
                targetCommitish = $revision
                assets = @()
            }
        }
        'upload' {
            foreach ($path in @($args[3..($args.Count - 1)] | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf }))
            {
                $file = Get-Item -LiteralPath $path
                if ($file.Name -ceq $checksumName)
                {
                    if ($fixture.UploadResult -eq 'fail-checksum')
                    {
                        $global:LASTEXITCODE = 1
                        return 'checksum upload failed'
                    }
                    if ($fixture.UploadResult -eq 'missing-checksum') { continue }
                    $fixture.LastManifest = Get-Content -LiteralPath $file.FullName -Raw
                }
                $asset = [pscustomobject]@{
                    name = $file.Name
                    state = 'uploaded'
                    size = $file.Length
                    digest = "sha256:$((Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant())"
                }
                $fixture.Release.assets = @($fixture.Release.assets | Where-Object name -cne $file.Name) + $asset
            }
        }
        'edit' {
            if ('--draft=false' -notin $args) { throw 'Expected to publish the prepared draft.' }
            $fixture.Release.isDraft = $false
        }
        default { throw "Unexpected gh release operation: $operation" }
    }
}

function Assert-Failure
{
    param([scriptblock] $Action, [string] $ExpectedMessage)

    try { & $Action }
    catch
    {
        if ($_.Exception.Message -like "*$ExpectedMessage*") { return }
        throw
    }
    throw "Expected a failure containing '$ExpectedMessage'."
}

$options = @{ Tag = $tag; Repository = 'fixture/local'; Revision = $revision }
if ((& $publishScriptPath -Operation Determine @options) -ne 'create')
{
    throw 'A missing release must start draft creation.'
}

$fixture.Release = [pscustomobject]@{
    isDraft = $true
    targetCommitish = 'main'
    assets = @()
}
$fixture.TagCommit = $revision
if ((& $publishScriptPath -Operation Determine @options) -ne 'resume')
{
    throw 'The matching peeled tag should allow a draft with branch metadata to resume.'
}
$fixture.TagCommit = 'another-revision'
Assert-Failure { & $publishScriptPath -Operation Determine @options } 'instead of release revision'
$fixture.TagCommit = $null
Assert-Failure { & $publishScriptPath -Operation Determine @options } 'targets main'
if (-not $fixture.Release.isDraft -or 'edit' -in $fixture.Calls)
{
    throw 'A draft with a mismatched tag or target must remain private.'
}

$temporaryDirectory = [System.IO.Directory]::CreateDirectory((Join-Path ([System.IO.Path]::GetTempPath()) "CSharpMCP-ReleaseTest-$([guid]::NewGuid().ToString('N'))"))
$installer = Join-Path $temporaryDirectory.FullName $installerName
$checksum = Join-Path $temporaryDirectory.FullName $checksumName
$versionOutputs = Join-Path $temporaryDirectory.FullName 'version-outputs.txt'
$oldTag = $env:REQUESTED_TAG
$oldOutputs = $env:GITHUB_OUTPUT
try
{
    $versionScript = [scriptblock]::Create([regex]::Match($resolveVersion, '(?ms)^        run: \|\r?\n(?<body>.+)').Groups['body'].Value)
    $env:REQUESTED_TAG = $tag
    $env:GITHUB_OUTPUT = $versionOutputs
    & $versionScript
    $actualOutputs = (Get-Content -LiteralPath $versionOutputs) -join "`n"
    if ($actualOutputs -cne "tag=$tag`nversion=$version`nrevision=$revision")
    {
        throw 'The release must use the pushed tag for its version and the checked-out commit for its revision.'
    }

    $env:REQUESTED_TAG = "$tag-preview"
    Assert-Failure { & $versionScript } 'Expected a stable three-component release tag'

    'installer fixture payload' | Set-Content -LiteralPath $installer
    $hash = (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash.ToLowerInvariant()
    $draft = $fixture.Release
    foreach ($badManifest in @("$('0' * 64)  $installerName", "$hash  previous-release.exe"))
    {
        foreach ($existingRelease in @($null, $draft))
        {
            $fixture.Release = $existingRelease
            $callCount = $fixture.Calls.Count
            $badManifest | Set-Content -LiteralPath $checksum -Encoding ascii
            Assert-Failure { & $publishScriptPath -Operation Publish @options -Installer $installer -Checksum $checksum } 'must contain the installer digest and filename'
            if ($fixture.Calls.Count -ne $callCount + 1 -or $fixture.Calls[-1] -ne 'view')
            {
                throw 'An invalid checksum manifest must be rejected before creating, uploading to, or publishing a release.'
            }
        }
    }
    "$hash  $installerName" | Set-Content -LiteralPath $checksum -Encoding ascii
    $fixture.TagCommit = $revision
    $fixture.UploadResult = 'fail-checksum'
    Assert-Failure { & $publishScriptPath -Operation Publish @options -Installer $installer -Checksum $checksum } 'checksum upload failed'
    if (-not $fixture.Release.isDraft -or 'edit' -in $fixture.Calls -or $fixture.Release.assets.Count -ne 1)
    {
        throw 'A partial upload must leave the release private and resumable.'
    }

    $fixture.UploadResult = 'missing-checksum'
    Assert-Failure { & $publishScriptPath -Operation Publish @options -Installer $installer -Checksum $checksum } 'missing a complete upload'
    if (-not $fixture.Release.isDraft -or 'edit' -in $fixture.Calls)
    {
        throw 'An incomplete draft must not be published even when upload exits successfully.'
    }

    $fixture.UploadResult = 'complete'
    & $publishScriptPath -Operation Publish @options -Installer $installer -Checksum $checksum
    if ($fixture.Release.isDraft -or (& $publishScriptPath -Operation Determine @options) -ne 'skip')
    {
        throw 'A successfully verified release must be published once and skipped on the next run.'
    }

    $installerAsset = $fixture.Release.assets[0]
    $fixture.Release.assets = @($installerAsset)
    if ((& $publishScriptPath -Operation Determine @options) -ne 'repair-checksum')
    {
        throw 'A missing checksum on a published installer must return the repair state.'
    }
    & $publishScriptPath -Operation RepairChecksum @options
    if ((& $publishScriptPath -Operation Determine @options) -ne 'skip' -or
        $fixture.LastManifest.Trim() -cne "$hash  $installerName" -or
        -not [object]::ReferenceEquals($installerAsset, $fixture.Release.assets[0]) -or
        @($fixture.Calls | Where-Object { $_ -eq 'edit' }).Count -ne 1)
    {
        throw 'Repair must upload only a matching checksum and leave the published installer in place.'
    }

    $fixture.Release.assets = @()
    Assert-Failure { & $publishScriptPath -Operation Determine @options } 'Restore its original verified installer'
}
finally
{
    $env:REQUESTED_TAG = $oldTag
    $env:GITHUB_OUTPUT = $oldOutputs
    [System.IO.File]::Delete($versionOutputs)
    [System.IO.File]::Delete($checksum)
    [System.IO.File]::Delete($installer)
    $temporaryDirectory.Delete()
}

Write-Host 'Validated tag-based publishing, pull request and main-branch verification, draft recovery, partial uploads, and checksum repair.'
