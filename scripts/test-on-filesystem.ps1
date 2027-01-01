#Requires -Version 7
#Requires -RunAsAdministrator
<#
.SYNOPSIS
Runs the transfer engine's recovery and crash tests on a disk of another file system.

.DESCRIPTION
Recovery tells the files a transfer left by their file IDs. NTFS and ReFS keep a file's ID for its life. FAT and exFAT give
a file another ID when it is renamed, and there the records of a Replace also say what its files look like. This
makes a small virtual disk, formats it, runs the tests with their folders on it (SUMAFILE_TEST_ROOT), and takes the
disk away again.

Needs an administrator, as the CI runners are. A disk that cannot be made, or a test that fails, fails the script;
what happened is in the log and in the run summary.

The tests are run as CI's test step runs them, with the names of the tests added, so that cargo builds nothing a
second time.

.EXAMPLE
./scripts/test-on-filesystem.ps1 -FileSystem exfat

.EXAMPLE
./scripts/test-on-filesystem.ps1 -FileSystem refs

.EXAMPLE
./scripts/test-on-filesystem.ps1 -FileSystem refs -DevDrive
Both ReFS modes use a dynamic 64 GiB image. Dev Drive support must already be enabled for -DevDrive.
This does not enable Dev Drives or change the host's filter settings.
#>
param(
    [Parameter(Mandatory)][ValidateSet('exfat', 'fat32', 'refs')][string]$FileSystem,
    [ValidatePattern('^[A-Z]$')][string]$Letter = 'T',
    [switch]$DevDrive
)

$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\lib\test-disk-guard.ps1"
. "$PSScriptRoot\lib\filesystem-suite.ps1"
$FileSystem = $FileSystem.ToLowerInvariant()
if ($DevDrive -and $FileSystem -ne 'refs') { throw 'Dev Drive requires ReFS.' }
$Letter = $Letter.ToUpperInvariant()
$id = [guid]::NewGuid().ToString('N')
$scratch = Join-Path ([IO.Path]::GetTempPath()) "sumafile-$id"
$vhd = Join-Path $scratch 'test.vhdx'
$label = 'SF' + $id.Substring(0, 8).ToUpperInvariant()

. "$PSScriptRoot\lib\test-vhd.ps1"

function Get-EmptyReFSPartition {
    $partition = Get-TestPartition
    $disk = Get-Disk -Number $partition.DiskNumber -ErrorAction Stop
    $raw = @(Get-Volume -Partition $partition -ErrorAction Stop)
    if ($disk.BusType -ne 'File Backed Virtual' -or $disk.IsBoot -ne $false -or $disk.IsSystem -ne $false -or
        $raw.Count -ne 1 -or $raw[0].FileSystemType -notin 'Unknown','RAW' -or
        $partition.Size -lt 50GB -or $partition.Size -gt 64GB) {
        throw "Expected an unformatted ReFS test partition. Bus '$($disk.BusType)', type '$($raw[0].FileSystemType)', bytes $($partition.Size)."
    }
    return $partition
}

function Initialize-TestReFS {
    # Format only the new, empty partition reached through the pinned image.
    # Never select a format target by drive letter or a supplied disk number.
    $partition = Get-EmptyReFSPartition
    Assert-FreeTestLetter
    [SumaFile.TestDiskGuard]::CheckImage($vhd, $imagePin, $false)
    $options = @{}
    if ($DevDrive) { $options.DevDrive = $true }
    Format-Volume -Partition $partition -FileSystem ReFS -NewFileSystemLabel $label -Confirm:$false -ErrorAction Stop @options | Out-Null
    Add-PartitionAccessPath -InputObject $partition -AccessPath "${Letter}:\" -ErrorAction Stop
}

$failure = $null
$folderPin = $null
$imagePin = $null
try {
    # DiskPart reads ASCII commands. Never substitute another path through
    # lossy encoding, quotes, newlines or an ambiguous relative path.
    if ($vhd -notmatch '^[a-zA-Z]:\\[ -~]+\z' -or $vhd.Contains('"') -or $vhd.Length -ge 260) {
        throw "Choose a short local ASCII temporary directory for DiskPart."
    }
    Assert-FreeTestLetter
    Get-Command -Name Get-DiskImage, Get-Partition, Get-Volume -ErrorAction Stop | Out-Null
    if ($DevDrive -and !(Get-Command Format-Volume).Parameters.ContainsKey('DevDrive')) {
        throw 'Dev Drive formatting is unavailable on this host.'
    }
    if (-not [SumaFile.TestDiskGuard]::CreateDirectoryW($scratch, [IntPtr]::Zero)) {
        throw "Could not create a new private test directory at $scratch."
    }
    $folderPin = [SumaFile.TestDiskGuard]::Pin($scratch, $true, $false)
    if (Test-Path -LiteralPath $vhd) { throw "The test image path is already occupied." }
    # Separate creation from attachment. An interrupted attach may leave
    # the image mounted without a letter, while a failed create owns nothing.
    # Allow space for ReFS metadata without preallocating the image.
    $sizeMiB = if ($FileSystem -eq 'refs') { 65536 } else { 512 }
    Invoke-DiskPart @("create vdisk file=`"$vhd`" maximum=$sizeMiB type=expandable")
    $imagePin = [SumaFile.TestDiskGuard]::Pin($vhd, $false, $false)
    Assert-FreeTestLetter
    [SumaFile.TestDiskGuard]::CheckImage($vhd, $imagePin, $false)
    $layout = @(
        "select vdisk file=`"$vhd`"",
        'attach vdisk',
        'create partition primary'
    )
    if ($FileSystem -ne 'refs') {
        $layout += "format fs=$FileSystem quick label=$label", "assign letter=$Letter"
    }
    Invoke-DiskPart $layout
    [SumaFile.TestDiskGuard]::CheckImage($vhd, $imagePin, $false)
    if ($FileSystem -eq 'refs') { Initialize-TestReFS }
    $volumeId = Get-VerifiedTestVolumeId
    Invoke-TestSuite -FileSystem $FileSystem -TestRoot $volumeId
    if ((Get-VerifiedTestVolumeId) -ne $volumeId) { throw 'The test volume changed during qualification.' }
} catch {
    $failure = "The $FileSystem test run failed. $_"
} finally {
    if ($null -ne $imagePin) {
        try {
            [SumaFile.TestDiskGuard]::CheckImage($vhd, $imagePin, $false)
            if (Test-Path -LiteralPath $vhd) {
                try { Invoke-DiskPart @("select vdisk file=`"$vhd`"", 'detach vdisk') } catch {
                    Write-Warning "Checking the image after a detach error. $_"
                }
                if ((Get-TestImage).Attached -ne $false) { throw "The test disk could not be detached." }
                [SumaFile.TestDiskGuard]::CheckImage($vhd, $imagePin, $true)
            } else { throw "The pinned image is missing." }
        } catch {
            $failure = "$failure Kept $vhd after a cleanup error. $_"
        }
        $imagePin.Dispose()
    }
    if ($null -ne $folderPin) {
        $folderPin.Dispose()
        try { [IO.Directory]::Delete($scratch, $false) }
        catch { $failure = "$failure Kept test directory $scratch. $_" }
    }
}

if ($failure) {
    Write-Outcome $failure
    throw $failure
}
$mode = if ($DevDrive) { 'refs-dev-drive' } else { $FileSystem }
Write-Host "SUMAFILE_FILESYSTEM_VERIFIED $mode"
