#Requires -Version 7
<#
.SYNOPSIS
Run transfer checks in a new directory on one explicitly selected, already
formatted local device. Never format, dismount or recursively clean a drive.
.EXAMPLE
./scripts/test-on-physical-media.ps1 -Letter F -FileSystem ntfs
.EXAMPLE
./scripts/test-on-physical-media.ps1 -Letter X -FileSystem refs -OrdinaryRefs
#>
param(
    [Parameter(Mandatory)][ValidatePattern('\A[A-Za-z]\z')][string] $Letter,
    [Parameter(Mandatory)][ValidateSet('fat32','exfat','ntfs','refs')][string] $FileSystem,
    [switch] $OrdinaryRefs
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\lib\physical-media.ps1"
. "$PSScriptRoot\lib\test-disk-guard.ps1"
. "$PSScriptRoot\lib\filesystem-suite.ps1"

$endpoint = Get-PhysicalMediaEndpoint -Letter $Letter -FileSystem $FileSystem -OrdinaryRefs:$OrdinaryRefs
if ($endpoint.FileSystem -eq 'refs') { Assert-ReFSMode $endpoint.VolumeId $false }

# Bind every file operation to the volume GUID. If someone reuses the letter,
# the suite must never continue on the replacement device.
$folder = $endpoint.VolumeId + 'SumaFile-MediaTest-' + [guid]::NewGuid().ToString('N')
if (![SumaFile.TestDiskGuard]::CreateDirectoryW($folder, [IntPtr]::Zero)) {
    throw 'Could not create an exclusive media test directory.'
}

$pin = $null
try {
    $pin = [SumaFile.TestDiskGuard]::Pin($folder, $true, $true)
    Assert-SamePhysicalMedia -Expected $endpoint
    Invoke-TestSuite -FileSystem $endpoint.FileSystem -TestRoot $folder
    Assert-SamePhysicalMedia -Expected $endpoint
    [SumaFile.TestDiskGuard]::RemoveEmptyFolder($pin)
} catch {
    Write-Warning "Check the original test directory at $folder. Unexpected files are preserved."
    throw
} finally {
    if ($null -ne $pin) { $pin.Dispose() }
}
Assert-SamePhysicalMedia -Expected $endpoint
# Directory.Exists returns false for access errors too. Only accept a missing leaf.
try {
    [IO.File]::GetAttributes($folder) | Out-Null
    throw "Test directory is still present at $folder."
} catch [IO.FileNotFoundException] {
    # The volume is available and the owned name is gone.
}
$record = $endpoint | Select-Object Letter,FileSystem,OrdinaryRefs,DriveType,BusType,DiskNumber,PartitionNumber
Write-Host "SUMAFILE_PHYSICAL_VERIFIED $($record | ConvertTo-Json -Compress)"
