#Requires -Version 7
# Explicit hardware run. No formatting, mount changes or automatic disk selection.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[A-Z]$')][string] $FirstDrive,
    [Parameter(Mandatory)][ValidatePattern('^[A-Z]$')][string] $SecondDrive,
    [Parameter(Mandatory)][string] $Stage,
    [Parameter(Mandatory)][string] $TestAssembly,
    [Parameter(Mandatory)][string] $Results
)
$ErrorActionPreference = 'Stop'

function Get-MoveEndpoint([string] $Letter) {
    $volume = @(Get-Volume -DriveLetter $Letter)
    $part = @(Get-Partition -DriveLetter $Letter)
    if ($volume.Count -ne 1 -or $part.Count -ne 1 -or $volume[0].DriveType -ne 'Fixed' -or
        $volume[0].FileSystem -ne 'NTFS' -or !$volume[0].UniqueId -or $volume[0].SizeRemaining -lt 256MB) {
        throw "Expected one local fixed NTFS partition with free space on $Letter."
    }
    $disk = Get-Disk -Number $part[0].DiskNumber
    if ($disk.IsReadOnly -or $disk.IsOffline -or $disk.BusType -notin 'NVMe','SATA','ATA','SAS') {
        throw "Cannot confirm writable physical storage on $Letter."
    }
    [pscustomobject]@{ Letter=$Letter; Disk=$disk.Number; Bus=[string]$disk.BusType; Volume=$volume[0].UniqueId }
}

$first = Get-MoveEndpoint $FirstDrive.ToUpperInvariant()
$second = Get-MoveEndpoint $SecondDrive.ToUpperInvariant()
if ($first.Disk -eq $second.Disk -or $first.Volume -eq $second.Volume) {
    throw 'Two distinct physical disks are required.'
}
$stagePath = (Get-Item -LiteralPath $Stage).FullName
$service = (Get-Item -LiteralPath (Join-Path $stagePath 'simplefile-service.exe')).FullName
$assembly = (Get-Item -LiteralPath $TestAssembly).FullName
$run = Join-Path $Results ('physical-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $run | Out-Null
$first, $second | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $run 'endpoints.json')
$settings = @{
    SUMAFILE_ENGINE_TEST_ROOT = $stagePath
    SUMAFILE_COPY_TEST_SERVICE = $service
    SUMAFILE_PILOT_MAINTENANCE_DRIVES = $null
    SUMAFILE_SMB_SHARE = $null
    SUMAFILE_TEST_FROM_DRIVE = $first.Letter
    SUMAFILE_PILOT_MOVE_DRIVE = $second.Letter
}
$previous = @{}
function Set-MoveTestVariable([string] $Name, $Value) {
    # PowerShell can coerce null into an empty string on a .NET call.
    # An empty maintenance allowlist deliberately rejects every move.
    if ($null -eq $Value) { Remove-Item -LiteralPath "Env:$Name" -ErrorAction SilentlyContinue }
    else { [Environment]::SetEnvironmentVariable($Name, $Value) }
}
try {
    foreach ($name in $settings.Keys) {
        $previous[$name] = [Environment]::GetEnvironmentVariable($name)
        Set-MoveTestVariable $name $settings[$name]
    }
    foreach ($from in $first, $second) {
        $to = if ($from.Letter -eq $first.Letter) { $second } else { $first }
        $env:SUMAFILE_TEST_FROM_DRIVE = $from.Letter
        $env:SUMAFILE_PILOT_MOVE_DRIVE = $to.Letter
        if ($from.Letter -eq $second.Letter) { $env:SUMAFILE_PILOT_MAINTENANCE_DRIVES = $to.Letter }
        $name = "$($from.Letter)-to-$($to.Letter).trx"
        & dotnet vstest $assembly '--TestCaseFilter:FullyQualifiedName~PhysicalVerifiedMove' "--ResultsDirectory:$run" "--Logger:trx;LogFileName=$name"
        if ($LASTEXITCODE) { throw "Physical move checks failed. See $run." }
        [xml]$report = Get-Content -Raw -LiteralPath (Join-Path $run $name)
        $cases = @($report.TestRun.Results.UnitTestResult)
        if ($cases.Count -ne 10 -or @($cases | Where-Object outcome -ne 'Passed').Count) {
            throw "Expected all ten physical move checks in $name."
        }
    }
    foreach ($endpoint in $first, $second) {
        $current = Get-MoveEndpoint $endpoint.Letter
        if ($current.Disk -ne $endpoint.Disk -or $current.Volume -ne $endpoint.Volume) {
            throw 'The drive assignment changed during the run.'
        }
    }
    Write-Host "Both physical directions passed. Reports in $run."
} finally {
    foreach ($name in $previous.Keys) { Set-MoveTestVariable $name $previous[$name] }
}
