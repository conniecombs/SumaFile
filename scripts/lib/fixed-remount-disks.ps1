#Requires -Version 7
#Requires -RunAsAdministrator
# The only privileged part of test-fixed-remount.ps1. Accept no test
# commands, existing images, disk numbers or volume paths from the caller.
param(
    [Parameter(Mandatory)][ValidatePattern('\A[A-Z]\z')][string] $Letter,
    [Parameter(Mandatory)][string] $Run,
    [Parameter(Mandatory)][int] $Controller
)
$ErrorActionPreference = 'Stop'
$env:Path = "$env:SystemRoot\System32;$env:SystemRoot;$PSHOME;$env:SystemRoot\System32\Wbem"
# Windows ships the Storage cmdlets in its system module directory.
$env:PSModulePath = "$PSHOME\Modules;$env:SystemRoot\System32\WindowsPowerShell\v1.0\Modules"
if ($Run -cnotmatch '\A[A-Z]:\\[a-zA-Z0-9_ .\\-]*run-[a-f0-9]{32}\z' -or
    [IO.Path]::GetFullPath($Run) -cne $Run -or $Run.Length -gt 150 -or
    [IO.Path]::GetFileName($Run) -cnotmatch '\Arun-[a-f0-9]{32}\z' -or
    $Run[0] -eq $Letter -or [IO.DriveInfo]::new($Run).DriveType -ne 'Fixed') {
    throw 'Expected a short local run directory on a separate fixed drive.'
}
for ($dir = [IO.DirectoryInfo]::new($Run); $null -ne $dir; $dir = $dir.Parent) {
    if (!$dir.Exists -or ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Expected plain local scratch directories.'
    }
}
$env:TEMP = $env:TMP = $Run
. "$PSScriptRoot\test-disk-guard.ps1"
. "$PSScriptRoot\test-vhd.ps1"
$parent = [Diagnostics.Process]::GetProcessById($Controller)
$leaf = [IO.Path]::GetFileName($Run)
$scratch = Join-Path $Run ('images-' + [guid]::NewGuid().ToString('N'))
$images = [Collections.Generic.List[object]]::new()
$FileSystem = 'ntfs'
$deadline = [DateTime]::UtcNow.AddMinutes(6)

function Send-Phase([string]$Name, [string]$Text = $leaf) {
    $tmp = "$Run\$Name.tmp"
    $stream = [IO.File]::Open($tmp, 'CreateNew', 'Write', 'None')
    try { $stream.Write([Text.Encoding]::UTF8.GetBytes($Text)) } finally { $stream.Dispose() }
    [IO.File]::Move($tmp, "$Run\$Name")
}

function Wait-Phase([string]$Name) {
    while (![IO.File]::Exists("$Run\$Name")) {
        if ($parent.HasExited -or [DateTime]::UtcNow -gt $deadline -or [IO.File]::Exists("$Run\finished")) {
            throw "Controller stopped before $Name."
        }
        Start-Sleep -Milliseconds 150
    }
    if (([IO.FileInfo]::new("$Run\$Name")).Length -ne $leaf.Length -or
        [IO.File]::ReadAllText("$Run\$Name") -cne $leaf) { throw "Invalid marker for $Name." }
}

function New-TestImage {
    Assert-FreeTestLetter
    $id = [guid]::NewGuid().ToString('N')
    $vhd = Join-Path $scratch "$id.vhdx"
    if (Test-Path -LiteralPath $vhd) { throw 'Image path is already occupied.' }
    Invoke-DiskPart @("create vdisk file=`"$vhd`" maximum=512 type=expandable")
    $image = [pscustomobject]@{
        Path = $vhd
        Pin = [SumaFile.TestDiskGuard]::Pin($vhd, $false, $false)
        Label = 'SF' + $id.Substring(0, 8).ToUpperInvariant()
        Volume = $null
    }
    $images.Add($image)
    Mount-TestImage $image
    return $image
}

function Mount-TestImage($Image) {
    $vhd = $Image.Path
    $label = $Image.Label
    Assert-FreeTestLetter
    [SumaFile.TestDiskGuard]::CheckImage($vhd, $Image.Pin, $false)
    $layout = @("select vdisk file=`"$vhd`"", 'attach vdisk')
    if (!$Image.Volume) {
        # Format only the new partition created in this same DiskPart run.
        $layout += 'create partition primary', "format fs=ntfs quick label=$label", "assign letter=$Letter"
    }
    Invoke-DiskPart $layout
    [SumaFile.TestDiskGuard]::CheckImage($vhd, $Image.Pin, $false)
    $partition = Get-TestPartition
    $disk = Get-Disk -Partition $partition
    if ($disk.BusType -ne 'File Backed Virtual' -or $disk.IsBoot -ne $false -or $disk.IsSystem -ne $false) {
        throw 'Expected a disposable file-backed disk.'
    }
    if ($Image.Volume) { Restore-TestLetter $Image $partition }
    $volume = Get-VerifiedTestVolumeId
    if ($Image.Volume -and $volume -ne $Image.Volume) { throw 'The original volume identity changed.' }
    $Image.Volume = $volume
}

function Restore-TestLetter($Image, $Partition) {
    # Windows may automatically mount the original under a different
    # letter after the replacement used its previous one. Work only through
    # the partition of our pinned image, never a partition selected by letter.
    $mounted = @(Get-Volume -Partition $Partition -ErrorAction Stop)
    if ($mounted.Count -ne 1 -or $mounted[0].UniqueId -ne $Image.Volume -or
        $mounted[0].FileSystemLabel -ne $Image.Label -or $mounted[0].FileSystem -ne 'NTFS' -or
        $mounted[0].DriveType -ne 'Fixed') { throw 'Cannot verify the returning NTFS image.' }
    if ($mounted[0].DriveLetter -eq $Letter) { return }
    Assert-FreeTestLetter
    [SumaFile.TestDiskGuard]::CheckImage($Image.Path, $Image.Pin, $false)
    if ([string]$mounted[0].DriveLetter -match '\A[A-Z]\z') {
        Set-Partition -InputObject $Partition -NewDriveLetter $Letter -ErrorAction Stop
    } else {
        Add-PartitionAccessPath -InputObject $Partition -AccessPath ($Letter + ':\') -ErrorAction Stop
    }
}

function Dismount-TestImage($Image) {
    $vhd = $Image.Path
    [SumaFile.TestDiskGuard]::CheckImage($vhd, $Image.Pin, $false)
    if ((Get-TestImage).Attached) {
        Invoke-DiskPart @("select vdisk file=`"$vhd`"", 'detach vdisk')
    }
    if ((Get-TestImage).Attached -ne $false) { throw 'Could not detach the owned image.' }
}

$failure = $null
$rootPin = [SumaFile.TestDiskGuard]::Pin($Run, $true, $false)
$folderPin = $null
try {
    if (!$parent.HasExited -and [SumaFile.TestDiskGuard]::CreateDirectoryW($scratch, [IntPtr]::Zero)) {
        $folderPin = [SumaFile.TestDiskGuard]::Pin($scratch, $true, $true)
    } else { throw 'Could not reserve fresh scratch space.' }
    $original = New-TestImage
    Send-Phase 'ready' $original.Volume
    Wait-Phase 'prepared'
    Dismount-TestImage $original
    Assert-FreeTestLetter
    Send-Phase 'absent'
    Wait-Phase 'checked-absent'
    $other = New-TestImage
    if ($other.Volume -eq $original.Volume) { throw 'Expected a distinct replacement image.' }
    Send-Phase 'other-volume' $other.Volume
    Send-Phase 'replacement'
    Wait-Phase 'checked-replacement'
    Dismount-TestImage $other
    Mount-TestImage $original
    Send-Phase 'returned'
    Wait-Phase 'finished'
} catch {
    $failure = "$_ at line $($_.InvocationInfo.ScriptLineNumber)"
} finally {
    foreach ($image in $images) {
        try {
            Dismount-TestImage $image
            [SumaFile.TestDiskGuard]::CheckImage($image.Path, $image.Pin, $true)
        } catch { $failure = "$failure Kept $($image.Path) after cleanup error. $_" }
        finally { $image.Pin.Dispose() }
    }
    if ($folderPin) {
        try { [SumaFile.TestDiskGuard]::RemoveEmptyFolder($folderPin) }
        catch { $failure = "$failure Inspect $scratch. $_" }
        finally { $folderPin.Dispose() }
    }
    $rootPin.Dispose()
}
if ($failure) { Send-Phase 'failed' $failure; exit 1 }
Send-Phase 'detached'
