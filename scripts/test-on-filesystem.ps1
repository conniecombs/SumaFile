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
On Windows clients with Dev Drive support enabled, use a dynamic 64 GiB image.
This does not enable Dev Drives or change the host's filter settings.
#>
param(
    [Parameter(Mandatory)][ValidateSet('exfat', 'fat32', 'refs')][string]$FileSystem,
    [ValidatePattern('^[A-Z]$')][string]$Letter = 'T',
    [switch]$DevDrive
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$FileSystem = $FileSystem.ToLowerInvariant()
if ($DevDrive -and $FileSystem -ne 'refs') { throw 'Dev Drive requires ReFS.' }
$Letter = $Letter.ToUpperInvariant()
$id = [guid]::NewGuid().ToString('N')
$scratch = Join-Path ([IO.Path]::GetTempPath()) "sumafile-$id"
$vhd = Join-Path $scratch 'test.vhdx'
$label = 'SF' + $id.Substring(0, 8).ToUpperInvariant()

# Hold the folder against renames. The VHD driver may need exclusive data
# access, so retain its file ID and compare each fresh open with the original.
if (-not ('SumaFile.TestDiskGuard' -as [type])) {
    Add-Type -Namespace SumaFile -Name TestDiskGuard -MemberDefinition @'
[DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
public static extern bool CreateDirectoryW(string path, IntPtr security);

[DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(
    string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

[StructLayout(LayoutKind.Sequential, Pack = 4)]
private struct Info {
    internal uint Attributes;
    internal ulong Created, Accessed, Modified;
    internal uint Volume, SizeHigh, SizeLow, Links;
    internal ulong Index;
}

[DllImport("kernel32.dll", SetLastError = true)]
private static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle, out Info info);

[DllImport("kernel32.dll", SetLastError = true)]
private static extern bool SetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle,
    int kind, ref int value, uint size);

private static Info Inspect(Microsoft.Win32.SafeHandles.SafeFileHandle file, bool directory)
{
    Info info;
    if (!GetFileInformationByHandle(file, out info))
        throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    if ((info.Attributes & 0x410) != (directory ? 0x10 : 0) ||
        (!directory && (info.Links != 1 || info.Index == 0)))
        throw new System.IO.IOException("Expected a plain, unaliased test path.");
    return info;
}

public static Microsoft.Win32.SafeHandles.SafeFileHandle Pin(string path, bool directory, bool delete)
{
    const uint listAndReadAttributes = 0x81, deleteAndReadAttributes = 0x10080;
    const uint openExisting = 3, openReparsePoint = 0x00200000, backupSemantics = 0x02000000;
    var handle = CreateFileW(path, directory ? listAndReadAttributes : delete ? deleteAndReadAttributes : 0,
        directory ? 3u : delete ? 0u : 7u, IntPtr.Zero, openExisting,
        openReparsePoint | backupSemantics, IntPtr.Zero);
    if (handle.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    try {
        Inspect(handle, directory);
        return handle;
    } catch {
        handle.Dispose();
        throw;
    }
}

public static void CheckImage(string path, Microsoft.Win32.SafeHandles.SafeFileHandle original, bool remove)
{
    var expected = Inspect(original, false);
    using (var current = Pin(path, false, remove)) {
        var actual = Inspect(current, false);
        if (expected.Volume != actual.Volume || expected.Index != actual.Index)
            throw new System.IO.IOException("The test image changed.");
        // Mark only the checked file for deletion. Never reopen the name to remove it.
        const int fileDispositionInfo = 4;
        int discard = 1;
        if (remove && !SetFileInformationByHandle(current, fileDispositionInfo, ref discard, sizeof(int)))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }
}
'@
}

function Invoke-DiskPart([string[]]$Lines) {
    $commands = Join-Path $scratch "$([guid]::NewGuid().ToString('N')).txt"
    $file = [IO.File]::Open($commands, 'CreateNew', 'Write', 'None')
    try {
        try {
            $bytes = [Text.Encoding]::ASCII.GetBytes(($Lines -join "`r`n") + "`r`n")
            $file.Write($bytes, 0, $bytes.Length)
        } finally {
            $file.Dispose()
        }
        # Do not let the commands change between validation and execution.
        $guard = [IO.File]::OpenRead($commands)
        try {
            if (![Collections.StructuralComparisons]::StructuralEqualityComparer.Equals($bytes, [IO.File]::ReadAllBytes($commands))) {
                throw "The DiskPart instructions changed."
            }
            $output = & (Join-Path ([Environment]::SystemDirectory) 'diskpart.exe') /s $commands 2>&1
            if ($LASTEXITCODE -ne 0) { throw "diskpart failed ($LASTEXITCODE):`n$($output -join "`n")" }
        } finally {
            $guard.Dispose()
        }
    } finally {
        Remove-Item -LiteralPath $commands
    }
}

function Assert-FreeTestLetter {
    if ([Environment]::GetLogicalDrives() -contains "${Letter}:\" -or
        (Get-PSDrive -Name $Letter -ErrorAction SilentlyContinue)) {
        throw "Drive letter $Letter is already in use."
    }
}

function Get-TestImage {
    $images = @(Get-DiskImage -ImagePath $vhd -ErrorAction Stop)
    if ($images.Count -ne 1 -or $images[0].ImagePath -ne $vhd) {
        throw "Could not identify the new virtual disk at $vhd."
    }
    return $images[0]
}

# VHDX volumes are partitions on a disk. On Windows clients the direct
# Get-Volume -DiskImage association can return no volume for these images.
function Get-TestPartition {
    $image = Get-TestImage
    if ($image.Attached -ne $true -or $null -eq $image.Number -or
        $image.DevicePath -ne "\\.\PhysicalDrive$($image.Number)") {
        throw "Cannot identify the attached image's disk. Device '$($image.DevicePath)', number '$($image.Number)'."
    }
    $partitions = @(Get-Partition -DiskNumber $image.Number -ErrorAction Stop)
    if ($partitions.Count -ne 1 -or $partitions[0].DiskNumber -ne $image.Number) {
        throw "Expected a single partition on the attached test image. Found $($partitions.Count)."
    }
    return $partitions[0]
}

function Assert-TestVolume {
    $partition = Get-TestPartition
    $volumes = @(Get-Volume -Partition $partition -ErrorAction Stop)
    $assigned = @(Get-Volume -DriveLetter $Letter -ErrorAction Stop)
    if ($volumes.Count -ne 1 -or $assigned.Count -ne 1 -or
        [string]::IsNullOrWhiteSpace($volumes[0].UniqueId) -or
        $volumes[0].UniqueId -ne $assigned[0].UniqueId -or
        $assigned[0].DriveLetter -ne $Letter -or $assigned[0].FileSystem -ne $FileSystem -or
        $assigned[0].FileSystemLabel -ne $label) {
        throw "Expected $label ($FileSystem) on $Letter. Found $($assigned[0].FileSystemLabel) ($($assigned[0].FileSystem)), image volume '$($volumes[0].UniqueId)', assigned '$($assigned[0].UniqueId)'."
    }
}

function Get-EmptyDevPartition {
    $partition = Get-TestPartition
    $disk = Get-Disk -Number $partition.DiskNumber -ErrorAction Stop
    $raw = @(Get-Volume -Partition $partition -ErrorAction Stop)
    if ($disk.BusType -ne 'File Backed Virtual' -or $disk.IsBoot -ne $false -or $disk.IsSystem -ne $false -or
        $raw.Count -ne 1 -or $raw[0].FileSystemType -notin 'Unknown','RAW' -or
        $partition.Size -lt 50GB -or $partition.Size -gt 64GB) {
        throw "Expected an unformatted Dev Drive test partition. Bus '$($disk.BusType)', type '$($raw[0].FileSystemType)', bytes $($partition.Size)."
    }
    return $partition
}

function Initialize-TestDevDrive {
    # Format only the new, empty partition reached through the pinned image.
    # Never select a format target by drive letter or a supplied disk number.
    $partition = Get-EmptyDevPartition
    Assert-FreeTestLetter
    [SumaFile.TestDiskGuard]::CheckImage($vhd, $imagePin, $false)
    Format-Volume -Partition $partition -FileSystem ReFS -DevDrive -NewFileSystemLabel $label -Confirm:$false -ErrorAction Stop | Out-Null
    Add-PartitionAccessPath -InputObject $partition -AccessPath "${Letter}:\" -ErrorAction Stop
}

# Says what happened, in the log and in the run summary.
function Write-Outcome([string]$Text) {
    Write-Host $Text
    if ($env:GITHUB_STEP_SUMMARY) { Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value "$Text`n" }
}

function Invoke-TestSuite {
    $originalRoot = $env:SUMAFILE_TEST_ROOT
    $originalFormat = $env:SUMAFILE_TEST_FILESYSTEM
    $originalEfs = $env:SUMAFILE_EFS
    $originalSweeps = $env:SUMAFILE_CRASH_SWEEPS
    try {
        $env:SUMAFILE_TEST_ROOT = "${Letter}:\"
        $env:SUMAFILE_TEST_FILESYSTEM = $FileSystem
        # An encrypted file goes there encrypted, or fails alone: the EFS tests run, and fail where EFS cannot.
        $env:SUMAFILE_EFS = 'required'
        $sweeps = 0
        if (-not [int]::TryParse($env:SUMAFILE_CRASH_SWEEPS, [ref]$sweeps) -or $sweeps -lt 1) {
            $sweeps = 1
        }
        $env:SUMAFILE_CRASH_SWEEPS = "$sweeps"
        Write-Outcome "Recovery, crash and metadata suite on $FileSystem with $sweeps crash sweep(s) per scenario."
        Push-Location -LiteralPath $root
        try {
            $filters = @('journal', 'crash', 'interrupted::', 'open_list::', 'on_the_test_drive::')
            if ($FileSystem -ne 'refs') { $filters += 'drive_without_streams_or_eas' }
            & cargo test --locked --all-features --no-fail-fast -- @filters
            $code = $LASTEXITCODE
        } finally {
            Pop-Location
        }
        if ($code -eq 0) {
            Write-Outcome "The recovery, crash and metadata tests pass on $FileSystem."
        } else {
            throw "The recovery, crash and metadata tests fail on $FileSystem (exit code $code). The step's log names the tests."
        }
    } finally {
        $env:SUMAFILE_CRASH_SWEEPS = $originalSweeps
        $env:SUMAFILE_TEST_ROOT = $originalRoot
        $env:SUMAFILE_TEST_FILESYSTEM = $originalFormat
        if ($null -eq $originalEfs) { Remove-Item Env:SUMAFILE_EFS -ErrorAction SilentlyContinue }
        else { $env:SUMAFILE_EFS = $originalEfs }
    }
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
    $sizeMiB = if ($DevDrive) { 65536 } elseif ($FileSystem -eq 'refs') { 4096 } else { 512 }
    Invoke-DiskPart @("create vdisk file=`"$vhd`" maximum=$sizeMiB type=expandable")
    $imagePin = [SumaFile.TestDiskGuard]::Pin($vhd, $false, $false)
    Assert-FreeTestLetter
    [SumaFile.TestDiskGuard]::CheckImage($vhd, $imagePin, $false)
    $layout = @(
        "select vdisk file=`"$vhd`"",
        'attach vdisk',
        'create partition primary'
    )
    if (!$DevDrive) {
        $layout += "format fs=$FileSystem quick label=$label", "assign letter=$Letter"
    }
    Invoke-DiskPart $layout
    [SumaFile.TestDiskGuard]::CheckImage($vhd, $imagePin, $false)
    if ($DevDrive) { Initialize-TestDevDrive }
    Assert-TestVolume
    Invoke-TestSuite
    Assert-TestVolume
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
Write-Host "SUMAFILE_FILESYSTEM_VERIFIED $FileSystem"
