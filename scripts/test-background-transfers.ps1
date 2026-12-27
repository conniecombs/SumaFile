#requires -Version 5.1
# Run in a fresh unelevated process after building the desktop and tests.
# No installer, drive enumeration, package restore or network fixture.
[CmdletBinding()]
param(
    [string]$Desktop,
    [string]$Tests,
    [string]$WorkRoot = $env:TEMP,
    [switch]$DesktopSmoke,
    [switch]$InstallationGate,
    [ValidatePattern('^[A-Z]$')][string]$SecondDrive,
    [ValidatePattern('^[0-9A-Fa-f]{8}$')][string]$ExpectedVolumeSerial
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'
if ($ExpectedVolumeSerial -and !$SecondDrive) { throw 'Specify the drive for this volume serial.' }
$solution = Join-Path (Split-Path -Parent $PSScriptRoot) 'src-winui'
. "$PSScriptRoot\lib\transfer-runtime.ps1"
$defaultBuild = !$Desktop -and !$Tests
if (!$Desktop) { $Desktop = Get-DebugDesktopDirectory -SolutionDirectory $solution }
if (!$Tests) { $Tests = "$solution\SimpleFile.Tests\bin\Debug\net10.0-windows" }
foreach ($path in $Desktop,$Tests,$WorkRoot) {
    if ($path -notmatch '^[A-Z]:\\' -or [IO.DriveInfo]::new($path.Substring(0,3)).DriveType -ne 'Fixed') {
        throw "Use absolute paths on fixed local drives. Check '$path'."
    }
}
if ([IO.DriveInfo]::new($WorkRoot.Substring(0,3)).DriveFormat -ne 'NTFS') { throw 'Choose a fixed NTFS test folder.' }
$runtime = @('SumaFile.exe','SumaFile.dll','SumaFile.deps.json','SumaFile.runtimeconfig.json',
    'SimpleFile.Core.dll','SimpleFile.Ipc.dll','simplefile-service.exe','sumafile-engine.exe',
    'SumaFile.Supervisor.exe','SumaFile.Supervisor.dll','SumaFile.Supervisor.deps.json','SumaFile.Supervisor.runtimeconfig.json')
foreach ($name in $runtime) {
    if (!(Test-Path -LiteralPath "$Desktop\$name" -PathType Leaf)) { throw "Missing desktop component $name." }
}
if (!(Test-Path -LiteralPath "$Tests\SimpleFile.Tests.dll" -PathType Leaf)) { throw 'Build SimpleFile.Tests first.' }
if ($defaultBuild) {
    foreach ($name in 'SimpleFile.Core.dll','SimpleFile.Ipc.dll') {
        if ((Get-FileHash -LiteralPath "$Desktop\$name").Hash -cne (Get-FileHash -LiteralPath "$Tests\$name").Hash) {
            throw "Desktop and tests use different versions of $name. Rebuild the Debug solution first."
        }
    }
}
$base = (New-Item -ItemType Directory -Path (Join-Path $WorkRoot ([guid]::NewGuid().ToString('N')))).FullName
$stage = (New-Item -ItemType Directory -Path "$base\app").FullName
$env:TEMP = $env:TMP = (New-Item -ItemType Directory -Path "$base\tmp").FullName
$env:DOTNET_CLI_HOME = "$base\dotnet"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:SUMAFILE_BACKGROUND_TEST_ROOT = $base
$env:SIMPLEFILE_APP_DATA_DIR = "$base\state"
$env:SIMPLEFILE_METADATA_DB = "$base\state\metadata.db"
$env:SIMPLEFILE_SERVICE_PATH = "$stage\simplefile-service.exe"
$env:SUMAFILE_ENGINE_TEST_ROOT = $env:SUMAFILE_COPY_TEST_SERVICE = $null
$env:SUMAFILE_ENGINE_EXPLORER_SESSION = $env:SUMAFILE_ENGINE_EXPLORER_BINDING = $null
$env:SUMAFILE_COPY_PILOT_ID = $env:SUMAFILE_BACKGROUND_BROWSER = $null
$env:SUMAFILE_BACKGROUND_DESKTOP_SMOKE = $null
$env:SUMAFILE_BACKGROUND_GATE_PROBE = $null
$env:SUMAFILE_BACKGROUND_SECOND_DRIVE = $null
$env:SUMAFILE_BACKGROUND_VOLUME_SERIAL = $null
if ($SecondDrive) {
    if ($SecondDrive -cnotmatch '^[A-Z]$' -or $SecondDrive -ieq $base[0]) { throw 'Choose a different local drive.' }
    $drive = [IO.DriveInfo]::new($SecondDrive + ':\')
    if ($drive.DriveType -notin 'Fixed','Removable' -or $drive.DriveFormat -ne 'NTFS') {
        throw 'The second drive must be a local fixed or removable NTFS volume.'
    }
    $env:SUMAFILE_BACKGROUND_SECOND_DRIVE = $SecondDrive
    if ($ExpectedVolumeSerial) { $env:SUMAFILE_BACKGROUND_VOLUME_SERIAL = $ExpectedVolumeSerial.ToUpperInvariant() }
    Write-Host "Testing bidirectional copies, moves, replacements and history in $SecondDrive`:\SumaFile-Test-$(Split-Path $base -Leaf)"
}
# A self-contained desktop carries hostfxr beside the app. A framework-
# dependent testhost.exe would look for shared frameworks in that folder.
# Let VSTest launch testhost.dll via the SDK and keep the payload intact.
Get-ChildItem -LiteralPath $Tests -Force | Where-Object Name -ne 'testhost.exe' |
    Copy-Item -Destination $stage -Recurse
Copy-Item -Path "$Desktop\*" -Destination $stage -Recurse -Force
if ($InstallationGate) {
    $compiler = Join-Path ${env:ProgramFiles(x86)} 'NSIS\makensis.exe'
    & $compiler /V2 /WX /NOCONFIG "/DPROBE=$stage\installation-probe.exe" "$PSScriptRoot\..\tools\InstallationGateProbe.nsi"
    if ($LASTEXITCODE) { throw 'Could not compile the read-only NSIS installation gate probe.' }
    $env:SUMAFILE_BACKGROUND_GATE_PROBE = '1'
}
if ($DesktopSmoke) {
    Copy-Item -LiteralPath "$PSScriptRoot\lib\smoke-background-window.ps1" -Destination $stage
    $env:SUMAFILE_BACKGROUND_DESKTOP_SMOKE = '1'
}
foreach ($name in $runtime) {
    if ((Get-FileHash -LiteralPath "$Desktop\$name").Hash -cne (Get-FileHash -LiteralPath "$stage\$name").Hash) {
        throw "Staged runtime mismatch for $name."
    }
}
Write-Host "Testing disposable desktop under $base"
& dotnet vstest "$stage\SimpleFile.Tests.dll" '--Tests:BackgroundEngineTests' "--ResultsDirectory:$base\results" '--Logger:trx;LogFileName=background.trx' -- RunConfiguration.TreatNoTestsAsError=true
if ($LASTEXITCODE) { throw "Background transfer qualification failed ($LASTEXITCODE)." }
if (!(Test-Path -LiteralPath "$base\results\background.trx" -PathType Leaf)) {
    throw 'The test host did not produce background transfer results.'
}
$results = [xml](Get-Content -Raw -LiteralPath "$base\results\background.trx")
$cases = @($results.TestRun.Results.UnitTestResult)
$required = @(
    'WriterPopulationsCannotOverlap'
    'WriterLeaseSurvivesOwnerDeathAndExcludesMaintenanceUntilChildExit'
    'ProductSelectionsBindBothParentsWithoutProbingVolumes'
    'ReturnOfAnUnacceptedCopySurvivesBothRenamesWithOfflineFolders'
    'NewLoginRecoversOnlyAfterBothProtectedIdentitiesAreGone'
    'InstallationExcludesMaintenanceAndWaitsForVoluntaryExit'
    'InterruptedHandoffPreservesOriginalIdsAndCannotRunBothQueues'
    'LossOfEveryParticipantDoesNotReleaseOrdinaryWriters'
    'ProductionEngineAdoptsReconcilesAndDrainsWithoutResubmitting'
    'ReviewedTreeCreatesMissingBranchesBeforeFilesAndReplaysEachReceipt'
    'FolderReviewRejectsConflictsDriftAndRacingChildrenWithoutAdoption'
    'FolderReceiptChecksTheTicketVersionAndTheActualDestinationVolume'
    'TreeMoveWaitsForBothDecisionsAndKeepsTheSourceDirectories'
    'ReviewedTreesReopenPendingNamesAndVerifyEveryCreatedParent'
    'InterruptedConflictRequiresFreshConsentAndLeavesIndependentCopiesRunning'
)
if (@($cases | Where-Object outcome -ne 'Passed').Count) {
    throw 'Failed or skipped production transfer checks.'
}
foreach ($name in $required) {
    if (@($cases | Where-Object testName -ceq "SimpleFile.Tests.BackgroundEngineTests.$name").Count -ne 1) {
        throw "Missing or repeated production transfer test: $name"
    }
}
