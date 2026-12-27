#requires -Version 5.1
# Run in a fresh unelevated process after building the desktop and tests.
# No installer, drive enumeration, package restore or network fixture.
[CmdletBinding()]
param(
    [string]$Desktop,
    [string]$Tests,
    [string]$WorkRoot = $env:TEMP,
    [switch]$DesktopSmoke
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'
$solution = Join-Path (Split-Path -Parent $PSScriptRoot) 'src-winui'
if (!$Desktop) { $Desktop = "$solution\SimpleFile.App\bin\Debug\net10.0-windows10.0.19041.0\win-x64" }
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
Copy-Item -Path "$Tests\*" -Destination $stage -Recurse
Copy-Item -Path "$Desktop\*" -Destination $stage -Recurse -Force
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
& dotnet vstest "$stage\SimpleFile.Tests.dll" '--Tests:BackgroundEngineTests' "--ResultsDirectory:$base\results" '--Logger:trx;LogFileName=background.trx'
if ($LASTEXITCODE) { throw "Background transfer qualification failed ($LASTEXITCODE)." }
$results = [xml](Get-Content -Raw -LiteralPath "$base\results\background.trx")
$cases = @($results.TestRun.Results.UnitTestResult)
if ($cases.Count -lt 4 -or @($cases | Where-Object outcome -ne 'Passed').Count -or
    !($cases.testName -match 'LossOfEveryParticipantDoesNotReleaseOrdinaryWriters') -or
    !($cases.testName -match 'ProductionEngineAdoptsReconcilesAndDrainsWithoutResubmitting')) {
    throw 'Missing, failed or skipped production transfer checks.'
}
