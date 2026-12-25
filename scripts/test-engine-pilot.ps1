#requires -Version 7.2
# Run in a fresh, unelevated pwsh process on Windows. This builds only
# offline fixtures, and does not launch or reconfigure the installed app.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $WorkRoot,
    [string] $OfflinePackages = (Join-Path $HOME '.nuget\packages'),
    [switch] $Desktop,
    [switch] $DesktopSmoke,
    [switch] $MaintenanceOnly
)
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'The copy engine pilot requires Windows.' }
if ($MaintenanceOnly -and ($DesktopSmoke -or $Desktop)) { throw 'Run desktop and maintenance-only suites separately.' }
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
$env:TEMP = $env:TMP = Join-Path $WorkRoot 'tmp'
$env:DOTNET_CLI_HOME = Join-Path $WorkRoot 'dotnet'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:NUGET_SCRATCH = Join-Path $WorkRoot 'nuget-scratch'
$env:NUGET_HTTP_CACHE_PATH = Join-Path $WorkRoot 'nuget-http'
$env:CARGO_TARGET_DIR = Join-Path $WorkRoot 'target'
$env:CARGO_NET_OFFLINE = 'true'
$env:MSBuildEnableWorkloadResolver = 'false'
$env:SUMAFILE_SMB_SHARE = $null
$env:SUMAFILE_TEST_ROOT = $env:TEMP
$env:SIMPLEFILE_APP_DATA_DIR = Join-Path $env:TEMP ('pilot-' + [guid]::NewGuid().ToString('N'))
$env:SIMPLEFILE_METADATA_DB = Join-Path $env:SIMPLEFILE_APP_DATA_DIR 'metadata.db'
$stage = Join-Path $WorkRoot ('stage-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $env:SIMPLEFILE_APP_DATA_DIR, $stage -Force | Out-Null

cargo build --offline --locked -p simplefile-service --features engine-pilot --bins
if ($LASTEXITCODE) { exit $LASTEXITCODE }
cargo test --offline --locked -p simplefile-service --features engine-pilot --lib local_copy::
if ($LASTEXITCODE) { exit $LASTEXITCODE }

# Only existing packages are eligible. Keep staging separate from packaging
# and from the binaries of any other running test generation.
$common = @("-p:RestoreSources=$OfflinePackages", "-p:RestoreFallbackFolders=$OfflinePackages",
    '-p:NuGetAudit=false', '-p:UseSharedCompilation=false', '--disable-build-servers', '-m:1',
    '--artifacts-path', (Join-Path $WorkRoot 'pilot-out'))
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
}
$env:SUMAFILE_ENGINE_TEST_ROOT = $stage
$env:SUMAFILE_ENGINE_DESKTOP_SMOKE = if ($DesktopSmoke) { '1' } else { $null }
$env:SUMAFILE_COPY_TEST_SERVICE = Join-Path $stage 'simplefile-service.exe'
$filter = @()
if ($MaintenanceOnly) {
    $filter = @('--filter', 'FullyQualifiedName~ManagedTransaction|FullyQualifiedName~LocalCopyInventory|FullyQualifiedName~LocalCopyRoute|FullyQualifiedName~MaintenanceRequires|FullyQualifiedName~EnginePilotPause')
}
dotnet test tools\SumaFile.PilotTests\SumaFile.PilotTests.csproj @common @filter --logger 'console;verbosity=normal'
if ($LASTEXITCODE) { exit $LASTEXITCODE }
if ($Desktop) {
    Write-Host "Desktop pilot ready in $stage"
    Write-Host "Set SUMAFILE_ENGINE_TEST_ROOT to this folder and run SumaFile.PilotSupervisor.exe --desktop from it."
}
exit 0
