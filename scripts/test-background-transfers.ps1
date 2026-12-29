#requires -Version 5.1
# Run in a fresh unelevated process after building the desktop and tests.
# No installer, drive enumeration, package restore or network fixture.
[CmdletBinding()]
param(
    [string]$Desktop,
    [string]$Tests,
    [string]$WorkRoot = $env:TEMP,
    [switch]$DesktopSmoke,
    [switch]$TransferLoad,
    [switch]$InstallationGate,
    [ValidatePattern('^[A-Z]$')][string]$SecondDrive,
    [ValidatePattern('^[0-9A-Fa-f]{8}$')][string]$ExpectedVolumeSerial
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'
if ($ExpectedVolumeSerial -and !$SecondDrive) { throw 'Specify the drive for this volume serial.' }
$solution = Join-Path (Split-Path -Parent $PSScriptRoot) 'src-winui'
. "$PSScriptRoot\lib\transfer-runtime.ps1"
. "$PSScriptRoot\lib\background-evidence.ps1"
$source = if ($TransferLoad -and (Test-Path -LiteralPath "$PSScriptRoot\..\.git")) {
    Get-QualificationSource
}
$defaultBuild = !$Desktop -and !$Tests
if (!$Desktop) { $Desktop = Get-DebugDesktopDirectory -SolutionDirectory $solution }
if (!$Tests) { $Tests = "$solution\SimpleFile.Tests\bin\Debug\net10.0-windows" }
foreach ($path in $Desktop,$Tests,$WorkRoot) {
    if ($path -notmatch '^[A-Z]:\\' -or [IO.DriveInfo]::new($path.Substring(0,3)).DriveType -ne 'Fixed') {
        throw "Use absolute paths on fixed local drives. Check '$path'."
    }
}
$workDrive = [IO.DriveInfo]::new($WorkRoot.Substring(0,3))
if ($workDrive.DriveFormat -ne 'NTFS') { throw 'Choose a fixed NTFS test folder.' }
Assert-BackgroundTestSpace -AvailableBytes $workDrive.AvailableFreeSpace -DesktopSmoke:$DesktopSmoke
$runtime = @(Get-TransferRuntimeFiles)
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
$env:SUMAFILE_BACKGROUND_TEST_RUNTIME = $runtime -join ';'
$env:SIMPLEFILE_APP_DATA_DIR = "$base\state"
$env:SIMPLEFILE_METADATA_DB = "$base\state\metadata.db"
$env:SIMPLEFILE_SERVICE_PATH = "$stage\simplefile-service.exe"
$env:SUMAFILE_ENGINE_TEST_ROOT = $env:SUMAFILE_COPY_TEST_SERVICE = $null
$env:SUMAFILE_ENGINE_EXPLORER_SESSION = $env:SUMAFILE_ENGINE_EXPLORER_BINDING = $null
$env:SUMAFILE_COPY_PILOT_ID = $env:SUMAFILE_BACKGROUND_BROWSER = $null
$env:SUMAFILE_BACKGROUND_DESKTOP_SMOKE = $null
$env:SUMAFILE_BACKGROUND_LOAD = if ($TransferLoad) { '1' } else { $null }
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
    & $compiler /V2 /WX /NOCONFIG "/DPROBE=$stage\installation-probe.exe" "/DCHECK_SERVICE=$stage\simplefile-service.exe" "$PSScriptRoot\..\tools\InstallationGateProbe.nsi"
    if ($LASTEXITCODE) { throw 'Could not compile the read-only NSIS installation gate probe.' }
    $env:SUMAFILE_BACKGROUND_GATE_PROBE = '1'
}
if ($DesktopSmoke) {
    Copy-Item -LiteralPath "$PSScriptRoot\lib\smoke-background-window.ps1" -Destination $stage
    $env:SUMAFILE_BACKGROUND_DESKTOP_SMOKE = '1'
}
$modes = [ordered]@{
    desktopSmoke=[bool]$DesktopSmoke; installationGate=[bool]$InstallationGate
    transferLoad=[bool]$TransferLoad; secondDrive=[bool]$SecondDrive
}
$sources = [ordered]@{}
foreach ($name in $runtime) { $sources[$name] = Join-Path $Desktop $name }
$sources['SimpleFile.Tests.dll'] = Join-Path $Tests 'SimpleFile.Tests.dll'
if ($InstallationGate) { $sources['installation-probe.exe'] = $null }
if ($DesktopSmoke) { $sources['smoke-background-window.ps1'] = "$PSScriptRoot\lib\smoke-background-window.ps1" }
$inputs = Get-BackgroundBinaries $stage $sources
Write-Host "Testing disposable desktop under $base"
& dotnet vstest "$stage\SimpleFile.Tests.dll" '--Tests:BackgroundEngineTests' "--ResultsDirectory:$base\results" '--Logger:trx;LogFileName=background.trx' -- RunConfiguration.TreatNoTestsAsError=true
if ($LASTEXITCODE) { throw "Background transfer qualification failed ($LASTEXITCODE)." }
if (!(Test-Path -LiteralPath "$base\results\background.trx" -PathType Leaf)) {
    throw 'The test host did not produce background transfer results.'
}
$results = [xml](Get-Content -Raw -LiteralPath "$base\results\background.trx")
$proof = Read-BackgroundResults $results $modes
if ($TransferLoad) {
    $raw = Read-BackgroundLoad "$base\results" $inputs
    $raw | Set-Content -LiteralPath "$base\results\transfer-summary.json" -Encoding UTF8
    Write-Host "Checked transfer measurements in $base\results\transfer-summary.json"
}
$after = Get-BackgroundBinaries $stage $sources
foreach ($name in $inputs.Keys) {
    if ($inputs[$name] -cne $after[$name]) { throw "Runtime changed while testing $name." }
}
$reports = [ordered]@{ 'background.trx' = Get-QualificationHash "$base\results\background.trx" }
if ($TransferLoad) {
    foreach ($name in 'transfer-load.json','transfer-summary.json') {
        $reports[$name] = Get-QualificationHash "$base\results\$name"
    }
}
if ($source) { Assert-QualificationSource $source (Get-QualificationSource) }
$record = [ordered]@{
    schema=1; scope='Local production process tests'; releaseQualified=$false
    utc=[DateTime]::UtcNow.ToString('o'); windows=[Environment]::OSVersion.VersionString
    modes=$modes; tests=$proof; binaries=$inputs; reports=$reports; source=$source
}
$record | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath "$base\results\background-evidence.json" -Encoding UTF8
Write-Host "Production transfer evidence saved in $base\results\background-evidence.json"
