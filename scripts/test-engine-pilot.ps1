#requires -Version 7.2
# Run in a fresh, unelevated pwsh process on Windows. This builds only
# offline fixtures, and does not launch or reconfigure the installed app.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $WorkRoot,
    [string] $OfflinePackages = (Join-Path $HOME '.nuget\packages'),
    [switch] $Desktop,
    [switch] $DesktopSmoke,
    [switch] $MenuLoad,
    [string] $MenuManifests,
    [switch] $MaintenanceOnly,
    [switch] $Bridge,
    [string] $BridgePackages,
    [switch] $Delta,
    [switch] $Msi,
    [switch] $Soak,
    [ValidateRange(20, 120)][int] $SoakRounds = 20
)
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'lib\assert-pilot-token.ps1')
if ($MaintenanceOnly -and ($DesktopSmoke -or $Desktop)) { throw 'Run desktop and maintenance-only suites separately.' }
if ($Soak -and !$Delta) { throw 'The combined soak requires -Delta.' }
if ($PSBoundParameters.ContainsKey('BridgePackages') -and (!$Bridge -or !$BridgePackages)) {
    throw 'Use -BridgePackages with -Bridge and a list of verified local installers.'
}
if ($MenuLoad -and !$DesktopSmoke) { throw 'Use -MenuLoad with -DesktopSmoke.' }
if ($PSBoundParameters.ContainsKey('MenuManifests') -and (!$MenuLoad -or !$MenuManifests)) {
    throw 'Use -MenuManifests with -MenuLoad and the absolute path of the staged plugins folder.'
}
if ($PSBoundParameters.ContainsKey('SoakRounds') -and !$Soak) { throw 'Use -SoakRounds with -Soak.' }
if ($SoakRounds % 4) { throw 'Use a multiple of four rounds so every mode starts equally often.' }
$WorkRoot = [IO.Path]::GetFullPath($WorkRoot)
$drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($WorkRoot))
if ($drive.DriveType -ne 'Fixed' -or $drive.DriveFormat -ne 'NTFS') {
    throw 'Choose a fixed NTFS test drive.'
}
if (-not [IO.Path]::IsPathFullyQualified($OfflinePackages) -or $OfflinePackages.StartsWith('\\') -or
    -not (Test-Path -LiteralPath $OfflinePackages -PathType Container)) {
    throw 'Supply a local NuGet package cache with -OfflinePackages.'
}

Set-Location -LiteralPath (Split-Path -Parent $PSScriptRoot)
. (Join-Path $PSScriptRoot 'lib\pilot-evidence.ps1')
if ($Delta) {
    $sourceInputs = Get-PilotInputs
}
$env:TEMP = $env:TMP = Join-Path $WorkRoot 'tmp'
& "$PSScriptRoot\lib\set-test-dotnet-home.ps1" -WorkRoot $WorkRoot
$env:NUGET_SCRATCH = Join-Path $WorkRoot 'nuget-scratch'
$env:NUGET_HTTP_CACHE_PATH = Join-Path $WorkRoot 'nuget-http'
$buildRoot = Get-PilotBuildRoot $WorkRoot $PWD.ProviderPath
$env:CARGO_TARGET_DIR = Join-Path $buildRoot 'target'
$env:CARGO_BUILD_BUILD_DIR = $null
$env:CARGO_NET_OFFLINE = 'true'
$env:MSBuildEnableWorkloadResolver = 'false'
$env:SUMAFILE_SMB_SHARE = $null
$env:SUMAFILE_TEST_ROOT = $env:TEMP
$env:SIMPLEFILE_APP_DATA_DIR = Join-Path $env:TEMP ('pilot-' + [guid]::NewGuid().ToString('N'))
$env:SIMPLEFILE_METADATA_DB = Join-Path $env:SIMPLEFILE_APP_DATA_DIR 'metadata.db'
$stage = Join-Path $WorkRoot ('stage-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $env:SIMPLEFILE_APP_DATA_DIR, $stage -Force | Out-Null
if ($MenuManifests) {
    . (Join-Path $PSScriptRoot 'lib\pilot-menu-manifests.ps1')
    Copy-PilotMenuManifests $MenuManifests $stage
}
if ($Msi) {
    & (Join-Path $PSScriptRoot 'build-pilot-msi.ps1') -Stage $stage
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
}
if ($Bridge) {
    & (Join-Path $PSScriptRoot 'build-pilot-bridge.ps1') -WorkRoot $WorkRoot -OutputFile (Join-Path $stage 'SumaFile.PilotBridge.exe')
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
    if ($BridgePackages) {
        . (Join-Path $PSScriptRoot 'lib\pilot-bridge-packages.ps1')
        Import-PilotBridgePackages $stage $BridgePackages
    }
}
if ($Delta) {
    if ($Soak) { $env:SUMAFILE_DELTA_SOAK_ROUNDS = '8192' }
    cargo test --offline --locked -p sumafile-pilot-delta
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
    cargo build --offline --locked -p sumafile-pilot-delta
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
    Copy-Item -LiteralPath (Join-Path $env:CARGO_TARGET_DIR 'debug\sumafile-pilot-delta.exe') -Destination $stage
    if ($Soak) {
        # Build a distinct compatible executable in Cargo's disposable target.
        # Never replace a helper in the stage or in a running installation.
        cargo rustc --offline --locked -p sumafile-pilot-delta --bin sumafile-pilot-delta -- -Copt-level=1
        if ($LASTEXITCODE) { exit $LASTEXITCODE }
        $next = New-Item -ItemType Directory -Path "$stage\worker-next"
        Copy-Item -LiteralPath (Join-Path $env:CARGO_TARGET_DIR 'debug\sumafile-pilot-delta.exe') -Destination $next.FullName
        if ((Get-FileHash "$stage\sumafile-pilot-delta.exe").Hash -eq (Get-FileHash "$next\sumafile-pilot-delta.exe").Hash) {
            throw 'The worker refresh requires two distinct executables.'
        }
    }
}

cargo build --offline --locked -p simplefile-service --features engine-pilot --bins
if ($LASTEXITCODE) { exit $LASTEXITCODE }
cargo test --offline --locked -p simplefile-service --features engine-pilot --lib local_copy::
if ($LASTEXITCODE) { exit $LASTEXITCODE }

# Only existing packages are eligible. Keep staging separate from packaging
# and from the binaries of any other running test generation.
$common = @("-p:RestoreSources=$OfflinePackages", "-p:RestoreFallbackFolders=$OfflinePackages",
    '-p:NuGetAudit=false', '-p:UseSharedCompilation=false', '--disable-build-servers', '-m:1',
    '--artifacts-path', (Join-Path $buildRoot 'pilot-out'))
foreach ($tool in 'SumaFile.PilotClient', 'SumaFile.PilotSupervisor') {
    dotnet build "tools\$tool\$tool.csproj" @common -o $stage
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
}
# Distinct managed assemblies make a rollback exercise real byte selection.
# Version overrides are confined to this disposable tool, never the app.
foreach ($revision in 1,2) {
    $folder = if ($revision -eq 1) { 'trial-baseline' } else { 'trial-source' }
    dotnet build tools\SumaFile.PilotTrial\SumaFile.PilotTrial.csproj @common -c Release -p:DebugType=None "-p:Version=$revision.0.0" -o (Join-Path $stage $folder)
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
}
if ((Get-FileHash -LiteralPath "$stage\trial-baseline\SumaFile.PilotTrial.dll").Hash -eq
    (Get-FileHash -LiteralPath "$stage\trial-source\SumaFile.PilotTrial.dll").Hash) {
    throw 'Trial assemblies must differ.'
}
[IO.File]::WriteAllBytes("$stage\trial-source\trial-data.bin", [Text.Encoding]::UTF8.GetBytes('optional trial component'))
foreach ($exe in 'simplefile-service.exe', 'sumafile-engine.exe') {
    Copy-Item -LiteralPath (Join-Path $env:CARGO_TARGET_DIR "debug\$exe") -Destination $stage
}
if ($DesktopSmoke) { $Desktop = $true }
if ($Desktop) {
    dotnet build src-winui\SimpleFile.App\SimpleFile.App.csproj @common -c Release -p:Platform=x64 -p:SumaFilePilotDesktop=true -o (Join-Path $stage 'desktop')
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
    if ($MenuLoad) {
        cargo build --offline --locked --release -p simplefile-service --bin simplefile-service
        if ($LASTEXITCODE) { exit $LASTEXITCODE }
        Copy-Item -LiteralPath "$env:CARGO_TARGET_DIR\release\simplefile-service.exe" -Destination "$stage\desktop"
    }
}
$env:SUMAFILE_ENGINE_TEST_ROOT = $stage
$env:SUMAFILE_BRIDGE_PILOT = if ($Bridge) { '1' } else { $null }
$env:SUMAFILE_BRIDGE_PACKAGES = if ($BridgePackages) { '1' } else { $null }
$env:SUMAFILE_DELTA_PILOT = if ($Delta) { '1' } else { $null }
$env:SUMAFILE_MSI_PILOT = if ($Msi) { '1' } else { $null }
$env:SUMAFILE_PILOT_SOAK = if ($Soak) { '1' } else { $null }
$env:SUMAFILE_PILOT_LOAD_ROUNDS = if ($Soak) { [string]$SoakRounds } else { $null }
$env:SUMAFILE_ENGINE_DESKTOP_SMOKE = if ($DesktopSmoke) { '1' } else { $null }
$env:SUMAFILE_MENU_LOAD = if ($MenuLoad) { '1' } else { $null }
$env:SUMAFILE_MENU_MANIFESTS = if ($MenuManifests) { '1' } else { $null }
$env:SUMAFILE_COPY_TEST_SERVICE = Join-Path $stage 'simplefile-service.exe'
$filter = @()
if ($MaintenanceOnly) {
    $maintenance = @(
        'ManagedTransaction', 'LocalCopyInventory', 'LocalCopyFeedTransport', 'LocalCopyRoute',
        'MaintenanceRequires', 'EnginePilotPause', 'CheckedUpdateOffer',
        'UpdateActivationTests', 'UpdateInstallGuardTests', 'UpdateSettingsCheckpointTests'
    ) | ForEach-Object { "FullyQualifiedName~$_" }
    $filter = @('--filter', ($maintenance -join '|'))
}
$testProject = 'tools\SumaFile.PilotTests\SumaFile.PilotTests.csproj'
$testDirectory = Join-Path $buildRoot 'pilot-out\bin\SumaFile.PilotTests\debug'
dotnet build $testProject @common -c Debug
if ($LASTEXITCODE) { exit $LASTEXITCODE }
$testHost = Get-PilotTestHost $stage $testDirectory
$evidence = @()
if ($Delta) {
    $results = Join-Path $WorkRoot ('results-' + [IO.Path]::GetFileName($stage))
    $binaries = @(Get-PilotBinaries $stage)
    $evidence = @('--results-directory', $results, '--logger', 'trx;LogFileName=pilot.trx')
}
dotnet test $testProject @common -c Debug --no-build @filter @evidence --logger 'console;verbosity=normal'
if ($LASTEXITCODE) { exit $LASTEXITCODE }
if (((Get-PilotTestHost $stage $testDirectory) | ConvertTo-Json -Compress) -cne ($testHost | ConvertTo-Json -Compress)) {
    throw 'The pilot test host changed during qualification.'
}
if ($Delta) {
    Write-PilotEvidence $stage $results $sourceInputs $binaries ([ordered]@{
        bridge=[bool]$Bridge; delta=$true; desktopSmoke=[bool]$DesktopSmoke; maintenanceOnly=[bool]$MaintenanceOnly
        bridgePackages=[bool]$BridgePackages; menuManifests=[bool]$MenuManifests
        msi=[bool]$Msi; menuLoad=[bool]$MenuLoad; soak=[bool]$Soak; soakRounds=if ($Soak) { $SoakRounds } else { 0 }
    }) $testHost
}
if ($Desktop) {
    Write-Host "Desktop pilot ready in $stage"
    Write-Host "Set SUMAFILE_ENGINE_TEST_ROOT to this folder and run SumaFile.PilotSupervisor.exe --desktop from it."
}
exit 0
