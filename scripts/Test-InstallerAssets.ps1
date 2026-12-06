[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repositoryRoot = Split-Path -Parent $PSScriptRoot
$requiredFiles = @(
    'installer\CSharpMCP.iss',
    'scripts\Build-Installer.ps1',
    'scripts\Test-InstallerPackage.ps1',
    'scripts\Install-RoslynSkills.ps1',
    'scripts\CSharpMcpClientRegistration.ps1',
    'scripts\Register-CSharpMcpClients.ps1',
    'scripts\Unregister-CSharpMcpClients.ps1'
)

foreach ($relativePath in $requiredFiles)
{
    $fullPath = Join-Path $repositoryRoot $relativePath
    if (-not (Test-Path -LiteralPath $fullPath -PathType Leaf))
    {
        throw "Required installer asset '$relativePath' is missing."
    }
}

$parseErrors = [System.Collections.Generic.List[string]]::new()
foreach ($scriptPath in @($requiredFiles | Where-Object { $_ -like '*.ps1' }))
{
    $tokens = $null
    $errors = $null
    [void] [System.Management.Automation.Language.Parser]::ParseFile(
        (Join-Path $repositoryRoot $scriptPath),
        [ref] $tokens,
        [ref] $errors)
    foreach ($parseError in @($errors))
    {
        $parseErrors.Add("${scriptPath}:$($parseError.Extent.StartLineNumber): $($parseError.Message)")
    }
}

if ($parseErrors.Count -gt 0)
{
    throw "Installer PowerShell parsing failed:`n$($parseErrors -join [Environment]::NewLine)"
}

$installerDefinition = Get-Content -LiteralPath (Join-Path $repositoryRoot 'installer\CSharpMCP.iss') -Raw
$buildHelper = Get-Content -LiteralPath (Join-Path $repositoryRoot 'scripts\Build-Installer.ps1') -Raw
$registrationHelper = Get-Content -LiteralPath (Join-Path $repositoryRoot 'scripts\Register-CSharpMcpClients.ps1') -Raw
$registrationCommon = Get-Content -LiteralPath (Join-Path $repositoryRoot 'scripts\CSharpMcpClientRegistration.ps1') -Raw
$requiredInstallerEvidence = @(
    'PrivilegesRequired=lowest',
    'CSharpMcp.Server.exe',
    '..\.agents\skills\*',
    'CSharpMcpClientRegistration.ps1',
    'Register-CSharpMcpClients.ps1',
    '[UninstallRun]',
    'SKIPPOSTINSTALL',
    'CreateDownloadPage',
    'RequiredDotNetSdkIsInstalled',
    'ExecAndCaptureOutput',
    'CreateDotNetSdkSelectionDirectory',
    'DotNetHostHasCompatibleSdk',
    'ProbeDotNetSdkHosts',
    '-DotNetHostPath "'' + DotNetSdkHostPath',
    "'--version'",
    'Found .NET SDK compatible with global.json',
    'DownloadDotNetSdkInstaller',
    'DotNetSdkDownloadPage.Add',
    'b2618a69a4ae385eb03bde0de89468881318c6338b14e67574d691e145a7ce1c',
    "'runas'",
    "'/install /quiet /norestart'",
    'ResultCode = 3010',
    'function PrepareToInstall'
)

foreach ($evidence in $requiredInstallerEvidence)
{
    if ($installerDefinition.IndexOf($evidence, [StringComparison]::OrdinalIgnoreCase) -lt 0)
    {
        throw "Installer definition does not contain required evidence '$evidence'."
    }
}

$globalJson = Get-Content -LiteralPath (Join-Path $repositoryRoot 'global.json') -Raw | ConvertFrom-Json
$requiredSdkVersion = [string] $globalJson.sdk.version
$requiredSdkRollForward = [string] $globalJson.sdk.rollForward
$requiredSdkAllowPrerelease = if ([bool] $globalJson.sdk.allowPrerelease) { 'true' } else { 'false' }
if ($installerDefinition.IndexOf("#define DotNetSdkVersion `"$requiredSdkVersion`"", [StringComparison]::Ordinal) -lt 0)
{
    throw "Installer prerequisite version does not match global.json SDK '$requiredSdkVersion'."
}

if ($installerDefinition.IndexOf("#define DotNetSdkRollForward `"$requiredSdkRollForward`"", [StringComparison]::Ordinal) -lt 0 -or
    $installerDefinition.IndexOf("#define DotNetSdkAllowPrerelease `"$requiredSdkAllowPrerelease`"", [StringComparison]::OrdinalIgnoreCase) -lt 0)
{
    throw 'Installer SDK selection policy does not match global.json.'
}

foreach ($compilerDefine in @('DotNetSdkVersion', 'DotNetSdkRollForward', 'DotNetSdkAllowPrerelease'))
{
    if ($buildHelper.IndexOf("/D$compilerDefine=", [StringComparison]::Ordinal) -lt 0)
    {
        throw "Installer build does not pass the global.json SDK setting '$compilerDefine' to Inno Setup."
    }
}

# Inno Setup invokes PrepareToInstall before it installs files or enters ssPostInstall.
if ($installerDefinition.IndexOf('function PrepareToInstall', [StringComparison]::Ordinal) -lt 0 -or
    $installerDefinition.IndexOf('if (CurStep <> ssPostInstall)', [StringComparison]::Ordinal) -lt 0)
{
    throw 'The SDK prerequisite must use PrepareToInstall to gate post-install client registration.'
}

if ($buildHelper.IndexOf(".config\dotnet-tools.json", [StringComparison]::OrdinalIgnoreCase) -lt 0)
{
    throw 'Installer build does not stage the optional ApiCompat tool manifest beside the server.'
}

foreach ($clientName in @('codex', 'claude'))
{
    if ($registrationHelper.IndexOf("'$clientName'", [StringComparison]::OrdinalIgnoreCase) -lt 0)
    {
        throw "Registration helper does not discover the $clientName client."
    }
}

foreach ($operation in @("@('mcp', 'get', 'csharp_roslyn')", "'mcp', 'add'"))
{
    if (($registrationHelper + $registrationCommon).IndexOf($operation, [StringComparison]::Ordinal) -lt 0)
    {
        throw "Registration helper is missing the non-destructive operation '$operation'."
    }
}

$temporaryRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("CSharpMCP-InstallerTest-" + [guid]::NewGuid().ToString('N'))
$temporaryRoot = [System.IO.Path]::GetFullPath($temporaryRoot)
$temporaryBase = [System.IO.Path]::GetFullPath([System.IO.Path]::GetTempPath())
$previousCodexHome = $env:CODEX_HOME
New-Item -ItemType Directory -Path $temporaryRoot | Out-Null
try
{
    $isccCommand = Get-Command 'ISCC.exe' -ErrorAction SilentlyContinue | Select-Object -First 1
    $iscc = if ($isccCommand) { $isccCommand.Source }
    if (-not $iscc -and ${env:ProgramFiles(x86)})
    {
        $iscc = Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'
    }
    if ($iscc -and [System.IO.File]::Exists($iscc))
    {
        $probe = [regex]::Match($installerDefinition, '(?ms)^function ProbeDotNetSdkHosts\b.*?(?=^function RequiredDotNetSdkIsInstalled)').Value
        if (-not $probe) { throw 'Could not extract installer SDK host selection for the fixture.' }
        $fixture = @'
[Setup]
AppName=CSharpMCP SDK selection test
AppVersion=1.0
DefaultDirName={tmp}\CSharpMCPSdkSelection
CreateAppDir=no
Uninstallable=no
PrivilegesRequired=lowest
OutputBaseFilename=SdkSelectionTest

[Code]
var
  Calls: String;

function DotNetHostHasCompatibleSdk(const Host, SelectionDirectory: String): Boolean;
begin
  Calls := Calls + Host + ';';
  Result := Host = 'C:\working sdk\dotnet.exe';
end;

__PROBE__
function InitializeSetup(): Boolean;
var
  Found: Boolean;
begin
  Found := ProbeDotNetSdkHosts('fixture', 'C:\system\dotnet.exe', 'C:\user\dotnet.exe',
    'C:\sdk-less;C:\sdk-less;"C:\working sdk";C:\unused');
  if Found and (Calls = 'C:\system\dotnet.exe;C:\user\dotnet.exe;C:\sdk-less\dotnet.exe;C:\working sdk\dotnet.exe;') then
    SaveStringToFile(ExpandConstant('{param:RESULTFILE}'), 'passed', False);
  Result := False;
end;
'@
        $fixtureFile = Join-Path $temporaryRoot 'SdkSelectionTest.iss'
        $fixtureResult = Join-Path $temporaryRoot 'sdk-selection-result.txt'
        [System.IO.File]::WriteAllText($fixtureFile, $fixture.Replace('__PROBE__', $probe))
        & $iscc /Qp "/O$temporaryRoot" $fixtureFile
        if ($LASTEXITCODE -ne 0) { throw 'The SDK host selection fixture did not compile.' }
        Start-Process -FilePath (Join-Path $temporaryRoot 'SdkSelectionTest.exe') -WindowStyle Hidden -Wait `
            -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', ('/RESULTFILE="{0}"' -f $fixtureResult))
        if (-not [System.IO.File]::Exists($fixtureResult) -or [System.IO.File]::ReadAllText($fixtureResult) -ne 'passed')
        {
            throw 'Setup did not select the later compatible SDK host after an incompatible PATH entry.'
        }
    }

    $appId = [regex]::Match($installerDefinition, '(?m)^AppId=\{(\{[0-9A-Fa-f-]+\})\s*$').Groups[1].Value
    if (-not $appId) { throw 'Could not resolve the Inno Setup AppId for the smoke test fixture.' }
    $uninstallKeyFixture = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\${appId}_is1"
    $installerFixture = Join-Path $temporaryRoot 'not-a-real-installer.exe'
    Set-Content -LiteralPath $installerFixture -Value 'The smoke guard must reject before running this file.'
    & {
        function Test-Path
        {
            param([string] $LiteralPath, [string] $PathType)
            if ($LiteralPath -ieq $uninstallKeyFixture) { return $true }
            Microsoft.PowerShell.Management\Test-Path @PSBoundParameters
        }
        function Start-Process { throw 'Smoke testing attempted to launch Setup with an existing product uninstall key.' }
        try
        {
            & (Join-Path $repositoryRoot 'scripts\Test-InstallerPackage.ps1') -InstallerPath $installerFixture
            throw 'The package smoke test did not reject an existing installation.'
        }
        catch
        {
            if ($_.Exception.Message -notlike '*already installed for this Windows user*') { throw }
        }
    }

    $skillsProfile = Join-Path $temporaryRoot 'skills-profile'
    $sourceSkillNames = @(Get-ChildItem -LiteralPath (Join-Path $repositoryRoot '.agents\skills') -Directory | Sort-Object Name | Select-Object -ExpandProperty Name)
    $preservedCodexSkill = $sourceSkillNames[0]
    $preservedClaudeSkill = $sourceSkillNames[1]
    $incompleteClaudeSkill = $sourceSkillNames[2]
    $codexPreservedContent = "---`nname: $preservedCodexSkill`ndescription: Existing Codex skill marker.`n---`nDo not replace."
    $claudePreservedContent = "---`nname: $preservedClaudeSkill`ndescription: Existing Claude skill marker.`n---`nDo not replace."

    $codexPreservedPath = Join-Path $skillsProfile ".agents\skills\$preservedCodexSkill\SKILL.md"
    $claudePreservedPath = Join-Path $skillsProfile ".claude\skills\$preservedClaudeSkill\SKILL.md"
    $claudeIncompletePath = Join-Path $skillsProfile ".claude\skills\$incompleteClaudeSkill"
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $codexPreservedPath), (Split-Path -Parent $claudePreservedPath), $claudeIncompletePath | Out-Null
    Set-Content -LiteralPath $codexPreservedPath -Value $codexPreservedContent -NoNewline
    Set-Content -LiteralPath $claudePreservedPath -Value $claudePreservedContent -NoNewline
    Set-Content -LiteralPath (Join-Path $claudeIncompletePath 'user-marker.txt') -Value 'preserve incomplete-directory content' -NoNewline

    $initialSkillSummary = @(& (Join-Path $repositoryRoot 'scripts\Install-RoslynSkills.ps1') `
        -Client Both `
        -Scope User `
        -UserProfilePath $skillsProfile `
        -SkipExisting)
    if (-not $?)
    {
        throw 'Dual-client skill installation verification failed.'
    }

    if ($initialSkillSummary.Count -ne 2 -or
        ($initialSkillSummary | Measure-Object -Property Installed -Sum).Sum -ne 66 -or
        ($initialSkillSummary | Measure-Object -Property Preserved -Sum).Sum -ne 2)
    {
        throw 'Dual-client skill installation did not report the expected installed and preserved counts.'
    }

    foreach ($skillRoot in @((Join-Path $skillsProfile '.agents\skills'), (Join-Path $skillsProfile '.claude\skills')))
    {
        $installedSkillDirectories = @(Get-ChildItem -LiteralPath $skillRoot -Directory)
        $installedEntryPoints = @($installedSkillDirectories | Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'SKILL.md') -PathType Leaf })
        if ($installedSkillDirectories.Count -ne $sourceSkillNames.Count -or $installedEntryPoints.Count -ne $sourceSkillNames.Count)
        {
            throw "Skill root '$skillRoot' does not contain all $($sourceSkillNames.Count) valid skills."
        }
    }

    if ((Get-Content -LiteralPath $codexPreservedPath -Raw) -cne $codexPreservedContent -or
        (Get-Content -LiteralPath $claudePreservedPath -Raw) -cne $claudePreservedContent)
    {
        throw 'Existing Codex or Claude SKILL.md content was overwritten.'
    }

    if (-not (Test-Path -LiteralPath (Join-Path $claudeIncompletePath 'SKILL.md') -PathType Leaf) -or
        -not (Test-Path -LiteralPath (Join-Path $claudeIncompletePath 'user-marker.txt') -PathType Leaf))
    {
        throw 'An incomplete Claude skill directory was not repaired while preserving unrelated content.'
    }

    $bracketedFixture = Join-Path $temporaryRoot 'Roslyn [local]'
    $fixtureInstallerDirectory = Join-Path $bracketedFixture 'scripts'
    $fixtureSkill = Join-Path $bracketedFixture '.agents\skills\fixture-skill'
    $fixtureReference = Join-Path $fixtureSkill 'references'
    $null = [System.IO.Directory]::CreateDirectory($fixtureInstallerDirectory)
    $null = [System.IO.Directory]::CreateDirectory($fixtureReference)
    Copy-Item -LiteralPath (Join-Path $repositoryRoot 'scripts\Install-RoslynSkills.ps1') -Destination $fixtureInstallerDirectory
    Set-Content -LiteralPath (Join-Path $fixtureSkill 'SKILL.md') -Value 'fixture skill'
    Set-Content -LiteralPath (Join-Path $fixtureReference 'reference.txt') -Value 'fixture reference'
    $bracketedProfile = Join-Path $temporaryRoot 'skills [destination]'
    $skillSummary = & (Join-Path $fixtureInstallerDirectory 'Install-RoslynSkills.ps1') -Client Codex -UserProfilePath $bracketedProfile -SkipExisting
    $installedFixture = Join-Path $bracketedProfile '.agents\skills\fixture-skill'
    if ($skillSummary.Installed -ne 1 -or
        -not (Test-Path -LiteralPath (Join-Path $installedFixture 'SKILL.md') -PathType Leaf) -or
        -not (Test-Path -LiteralPath (Join-Path $installedFixture 'references\reference.txt') -PathType Leaf))
    {
        throw 'A skill source path containing brackets must copy its entry point and supporting files.'
    }

    $fakeLog = Join-Path $temporaryRoot 'client-arguments.log'
    $fakeServerPath = Join-Path $temporaryRoot 'server with spaces.exe'
    $env:CODEX_HOME = Join-Path $temporaryRoot 'codex-home'
    $null = [System.IO.Directory]::CreateDirectory($env:CODEX_HOME)
    Set-Content -LiteralPath $fakeServerPath -Value 'Isolated registration fixture; never executed.'
    $fakeCodex = @'
@echo off
if /I "%1 %2 %3"=="mcp get csharp_roslyn" (
  if "%FAKE_MCP_EXISTING%"=="concurrent" if not exist "%FAKE_MCP_LOG%.ready" goto concurrent_lookup
  if "%FAKE_MCP_EXISTING%"=="error" goto lookup_error
  if "%FAKE_MCP_EXISTING%"=="transient" goto transient_lookup
  if "%FAKE_MCP_EXISTING%"=="uninstall-retry" goto transient_lookup
  if "%FAKE_MCP_EXISTING%"=="hang" goto hang
  if "%FAKE_MCP_EXISTING%"=="argument" goto recovered
  if "%FAKE_MCP_EXISTING%"=="project" goto recovered
  if "%FAKE_MCP_EXISTING%"=="changed-args" goto recovered
  if "%FAKE_MCP_EXISTING%"=="changed-env" goto recovered
  if "%FAKE_MCP_EXISTING%"=="1" goto recovered
  if exist "%FAKE_MCP_LOG%.codex-added" (
    if "%FAKE_MCP_EXISTING%"=="post-add-delayed" goto absent
    if "%FAKE_MCP_EXISTING%"=="post-add-once" if not exist "%FAKE_MCP_LOG%.codex-lag" goto stale_absent
    goto recovered
  )
  goto absent
)
echo CODEX %*>>"%FAKE_MCP_LOG%"
if /I "%2"=="remove" (
  if "%FAKE_MCP_EXISTING%"=="uninstall-retry" if not exist "%FAKE_MCP_LOG%.remove-retry" goto transient_removal
  del "%FAKE_MCP_LOG%.codex-added" 2>nul
  if exist "%FAKE_MCP_LOG%.codex-all" del "%FAKE_MCP_LOG%.codex-all"
  exit /b 0
)
if "%FAKE_MCP_EXISTING%"=="commit-with-error" if not exist "%FAKE_MCP_LOG%.state.json" exit /b 5
echo added>"%FAKE_MCP_LOG%.codex-added"
if "%4"=="--env" echo all>"%FAKE_MCP_LOG%.codex-all"
>"%FAKE_MCP_LOG%.codex-config" echo [mcp_servers.csharp_roslyn]
>>"%FAKE_MCP_LOG%.codex-config" echo command = '%FAKE_MCP_SERVER%'
if "%4"=="--env" (
  >>"%FAKE_MCP_LOG%.codex-config" echo [mcp_servers.csharp_roslyn.env]
  >>"%FAKE_MCP_LOG%.codex-config" echo CSHARPMCP_TOOL_GROUPS = "all"
)
if "%FAKE_MCP_EXISTING%"=="commit-with-error" exit /b 6
exit /b 0
:transient_removal
echo retry>"%FAKE_MCP_LOG%.remove-retry"
echo Temporary configuration lock 1>&2
exit /b 2
:stale_absent
echo lag>"%FAKE_MCP_LOG%.codex-lag"
:absent
echo Error: No MCP server named 'csharp_roslyn' found. 1>&2
exit /b 1
:lookup_error
echo Temporary configuration lock 1>&2
exit /b 2
:concurrent_lookup
powershell.exe -NoProfile -File "%FAKE_MCP_LOG%.wait.ps1"
if errorlevel 1 exit /b 2
goto absent
:transient_lookup
if exist "%FAKE_MCP_LOG%.codex-retry" goto recovered
echo retry>"%FAKE_MCP_LOG%.codex-retry"
goto lookup_error
:hang
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%FAKE_MCP_LOG%.wait.ps1"
exit /b 0
:recovered
if not "%4"=="--json" exit /b 3
if exist "%FAKE_MCP_LOG%.codex-config" copy /y "%FAKE_MCP_LOG%.codex-config" "%CODEX_HOME%\config.toml" >nul
if "%FAKE_MCP_EXISTING%"=="unreadable" echo Client warning sent to stdout
set "command=%FAKE_MCP_SERVER:\=\\%"
set "args=[]"
set "env=null"
set "scope=user"
if "%FAKE_MCP_EXISTING%"=="argument" set "command=wrapper.cmd"
if "%FAKE_MCP_EXISTING%"=="project" set "scope=project"
if "%FAKE_MCP_EXISTING%"=="changed-args" set "args=["--changed"]"
if exist "%FAKE_MCP_LOG%.codex-all" set "env={"CSHARPMCP_TOOL_GROUPS":"all"}"
if "%FAKE_MCP_EXISTING%"=="changed-env" set "env={"CSHARPMCP_TOOL_GROUPS":"api"}"
echo Nonfatal Codex warning 1>&2
echo {"name":"csharp_roslyn","enabled":true,"scope":"%scope%","transport":{"type":"stdio","command":"%command%","args":%args%,"env":%env%,"env_vars":[],"cwd":null}}
exit /b 0
'@
    $fakeClaude = @'
@echo off
if /I "%1 %2 %3"=="mcp get csharp_roslyn" (
  if "%FAKE_MCP_EXISTING%"=="error" goto lookup_error
  if "%FAKE_MCP_EXISTING%"=="claude-error" goto lookup_error
  if "%FAKE_MCP_EXISTING%"=="transient" goto transient_lookup
  if "%FAKE_MCP_EXISTING%"=="project" goto project_scope
  if "%FAKE_MCP_EXISTING%"=="argument" goto wrapper_argument
  if "%FAKE_MCP_EXISTING%"=="changed-args" goto recovered
  if "%FAKE_MCP_EXISTING%"=="changed-env" goto recovered
  if "%FAKE_MCP_EXISTING%"=="1" goto recovered
  if exist "%FAKE_MCP_LOG%.claude-added" goto recovered
  echo No MCP server named "csharp_roslyn". Configured servers: other_fixture 1>&2
  exit /b 1
)
echo CLAUDE %*>>"%FAKE_MCP_LOG%"
if /I "%2"=="remove" (
  if not "%4 %5"=="--scope user" exit /b 3
  del "%FAKE_MCP_LOG%.claude-added" 2>nul
  if exist "%FAKE_MCP_LOG%.claude-all" del "%FAKE_MCP_LOG%.claude-all"
  exit /b 0
)
echo added>"%FAKE_MCP_LOG%.claude-added"
if "%5"=="--env" echo all>"%FAKE_MCP_LOG%.claude-all"
exit /b 0
:project_scope
echo Scope: Project config
echo Command: %FAKE_MCP_SERVER%
exit /b 0
:wrapper_argument
echo Scope: User config
echo Command: wrapper.cmd
echo Args: "%FAKE_MCP_SERVER%"
exit /b 0
:lookup_error
echo Temporary configuration lock 1>&2
exit /b 2
:transient_lookup
if exist "%FAKE_MCP_LOG%.claude-retry" goto recovered
echo retry>"%FAKE_MCP_LOG%.claude-retry"
goto lookup_error
:recovered
echo csharp_roslyn:
echo   Scope: User config ^(available in all your projects^)
echo   Type: stdio
echo   Command: %FAKE_MCP_SERVER%
if "%FAKE_MCP_EXISTING%"=="changed-args" (echo   Args: --changed) else (echo   Args:)
echo   Environment:
if "%FAKE_MCP_EXISTING%"=="changed-env" (
  echo     CSHARPMCP_TOOL_GROUPS=api
) else (
  if exist "%FAKE_MCP_LOG%.claude-all" echo     CSHARPMCP_TOOL_GROUPS=all
)
echo.
echo To remove this server, run: claude mcp remove "csharp_roslyn" -s user
exit /b 0
'@
    Set-Content -LiteralPath (Join-Path $temporaryRoot 'codex.cmd') -Value ($fakeCodex -replace '\r?\n', "`r`n") -Encoding Ascii
    Set-Content -LiteralPath (Join-Path $temporaryRoot 'claude.cmd') -Value ($fakeClaude -replace '\r?\n', "`r`n") -Encoding Ascii

    $previousPath = $env:PATH
    $previousFakeLog = $env:FAKE_MCP_LOG
    $previousFakeExisting = $env:FAKE_MCP_EXISTING
    $previousFakeServer = $env:FAKE_MCP_SERVER
    try
    {
        $env:PATH = "$temporaryRoot;$previousPath"
        $env:FAKE_MCP_LOG = Join-Path $temporaryRoot 'utf8-handshake.log'
        $env:FAKE_MCP_EXISTING = '0'
        $env:FAKE_MCP_SERVER = $fakeServerPath
        . (Join-Path $PSScriptRoot 'CSharpMcpClientRegistration.ps1')
        $emptyClaudeProfile = [pscustomobject]@{
            ExitCode = 1
            TimedOut = $false
            Output = @('No MCP server named "csharp_roslyn". Run `claude mcp add` to add one.')
        }
        if (-not (Test-ClientRegistrationAbsent -Result $emptyClaudeProfile))
        {
            throw 'The lookup did not recognize an empty Claude Code MCP configuration.'
        }
        $originalInputEncoding = [Console]::InputEncoding
        try
        {
            # Windows PowerShell can write a UTF-8 preamble into a redirected child pipe.
            [Console]::InputEncoding = [Text.UTF8Encoding]::new($true)
            $fakeClient = Find-ClientCommand -Name 'codex'
            $lookup = Invoke-ClientCommand -Command $fakeClient -Arguments @('mcp', 'get', 'csharp_roslyn') -UseUserScope
            if ($lookup.ExitCode -ne 1 -or -not (Test-ClientRegistrationAbsent -Result $lookup))
            {
                throw "The worker did not run the fake client with a UTF-8 input preamble (exit $($lookup.ExitCode)). $($lookup.Output -join ' ')"
            }
        }
        finally
        {
            [Console]::InputEncoding = $originalInputEncoding
        }

        $env:FAKE_MCP_LOG = $fakeLog
        $dryRunStatePath = Join-Path $temporaryRoot 'dry-run-state.json'
        $dryRun = & (Join-Path $repositoryRoot 'scripts\Register-CSharpMcpClients.ps1') `
            -ServerPath $fakeServerPath -Client Both -InstallSkills -SkillsUserProfilePath $skillsProfile `
            -StatePath $dryRunStatePath -WhatIf 6>&1
        if (($dryRun -join [Environment]::NewLine) -notmatch 'Skills: planned' -or
            (Test-Path -LiteralPath $dryRunStatePath))
        {
            throw 'The registration dry run did not report planned skill installation without writing state.'
        }

        & (Join-Path $repositoryRoot 'scripts\Register-CSharpMcpClients.ps1') `
            -ServerPath $fakeServerPath `
            -Client Both `
            -ToolGroups all `
            -InstallSkills `
            -SkillsUserProfilePath $skillsProfile `
            -StatePath (Join-Path $temporaryRoot 'registration-state.json')
        if (-not $?)
        {
            throw 'Fake-client registration verification failed.'
        }
    }
    finally
    {
        $env:PATH = $previousPath
        $env:FAKE_MCP_LOG = $previousFakeLog
        $env:FAKE_MCP_EXISTING = $previousFakeExisting
        $env:FAKE_MCP_SERVER = $previousFakeServer
    }

    $registrationState = Get-Content -LiteralPath (Join-Path $temporaryRoot 'registration-state.json') -Raw | ConvertFrom-Json
    $skillRegistration = @($registrationState.Registrations | Where-Object { $_.Client -eq 'Skills' })
    if ($skillRegistration.Count -ne 1 -or $skillRegistration[0].Status -ne 'already-installed')
    {
        throw 'Client registration did not record that both client skill catalogs were already complete.'
    }

    $recordedArguments = Get-Content -LiteralPath $fakeLog -Raw
    $expectedArguments = @(
        'CODEX mcp add csharp_roslyn --env CSHARPMCP_TOOL_GROUPS=all --',
        'CLAUDE mcp add --scope user --env CSHARPMCP_TOOL_GROUPS=all --transport stdio csharp_roslyn --'
    )
    foreach ($expectedArgument in $expectedArguments)
    {
        if ($recordedArguments.IndexOf($expectedArgument, [StringComparison]::OrdinalIgnoreCase) -lt 0)
        {
            throw "Registration helper did not issue expected arguments '$expectedArgument'."
        }
    }

    try
    {
        $env:PATH = "$temporaryRoot;$previousPath"
        $env:FAKE_MCP_LOG = $fakeLog
        $env:FAKE_MCP_EXISTING = '1'
        $env:FAKE_MCP_SERVER = $fakeServerPath
        & (Join-Path $repositoryRoot 'scripts\Register-CSharpMcpClients.ps1') `
            -ServerPath $fakeServerPath `
            -Client Both `
            -StatePath (Join-Path $temporaryRoot 'existing-registration-state.json')
        if (-not $?)
        {
            throw 'Existing-registration preservation verification failed.'
        }
    }
    finally
    {
        $env:PATH = $previousPath
        $env:FAKE_MCP_LOG = $previousFakeLog
        $env:FAKE_MCP_EXISTING = $previousFakeExisting
        $env:FAKE_MCP_SERVER = $previousFakeServer
    }

    $existingState = Get-Content -LiteralPath (Join-Path $temporaryRoot 'existing-registration-state.json') -Raw | ConvertFrom-Json
    $existingClientRegistrations = @($existingState.Registrations | Where-Object { $_.Client -in @('Codex', 'Claude') })
    if ($existingClientRegistrations.Count -ne 2 -or @($existingClientRegistrations | Where-Object { $_.Status -ne 'already-configured' }).Count -ne 0)
    {
        throw 'The registration helper did not preserve both pre-existing client registrations.'
    }

    try
    {
        $env:PATH = "$temporaryRoot;$previousPath"
        $env:FAKE_MCP_LOG = $fakeLog
        $env:FAKE_MCP_SERVER = $fakeServerPath
        $env:FAKE_MCP_EXISTING = '1'
        & (Join-Path $repositoryRoot 'scripts\Register-CSharpMcpClients.ps1') -ServerPath $fakeServerPath -Client Both -StatePath (Join-Path $temporaryRoot 'registration-state.json')
        $repeatState = Get-Content -LiteralPath (Join-Path $temporaryRoot 'registration-state.json') -Raw | ConvertFrom-Json
        if (@($repeatState.Registrations | Where-Object { $_.InstalledByInstaller }).Count -ne 2)
        {
            throw 'A repeated registration lost installer ownership.'
        }

        $beforeFailure = Get-Content -LiteralPath $fakeLog -Raw
        $env:FAKE_MCP_EXISTING = 'error'
        $failedStatePath = Join-Path $temporaryRoot 'failed-registration-state.json'
        & (Join-Path $repositoryRoot 'scripts\Register-CSharpMcpClients.ps1') -ServerPath $fakeServerPath -Client Both -StatePath $failedStatePath
        $failedState = Get-Content -LiteralPath $failedStatePath -Raw | ConvertFrom-Json
        if (@($failedState.Registrations | Where-Object Status -eq 'discovery-failed').Count -ne 2 -or
            $failedState.Diagnostics.Count -ne 6 -or
            (Get-Content -LiteralPath $fakeLog -Raw) -cne $beforeFailure -or
            -not (Test-Path -LiteralPath "$failedStatePath.jsonl"))
        {
            throw 'Failed discovery must retry, log each failure, and avoid modifying client registrations.'
        }

        $env:FAKE_MCP_EXISTING = 'transient'
        $recoveredStatePath = Join-Path $temporaryRoot 'recovered-registration-state.json'
        & (Join-Path $repositoryRoot 'scripts\Register-CSharpMcpClients.ps1') -ServerPath $fakeServerPath -Client Both -StatePath $recoveredStatePath
        $recoveredState = Get-Content -LiteralPath $recoveredStatePath -Raw | ConvertFrom-Json
        if (@($recoveredState.Registrations | Where-Object Status -eq 'already-configured').Count -ne 2 -or
            $recoveredState.Diagnostics.Count -ne 2 -or (Get-Content -LiteralPath $fakeLog -Raw) -cne $beforeFailure)
        {
            throw 'Transient discovery errors must recover without issuing duplicate add commands.'
        }

        $env:FAKE_MCP_EXISTING = '0'
        $env:FAKE_MCP_LOG = Join-Path $temporaryRoot 'verification-arguments.log'
        $env:FAKE_MCP_SERVER = "$fakeServerPath.extra"
        $verificationStatePath = Join-Path $temporaryRoot 'verification-registration-state.json'
        & (Join-Path $repositoryRoot 'scripts\Register-CSharpMcpClients.ps1') -ServerPath $fakeServerPath -Client Both -StatePath $verificationStatePath
        $verificationState = Get-Content -LiteralPath $verificationStatePath -Raw | ConvertFrom-Json
        if (@($verificationState.Registrations | Where-Object Status -eq 'verification-failed').Count -ne 2 -or
            @($verificationState.Registrations | Where-Object InstalledByInstaller).Count -ne 0)
        {
            throw 'Successful add commands must not claim ownership of an unverified server command.'
        }

        $registerClients = Join-Path $repositoryRoot 'scripts\Register-CSharpMcpClients.ps1'
        $unregisterClients = Join-Path $repositoryRoot 'scripts\Unregister-CSharpMcpClients.ps1'
        $initialStatePath = Join-Path $temporaryRoot 'registration-state.json'
        $env:FAKE_MCP_LOG = $fakeLog
        $env:FAKE_MCP_SERVER = $fakeServerPath
        $env:FAKE_MCP_EXISTING = '1'
        & $registerClients -ServerPath $fakeServerPath -Client Codex -StatePath $initialStatePath
        $repairedState = Get-Content -LiteralPath $initialStatePath -Raw | ConvertFrom-Json
        if (@($repairedState.Registrations | Where-Object InstalledByInstaller).Count -ne 2)
        {
            throw 'A Codex-only repair must preserve prior Claude ownership.'
        }

        $env:FAKE_MCP_SERVER = "$fakeServerPath.wrapper.cmd"
        & $unregisterClients -StatePath $initialStatePath
        $env:FAKE_MCP_EXISTING = 'argument'
        $env:FAKE_MCP_SERVER = $fakeServerPath
        & $unregisterClients -StatePath $initialStatePath
        $env:FAKE_MCP_EXISTING = 'project'
        & $unregisterClients -StatePath $initialStatePath

        $legacyStatePath = Join-Path $temporaryRoot 'legacy-registration-state.json'
        [pscustomobject]@{
            ServerPath = $fakeServerPath
            Registrations = @([pscustomobject]@{ Client = 'Codex'; InstalledByInstaller = $true; Status = 'registered' })
        } | ConvertTo-Json | Set-Content -LiteralPath $legacyStatePath
        $env:FAKE_MCP_EXISTING = '1'
        & $unregisterClients -StatePath $legacyStatePath
        & $registerClients -ServerPath $fakeServerPath -Client Codex -StatePath $legacyStatePath
        $legacyState = Get-Content -LiteralPath $legacyStatePath -Raw | ConvertFrom-Json
        if ($legacyState.Registrations[0].InstalledByInstaller -or $legacyState.Registrations[0].Details -notlike '*legacy registration*')
        {
            throw 'Legacy installer state must preserve the registration without reasserting unverified ownership.'
        }

        foreach ($mode in @('changed-args', 'changed-env'))
        {
            $env:FAKE_MCP_EXISTING = $mode
            $editedStatePath = Join-Path $temporaryRoot "$mode-state.json"
            Copy-Item -LiteralPath $initialStatePath -Destination $editedStatePath
            & $unregisterClients -StatePath $editedStatePath
            & $registerClients -ServerPath $fakeServerPath -Client Both -StatePath $editedStatePath
            $editedState = Get-Content -LiteralPath $editedStatePath -Raw | ConvertFrom-Json
            if (@($editedState.Registrations | Where-Object InstalledByInstaller).Count -ne 0)
            {
                throw "Repair must release ownership when client configuration readback reports '$mode'."
            }
        }

        $removalAttempts = @(Get-Content -LiteralPath $fakeLog | Where-Object { $_ -like '* mcp remove csharp_roslyn*' })
        if ($removalAttempts.Count -ne 0)
        {
            throw 'Uninstall must preserve modified or unverifiable registrations.'
        }

        $unrelatedConfiguration = @'
developer_instructions = """
[mcp_servers.csharp_roslyn]
required = true
"""
[mcp_servers.other]
command = 'tool.exe'
'@
        $originalConfiguration = (Get-Content -LiteralPath "$fakeLog.codex-config" -Raw).Replace("command = '$fakeServerPath'", "command = '''$fakeServerPath'''")
        @($unrelatedConfiguration) + $originalConfiguration | Set-Content -LiteralPath "$fakeLog.codex-config"
        $env:FAKE_MCP_EXISTING = '1'
        & $unregisterClients -StatePath $initialStatePath
        $removed = @(Get-Content -LiteralPath $fakeLog | Where-Object { $_ -like '* mcp remove csharp_roslyn*' })
        if ($removed.Count -ne 2 -or 'CODEX mcp remove csharp_roslyn' -notin $removed -or
            'CLAUDE mcp remove csharp_roslyn --scope user' -notin $removed)
        {
            throw 'Uninstall must remove both verified registrations in user scope.'
        }

        $env:FAKE_MCP_LOG = Join-Path $temporaryRoot 'required-setting.log'
        $env:FAKE_MCP_EXISTING = '0'
        $requiredStatePath = "$env:FAKE_MCP_LOG.state.json"
        & $registerClients -ServerPath $fakeServerPath -Client Codex -StatePath $requiredStatePath
        $requiredState = Get-Content -LiteralPath $requiredStatePath -Raw | ConvertFrom-Json
        if (-not $requiredState.Registrations[0].InstalledByInstaller)
        {
            throw 'The settings fixture must start with a verified installer-owned registration.'
        }
        Add-Content -LiteralPath "$env:FAKE_MCP_LOG.codex-config" -Value 'required = true'
        & $unregisterClients -StatePath $requiredStatePath
        & $registerClients -ServerPath $fakeServerPath -Client Codex -StatePath $requiredStatePath
        $requiredState = Get-Content -LiteralPath $requiredStatePath -Raw | ConvertFrom-Json
        if ($requiredState.Registrations[0].InstalledByInstaller -or
            -not (Test-Path -LiteralPath "$env:FAKE_MCP_LOG.codex-added"))
        {
            throw 'Uninstall and repair must preserve a Codex setting omitted by mcp get --json.'
        }

        $env:FAKE_MCP_LOG = Join-Path $temporaryRoot 'unreadable-settings.log'
        $unreadableStatePath = "$env:FAKE_MCP_LOG.state.json"
        $unreadableRecoveryPath = "$env:FAKE_MCP_LOG.recovery.json"
        & $registerClients -ServerPath $fakeServerPath -Client Codex -StatePath $unreadableStatePath
        $env:FAKE_MCP_EXISTING = 'unreadable'
        & $registerClients -ServerPath $fakeServerPath -Client Codex -StatePath $unreadableStatePath
        $unreadableState = Get-Content -LiteralPath $unreadableStatePath -Raw | ConvertFrom-Json
        if ($unreadableState.Registrations[0].Status -ne 'verification-deferred' -or
            -not $unreadableState.Registrations[0].InstalledByInstaller)
        {
            throw 'Repair must retain installer ownership if a successful lookup returns unreadable output.'
        }
        & $unregisterClients -StatePath $unreadableStatePath -RecoveryPath $unreadableRecoveryPath -RemoveInstallerState
        if ($LASTEXITCODE -ne 1 -or -not (Test-Path -LiteralPath $unreadableRecoveryPath -PathType Leaf) -or
            -not (Test-Path -LiteralPath "$env:FAKE_MCP_LOG.codex-added"))
        {
            throw 'Uninstall must retain a retryable cleanup record when lookup output is unreadable.'
        }
        $env:FAKE_MCP_EXISTING = '0'
        & $unregisterClients -StatePath $unreadableRecoveryPath -RecoveryPath $unreadableRecoveryPath
        if ($LASTEXITCODE -ne 0 -or (Test-Path -LiteralPath $unreadableRecoveryPath) -or
            (Test-Path -LiteralPath "$env:FAKE_MCP_LOG.codex-added"))
        {
            throw 'Cleanup must finish once lookup returns readable configuration again.'
        }

        $env:FAKE_MCP_LOG = Join-Path $temporaryRoot 'post-add-once.log'
        $env:FAKE_MCP_EXISTING = 'post-add-once'
        $staleLookupStatePath = Join-Path $temporaryRoot 'stale-lookup-state.json'
        & $registerClients -ServerPath $fakeServerPath -Client Codex -StatePath $staleLookupStatePath
        $staleLookupState = Get-Content -LiteralPath $staleLookupStatePath -Raw | ConvertFrom-Json
        if (-not $staleLookupState.Registrations[0].InstalledByInstaller -or $staleLookupState.Diagnostics.Count -ne 2)
        {
            throw 'An absent first read-back must be retried after a successful add.'
        }

        $env:FAKE_MCP_LOG = Join-Path $temporaryRoot 'post-add-delayed.log'
        $env:FAKE_MCP_EXISTING = 'post-add-delayed'
        $pendingStatePath = Join-Path $temporaryRoot 'pending-registration-state.json'
        & $registerClients -ServerPath $fakeServerPath -Client Codex -StatePath $pendingStatePath
        $pendingState = Get-Content -LiteralPath $pendingStatePath -Raw | ConvertFrom-Json
        if ($pendingState.Registrations[0].Status -ne 'verification-failed' -or
            -not $pendingState.Registrations[0].AwaitingVerification -or $pendingState.Registrations[0].InstalledByInstaller)
        {
            throw 'An inconclusive read-back must record a pending successful add without claiming ownership.'
        }

        $env:FAKE_MCP_EXISTING = 'unreadable'
        & $registerClients -ServerPath $fakeServerPath -Client Codex -StatePath $pendingStatePath
        $deferredState = Get-Content -LiteralPath $pendingStatePath -Raw | ConvertFrom-Json
        if ($deferredState.Registrations[0].Status -ne 'verification-deferred' -or
            -not $deferredState.Registrations[0].AwaitingVerification -or $deferredState.Registrations[0].InstalledByInstaller)
        {
            throw 'Unreadable output during repair must retain pending verification without claiming ownership.'
        }

        $env:FAKE_MCP_EXISTING = '0'
        & $registerClients -ServerPath $fakeServerPath -Client Codex -StatePath $pendingStatePath
        $confirmedState = Get-Content -LiteralPath $pendingStatePath -Raw | ConvertFrom-Json
        & $unregisterClients -StatePath $pendingStatePath
        $pendingCommands = @(Get-Content -LiteralPath $env:FAKE_MCP_LOG)
        if (-not $confirmedState.Registrations[0].InstalledByInstaller -or
            @($pendingCommands | Where-Object { $_ -like 'CODEX mcp add *' }).Count -ne 1 -or
            'CODEX mcp remove csharp_roslyn' -notin $pendingCommands)
        {
            throw 'Repair must verify a pending successful add without duplicating it and allow its uninstall.'
        }

        $blockedParent = Join-Path $temporaryRoot 'blocked-state-parent'
        Set-Content -LiteralPath $blockedParent -Value 'The state repository cannot be opened here.'
        $env:FAKE_MCP_LOG = Join-Path $temporaryRoot 'blocked-add.log'
        $stateWriteFailed = $false
        try
        {
            & $registerClients -ServerPath $fakeServerPath -Client Codex -StatePath (Join-Path $blockedParent 'state.json')
        }
        catch { $stateWriteFailed = $true }
        if (-not $stateWriteFailed -or (Test-Path -LiteralPath "$env:FAKE_MCP_LOG.codex-added"))
        {
            throw 'The client must remain unchanged when pending registration state cannot be persisted.'
        }

        $env:FAKE_MCP_LOG = Join-Path $temporaryRoot 'uncertain-add.log'
        $env:FAKE_MCP_EXISTING = 'commit-with-error'
        $uncertainAddStatePath = "$env:FAKE_MCP_LOG.state.json"
        & $registerClients -ServerPath $fakeServerPath -Client Codex -StatePath $uncertainAddStatePath
        $committedState = Get-Content -LiteralPath $uncertainAddStatePath -Raw | ConvertFrom-Json
        if (-not $committedState.Registrations[0].InstalledByInstaller -or $committedState.Diagnostics.ExitCode -notcontains 6)
        {
            throw 'A client add that committed and returned an error must preserve verified ownership and its exit diagnostic.'
        }

        $env:FAKE_MCP_EXISTING = 'error'
        $cleanupPath = Join-Path $temporaryRoot 'after-uninstall-recovery.json'
        $blockedRecoveryPath = Join-Path $blockedParent 'recovery.json'
        $recoveryWriteFailed = $false
        try
        {
            & $unregisterClients -StatePath $uncertainAddStatePath -RecoveryPath $blockedRecoveryPath -RemoveInstallerState
        }
        catch { $recoveryWriteFailed = $true }
        if (-not $recoveryWriteFailed -or -not (Test-Path -LiteralPath $uncertainAddStatePath -PathType Leaf))
        {
            throw 'Uninstall must preserve the main ownership record if it cannot write unresolved cleanup state.'
        }

        & $unregisterClients -StatePath $uncertainAddStatePath -RecoveryPath $cleanupPath -RemoveInstallerState
        if ($LASTEXITCODE -ne 1 -or -not (Test-Path -LiteralPath $cleanupPath -PathType Leaf) -or
            (Test-Path -LiteralPath $uncertainAddStatePath) -or -not (Test-Path -LiteralPath "$env:FAKE_MCP_LOG.codex-added"))
        {
            throw 'Uninstall must retain unresolved ownership in a retryable record when discovery fails.'
        }
        $cleanupState = Get-Content -LiteralPath $cleanupPath -Raw | ConvertFrom-Json
        if ($cleanupState.Registrations[0].Status -ne 'cleanup-pending' -or -not $cleanupState.Registrations[0].InstalledByInstaller)
        {
            throw 'The pending cleanup record must retain installer ownership and the failure status.'
        }
        $env:FAKE_MCP_EXISTING = 'uninstall-retry'
        & $unregisterClients -StatePath $cleanupPath -RecoveryPath $cleanupPath
        $removalAttempts = @(Get-Content -LiteralPath $env:FAKE_MCP_LOG | Where-Object { $_ -like '* mcp remove csharp_roslyn*' })
        if ($LASTEXITCODE -ne 0 -or $removalAttempts.Count -ne 2 -or (Test-Path -LiteralPath $cleanupPath) -or
            (Test-Path -LiteralPath "$env:FAKE_MCP_LOG.codex-added"))
        {
            throw 'Cleanup retry must recover from both a transient lookup and removal failure and remove its now-completed record.'
        }

        $env:FAKE_MCP_LOG = Join-Path $temporaryRoot 'reinstall.log'
        $env:FAKE_MCP_EXISTING = '0'
        $beforeReinstallStatePath = "$env:FAKE_MCP_LOG.state.json"
        & $registerClients -ServerPath $fakeServerPath -Client Codex -StatePath $beforeReinstallStatePath
        $env:FAKE_MCP_EXISTING = 'error'
        & $unregisterClients -StatePath $beforeReinstallStatePath -RecoveryPath $cleanupPath
        if ($LASTEXITCODE -ne 1 -or -not (Test-Path -LiteralPath $cleanupPath -PathType Leaf))
        {
            throw 'The reinstall fixture could not create a pending uninstall recovery record.'
        }
        [System.IO.File]::Delete($beforeReinstallStatePath)

        $env:FAKE_MCP_EXISTING = '0'
        $reinstalledStatePath = "$env:FAKE_MCP_LOG.reinstalled.json"
        & $registerClients -ServerPath $fakeServerPath -Client Codex -StatePath $reinstalledStatePath -RecoveryPath $cleanupPath
        $reinstalledState = Get-Content -LiteralPath $reinstalledStatePath -Raw | ConvertFrom-Json
        $addAttempts = @(Get-Content -LiteralPath $env:FAKE_MCP_LOG | Where-Object { $_ -like '* mcp add csharp_roslyn*' })
        if ($reinstalledState.Registrations[0].Status -ne 'already-configured' -or
            -not $reinstalledState.Registrations[0].InstalledByInstaller -or
            $addAttempts.Count -ne 1 -or (Test-Path -LiteralPath $cleanupPath))
        {
            throw 'A same-path reinstall must adopt verified ownership from a prior uninstall without adding a duplicate registration.'
        }
        & $unregisterClients -StatePath $reinstalledStatePath -RecoveryPath $cleanupPath
        if (Test-Path -LiteralPath "$env:FAKE_MCP_LOG.codex-added")
        {
            throw 'Uninstall must be able to remove the registration a same-path reinstall adopted.'
        }

        $env:FAKE_MCP_LOG = Join-Path $temporaryRoot 'partial-reinstall.log'
        $partialStatePath = "$env:FAKE_MCP_LOG.state.json"
        $partialRecoveryPath = "$env:FAKE_MCP_LOG.recovery.json"
        & $registerClients -ServerPath $fakeServerPath -Client Both -StatePath $partialStatePath -RecoveryPath $partialRecoveryPath
        $env:FAKE_MCP_EXISTING = 'error'
        & $unregisterClients -StatePath $partialStatePath -RecoveryPath $partialRecoveryPath -RemoveInstallerState
        $initialRecovery = Get-Content -LiteralPath $partialRecoveryPath -Raw | ConvertFrom-Json
        if ($LASTEXITCODE -ne 1 -or @($initialRecovery.Registrations).Count -ne 2)
        {
            throw 'The partial reinstall fixture must start with both clients pending recovery.'
        }

        $env:FAKE_MCP_EXISTING = '0'
        & $registerClients -ServerPath $fakeServerPath -Client Codex -StatePath $partialStatePath -RecoveryPath $partialRecoveryPath
        $env:FAKE_MCP_EXISTING = 'claude-error'
        & $unregisterClients -StatePath $partialStatePath -RecoveryPath $partialRecoveryPath -RemoveInstallerState
        $partialRecovery = Get-Content -LiteralPath $partialRecoveryPath -Raw | ConvertFrom-Json
        if ($LASTEXITCODE -ne 1 -or (Test-Path -LiteralPath "$env:FAKE_MCP_LOG.codex-added") -or
            @($partialRecovery.Registrations).Count -ne 1 -or $partialRecovery.Registrations[0].Client -ne 'Claude')
        {
            throw 'Cleanup after a one-client repair must retain only the client that is still unresolved.'
        }

        $env:FAKE_MCP_EXISTING = '0'
        & $registerClients -ServerPath $fakeServerPath -Client Codex -StatePath $partialStatePath -RecoveryPath $partialRecoveryPath
        & $unregisterClients -StatePath $partialStatePath -RecoveryPath $partialRecoveryPath -RemoveInstallerState
        if ($LASTEXITCODE -ne 0 -or (Test-Path -LiteralPath $partialRecoveryPath) -or
            (Test-Path -LiteralPath "$env:FAKE_MCP_LOG.claude-added"))
        {
            throw 'Successful cleanup must retire the matching recovery record imported by a one-client repair.'
        }
        & (Join-Path $temporaryRoot 'claude.cmd') mcp add --transport stdio --scope user csharp_roslyn -- $fakeServerPath
        & $unregisterClients -StatePath $partialRecoveryPath -RecoveryPath $partialRecoveryPath
        if (-not (Test-Path -LiteralPath "$env:FAKE_MCP_LOG.claude-added"))
        {
            throw 'A completed recovery record must not claim ownership of a later manual registration.'
        }

        $env:FAKE_MCP_LOG = Join-Path $temporaryRoot 'concurrent-registration.log'
        $env:FAKE_MCP_EXISTING = 'concurrent'
        $concurrentStatePath = "$env:FAKE_MCP_LOG.state.json"
        $concurrentRecoveryPath = "$env:FAKE_MCP_LOG.recovery.json"
        @'
[System.IO.File]::WriteAllText("$env:FAKE_MCP_LOG.ready", 'ready')
for ($attempt = 0; $attempt -lt 300; $attempt++)
{
    if ([System.IO.File]::Exists("$env:FAKE_MCP_LOG.release")) { exit 0 }
    Start-Sleep -Milliseconds 50
}
exit 1
'@ | Set-Content -LiteralPath "$env:FAKE_MCP_LOG.wait.ps1" -Encoding ASCII
        $shellName = if ($PSVersionTable.PSEdition -eq 'Desktop') { 'powershell.exe' } else { 'pwsh.exe' }
        function Get-RegistrationProcessDiagnostics
        {
            param([psobject] $RegistrationProcess)

            $child = $RegistrationProcess.Process
            $exitCode = if ($child.HasExited) { $child.ExitCode } else { 'still running' }
            $stdout = if ($RegistrationProcess.Stdout.Status -eq 'RanToCompletion') { $RegistrationProcess.Stdout.Result }
            $stderr = if ($RegistrationProcess.Stderr.Status -eq 'RanToCompletion') { $RegistrationProcess.Stderr.Result }
            return "Process $($child.Id) (exit: '$exitCode')`nstdout: $stdout`nstderr: $stderr"
        }

        $registrationProcesses = [ordered]@{}
        try
        {
            foreach ($clientName in @('Codex', 'Claude'))
            {
                $arguments = @(
                    '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$registerClients`"",
                    '-ServerPath', "`"$fakeServerPath`"", '-Client', $clientName,
                    '-StatePath', "`"$concurrentStatePath`"", '-RecoveryPath', "`"$concurrentRecoveryPath`""
                )
                $startInfo = [System.Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME $shellName), ($arguments -join ' '))
                $startInfo.UseShellExecute = $false
                $startInfo.CreateNoWindow = $true
                $startInfo.RedirectStandardOutput = $true
                $startInfo.RedirectStandardError = $true
                $process = [System.Diagnostics.Process]::Start($startInfo)
                $registrationProcess = [pscustomobject]@{
                    Process = $process
                    Stdout = $process.StandardOutput.ReadToEndAsync()
                    Stderr = $process.StandardError.ReadToEndAsync()
                }
                $registrationProcesses[$clientName] = $registrationProcess
                if ($clientName -eq 'Codex')
                {
                    for ($attempt = 0; $attempt -lt 120 -and -not $process.HasExited; $attempt++)
                    {
                        if ([System.IO.File]::Exists("$env:FAKE_MCP_LOG.ready")) { break }
                        Start-Sleep -Milliseconds 100
                    }
                    if (-not [System.IO.File]::Exists("$env:FAKE_MCP_LOG.ready"))
                    {
                        throw "The registration concurrency fixture did not reach blocked Codex discovery.`n$(Get-RegistrationProcessDiagnostics $registrationProcess)"
                    }
                }
                elseif ($process.WaitForExit(5000))
                {
                    throw "A second registration helper completed while the first held an in-flight client lookup.`n$(Get-RegistrationProcessDiagnostics $registrationProcess)"
                }
            }

            [System.IO.File]::WriteAllText("$env:FAKE_MCP_LOG.release", 'release')
            foreach ($clientName in $registrationProcesses.Keys)
            {
                $registrationProcess = $registrationProcesses[$clientName]
                $process = $registrationProcess.Process
                if (-not $process.WaitForExit(20000) -or $process.ExitCode -ne 0)
                {
                    throw "The $clientName registration helper failed.`n$(Get-RegistrationProcessDiagnostics $registrationProcess)"
                }
            }
        }
        finally
        {
            [System.IO.File]::WriteAllText("$env:FAKE_MCP_LOG.release", 'release')
            foreach ($registrationProcess in $registrationProcesses.Values)
            {
                $process = $registrationProcess.Process
                if (-not $process.WaitForExit(20000)) { $process.Kill() }
                $process.Dispose()
            }
        }
        $concurrentState = Get-Content -LiteralPath $concurrentStatePath -Raw | ConvertFrom-Json
        if (@($concurrentState.Registrations | Where-Object InstalledByInstaller).Count -ne 2)
        {
            throw 'Concurrent client-specific registration helpers must retain ownership of both installations.'
        }
        & $unregisterClients -StatePath $concurrentStatePath -RecoveryPath $concurrentRecoveryPath -RemoveInstallerState
        if ($LASTEXITCODE -ne 0 -or (Test-Path -LiteralPath "$env:FAKE_MCP_LOG.codex-added") -or
            (Test-Path -LiteralPath "$env:FAKE_MCP_LOG.claude-added"))
        {
            throw 'Uninstall must remove both registrations from the concurrent repair fixture.'
        }

        $env:FAKE_MCP_LOG = Join-Path $temporaryRoot 'hanging-client.log'
        $env:FAKE_MCP_EXISTING = 'hang'
        @'
[System.IO.File]::WriteAllText("$env:FAKE_MCP_LOG.childpid", [string] $PID)
Start-Sleep -Seconds 30
'@ | Set-Content -LiteralPath "$env:FAKE_MCP_LOG.wait.ps1" -Encoding ASCII
        $fakeClient = Find-ClientCommand -Name 'codex'
        $timeout = Invoke-ClientCommand -Command $fakeClient -Arguments @('mcp', 'get', 'csharp_roslyn') -UseUserScope -TimeoutMilliseconds 8000
        $childIdPath = "$env:FAKE_MCP_LOG.childpid"
        if (-not $timeout.TimedOut -or $timeout.ExitCode -eq 0 -or -not (Test-Path -LiteralPath $childIdPath -PathType Leaf))
        {
            throw 'A real hanging descendant process must return a timeout from the wrapper.'
        }
        $childId = [int] (Get-Content -LiteralPath $childIdPath -Raw)
        if (Get-Process -Id $childId -ErrorAction SilentlyContinue)
        {
            throw 'The client process tree was still running after the wrapper reported a timeout.'
        }

        $sdkHost = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'dotnet\dotnet.exe'
        if (Test-Path -LiteralPath $sdkHost -PathType Leaf)
        {
            $sdkFixtureDirectory = Join-Path $temporaryRoot 'off-path SDK fixture'
            $sdkFixtureConfig = Join-Path $sdkFixtureDirectory '.config'
            $null = [System.IO.Directory]::CreateDirectory($sdkFixtureConfig)
            $sdkFixtureServer = Join-Path $sdkFixtureDirectory 'CSharpMcp.Server.exe'
            Copy-Item -LiteralPath $fakeServerPath -Destination $sdkFixtureServer
            Copy-Item -LiteralPath (Join-Path $repositoryRoot 'global.json') -Destination $sdkFixtureDirectory
            Set-Content -LiteralPath (Join-Path $sdkFixtureConfig 'dotnet-tools.json') -Value '{"version":1,"isRoot":true,"tools":{}}'
            $env:PATH = "$temporaryRoot;${env:SystemRoot}\system32;$env:SystemRoot"
            if ($null -ne (Find-ClientCommand -Name 'dotnet'))
            {
                throw 'The off-PATH SDK fixture unexpectedly resolves dotnet through command discovery.'
            }
            $env:FAKE_MCP_EXISTING = '1'
            $sdkStatePath = Join-Path $temporaryRoot 'sdk-state.json'
            & $registerClients -ServerPath $sdkFixtureServer -Client Codex -StatePath $sdkStatePath -RestoreApiCompat -DotNetHostPath $sdkHost
            $sdkState = Get-Content -LiteralPath $sdkStatePath -Raw | ConvertFrom-Json
            if (@($sdkState.Registrations | Where-Object { $_.Client -eq 'ApiCompat' -and $_.Status -eq 'restored' }).Count -ne 1)
            {
                throw 'The optional tool restore must work with a selected SDK host absent from PATH.'
            }
        }
    }
    finally
    {
        $env:PATH = $previousPath
        $env:FAKE_MCP_LOG = $previousFakeLog
        $env:FAKE_MCP_EXISTING = $previousFakeExisting
        $env:FAKE_MCP_SERVER = $previousFakeServer
    }

    $fallbackEnvironment = @{}
    foreach ($variableName in @('PATH', 'LOCALAPPDATA', 'APPDATA', 'USERPROFILE', 'ProgramFiles', 'FAKE_MCP_LOG', 'FAKE_MCP_EXISTING', 'FAKE_MCP_SERVER'))
    {
        $fallbackEnvironment[$variableName] = [Environment]::GetEnvironmentVariable($variableName)
    }

    try
    {
        $fallbackProfile = Join-Path $temporaryRoot 'client profile'
        $env:PATH = "$env:SystemRoot\System32"
        $env:LOCALAPPDATA = Join-Path $fallbackProfile 'Local'
        $env:APPDATA = Join-Path $fallbackProfile 'Roaming'
        $env:USERPROFILE = $fallbackProfile
        $env:ProgramFiles = Join-Path $temporaryRoot 'Program Files'
        $env:FAKE_MCP_LOG = Join-Path $temporaryRoot 'fallback-arguments.log'
        $env:FAKE_MCP_EXISTING = '0'
        $env:FAKE_MCP_SERVER = $fakeServerPath

        $codexDesktopRoot = Join-Path $temporaryRoot 'Codex MSIX package'
        $claudeDesktopPackage = [pscustomobject]@{
            PackageFamilyName = 'Claude_fixture'
            Publisher = 'CN=Claude Desktop test publisher'
        }
        function Get-AppxPackage
        {
            [CmdletBinding()]
            param([string] $Name)

            if ($Name -eq 'OpenAI.Codex')
            {
                [pscustomobject]@{ InstallLocation = $codexDesktopRoot }
            }
            elseif ($Name -eq 'Claude')
            {
                $claudeDesktopPackage
            }
        }

        $defaultClients = @(
            @{ Name = 'codex'; Path = (Join-Path $env:LOCALAPPDATA 'Programs\OpenAI\Codex\bin\codex.exe') },
            @{ Name = 'claude'; Path = (Join-Path $env:USERPROFILE '.local\bin\claude.exe') },
            @{ Name = 'codex'; Path = (Join-Path $env:LOCALAPPDATA 'Microsoft\WinGet\Links\codex.exe') },
            @{ Name = 'claude'; Path = (Join-Path $env:ProgramFiles 'WinGet\Links\claude.exe') },
            @{ Name = 'codex'; Path = (Join-Path $codexDesktopRoot 'app\resources\codex.exe') }
        )
        foreach ($defaultClient in $defaultClients)
        {
            $null = [System.IO.Directory]::CreateDirectory((Split-Path -Parent $defaultClient.Path))
            New-Item -ItemType File -Path $defaultClient.Path | Out-Null
            $resolvedClient = Find-ClientCommand -Name $defaultClient.Name
            if ($null -eq $resolvedClient -or $resolvedClient.Source -ne $defaultClient.Path)
            {
                throw "Client discovery did not resolve '$($defaultClient.Path)' with PATH restricted."
            }
            Remove-Item -LiteralPath $defaultClient.Path
        }

        $npmBin = Join-Path $env:APPDATA 'npm'
        $null = [System.IO.Directory]::CreateDirectory($npmBin)
        $env:PATH = "$temporaryRoot;$env:PATH"
        foreach ($clientName in @('codex', 'claude'))
        {
            $pathShim = Join-Path $temporaryRoot "$clientName.cmd"
            Copy-Item -LiteralPath $pathShim -Destination $npmBin
            $resolvedClient = Find-ClientCommand -Name $clientName
            if ($null -eq $resolvedClient -or $resolvedClient.Source -ne $pathShim)
            {
                throw "Client discovery did not prefer '$clientName' on PATH over the default install."
            }
        }

        $brokenBin = Join-Path $temporaryRoot 'broken client shims'
        $null = [System.IO.Directory]::CreateDirectory($brokenBin)
        Set-Content -LiteralPath (Join-Path $brokenBin 'codex.exe') -Value 'This executable cannot launch.' -Encoding ascii
        Set-Content -LiteralPath (Join-Path $brokenBin 'claude.cmd') -Encoding ascii -Value @'
@echo off
echo Error: Cannot find module 'C:\stale\node_modules\@anthropic-ai\claude-code\cli.js' 1>&2
exit /b 1
'@
        $env:PATH = "$brokenBin;$env:SystemRoot\System32"
        $fallbackStatePath = Join-Path $temporaryRoot 'fallback-registration-state.json'
        $fallbackRecoveryPath = Join-Path $temporaryRoot 'fallback-cleanup.json'
        & $registerClients -ServerPath $fakeServerPath -StatePath $fallbackStatePath -RecoveryPath $fallbackRecoveryPath
        $fallbackState = Get-Content -LiteralPath $fallbackStatePath -Raw | ConvertFrom-Json
        if (@($fallbackState.Registrations | Where-Object { $_.Status -eq 'registered' -and $_.InstalledByInstaller }).Count -ne 2)
        {
            throw 'Registration did not bypass the broken PATH clients and verify both fallback installations.'
        }

        & $unregisterClients -StatePath $fallbackStatePath -RecoveryPath $fallbackRecoveryPath -RemoveInstallerState
        if ($LASTEXITCODE -ne 0 -or (Test-Path -LiteralPath "$env:FAKE_MCP_LOG.codex-added") -or
            (Test-Path -LiteralPath "$env:FAKE_MCP_LOG.claude-added"))
        {
            throw 'Uninstall did not bypass the broken PATH clients and remove both registrations through their fallback installations.'
        }

        $env:PATH = "$env:SystemRoot\System32"
        Remove-Item -LiteralPath (Join-Path $npmBin 'codex.cmd'), (Join-Path $npmBin 'claude.cmd')
        & $registerClients -ServerPath $fakeServerPath -StatePath $fallbackStatePath -RecoveryPath $fallbackRecoveryPath
        $missingState = Get-Content -LiteralPath $fallbackStatePath -Raw | ConvertFrom-Json
        if (@($missingState.Registrations | Where-Object { $_.Status -eq 'client-not-found' }).Count -ne 2)
        {
            throw 'The registration helper did not record both clients as missing.'
        }

        $claudeFamily = $claudeDesktopPackage.PackageFamilyName
        $desktopCli = Join-Path $env:LOCALAPPDATA "Claude-Data\$claudeFamily\claude-code\2.1.321\signed\claude.exe"
        $unsignedCli = Join-Path $env:LOCALAPPDATA "Claude-Data\$claudeFamily\claude-code\2.1.322\unsigned\claude.exe"
        $legacyDesktopCli = Join-Path $env:LOCALAPPDATA "Packages\$claudeFamily\LocalCache\Roaming\Claude\claude-code\2.1.320\claude.exe"
        foreach ($cliPath in @($desktopCli, $unsignedCli, $legacyDesktopCli))
        {
            $null = [System.IO.Directory]::CreateDirectory((Split-Path -Parent $cliPath))
            New-Item -ItemType File -Path $cliPath | Out-Null
        }
        function Get-AuthenticodeSignature
        {
            [CmdletBinding()]
            param([string] $LiteralPath)

            if ($LiteralPath -eq $unsignedCli)
            {
                [pscustomobject]@{ Status = 'NotSigned' }
            }
            else
            {
                [pscustomobject]@{
                    Status = 'Valid'
                    SignerCertificate = [pscustomobject]@{ Subject = $claudeDesktopPackage.Publisher }
                }
            }
        }
        $desktopCommands = @(Get-ClientCommands -Name claude)
        if ($desktopCommands.Count -ne 2 -or $desktopCommands[0].Source -ne $desktopCli -or
            $desktopCommands[1].Source -ne $legacyDesktopCli)
        {
            throw 'Claude discovery must find signed Desktop bundles in both data layouts.'
        }
    }
    finally
    {
        foreach ($variableName in $fallbackEnvironment.Keys)
        {
            [Environment]::SetEnvironmentVariable($variableName, $fallbackEnvironment[$variableName])
        }
    }
}
finally
{
    $env:CODEX_HOME = $previousCodexHome
    if (-not $temporaryRoot.StartsWith($temporaryBase, [System.StringComparison]::OrdinalIgnoreCase))
    {
        throw "Refusing to remove non-temporary installer test path '$temporaryRoot'."
    }

    if (Test-Path -LiteralPath $temporaryRoot)
    {
        Remove-Item -LiteralPath $temporaryRoot -Recurse -Force
    }
}

Write-Host 'Validated Inno Setup packaging, complete non-destructive Codex/Claude skill deployment, and client registration contracts.'
