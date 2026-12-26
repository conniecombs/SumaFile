#Requires -Version 7
<#
.SYNOPSIS
Run one supervised NTFS recovery step. Each invocation closes its handles
before the operator ejects a drive. See TRANSFER_VALIDATION.md.
#>
param(
    [Parameter(Mandatory)][ValidateSet('prepare','absent','replacement','return','reformatted')][string] $Phase,
    [Parameter(Mandatory)][ValidatePattern('\A(?-i:[A-Za-z])\z')][string] $Letter,
    [Parameter(Mandatory)][string] $State,
    [string] $ReplacementVolume
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\lib\physical-media.ps1"
. "$PSScriptRoot\lib\test-disk-guard.ps1"
$Letter = $Letter.ToUpperInvariant()
$Phase = $Phase.ToLowerInvariant()
$drive = $Letter + ':\'
if ($State -notmatch '\A[A-Za-z]:\\' -or [IO.Path]::GetFullPath($State) -ne $State -or
    [IO.Path]::GetPathRoot($State) -eq $drive -or
    [IO.DriveInfo]::new($State).DriveType -notin 'Fixed','Ram') {
    throw 'Use a new absolute scratch directory on a separate local fixed disk.'
}

function Invoke-RecoveryCase([string]$Step) {
    $env:SUMAFILE_REMOUNT_FOLDER = $drive + $leaf
    $env:SUMAFILE_REMOUNT_STATE = $State
    $env:SUMAFILE_REMOUNT_PHASE = $Step
    $test = 'interrupted::tests::remount::physical_media_remount'
    $output = & cargo test --manifest-path "$PSScriptRoot\..\Cargo.toml" --offline --locked -p sumafile-transfer --lib --all-features -- $test --exact --ignored --test-threads=1
    $output | Write-Host
    if ($LASTEXITCODE -or $output -cnotcontains "test $test ... ok") {
        throw "The $Step recovery check did not pass."
    }
}

function Assert-OriginalAbsent {
    if (Get-Disk -ErrorAction Stop | Where-Object { $_.UniqueId -eq $original.DiskId }) {
        throw 'The original physical disk is still present.'
    }
}

function Assert-Replacement {
    Assert-OriginalAbsent
    $part = @(Get-Partition -DriveLetter $Letter -ErrorAction Stop)
    if ($part.Count -ne 1) { throw 'Expected one replacement partition.' }
    $disk = @(Get-Disk -Partition $part[0] -ErrorAction Stop)
    $volume = @(Get-Volume -Partition $part[0] -ErrorAction Stop)
    if ($disk.Count -ne 1 -or $disk[0].BusType -ne 'File Backed Virtual' -or
        $disk[0].IsBoot -ne $false -or $disk[0].IsSystem -ne $false -or
        $volume.Count -ne 1 -or $volume[0].DriveLetter -ne $Letter -or
        $volume[0].FileSystem -ne 'NTFS' -or $volume[0].UniqueId -eq $original.VolumeId -or
        $volume[0].UniqueId -ne $ReplacementVolume -or
        $ReplacementVolume -notmatch '\A\\\\\?\\Volume\{[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12}\}\\\z') {
        throw 'Expected a different, explicitly selected disposable NTFS image.'
    }
}

function Invoke-MountedCase {
    $virtual = $Phase -eq 'replacement'
    if ($virtual) {
        Assert-Replacement
        Invoke-RecoveryCase 'empty'
        Assert-Replacement
        $folder = $ReplacementVolume + $leaf
    } else {
        Assert-SamePhysicalMedia -Expected $original -AfterReconnect:($Phase -eq 'return')
        if ($Phase -eq 'return') { Invoke-RecoveryCase 'identify' }
        $folder = $original.VolumeId + $leaf
    }
    if ($Phase -ne 'return' -and ![SumaFile.TestDiskGuard]::CreateDirectoryW($folder, [IntPtr]::Zero)) {
        throw 'Could not create an exclusive media test directory.'
    }
    $pin = [SumaFile.TestDiskGuard]::Pin($folder, $true, ($Phase -eq 'return'))
    try {
        if ($virtual) { Assert-Replacement }
        else { Assert-SamePhysicalMedia -Expected $original -AfterReconnect:($Phase -eq 'return') }
        Invoke-RecoveryCase $Phase
        if ($virtual) { Assert-Replacement }
        else { Assert-SamePhysicalMedia -Expected $original -AfterReconnect:($Phase -eq 'return') }
        if ($Phase -eq 'return') { [SumaFile.TestDiskGuard]::RemoveEmptyFolder($pin) }
    } finally {
        $pin.Dispose()
    }
    if ($Phase -eq 'return') {
        Assert-SamePhysicalMedia -Expected $original -AfterReconnect
        try {
            [IO.File]::GetAttributes($folder) | Out-Null
            throw 'The original test folder is still present.'
        } catch [IO.FileNotFoundException] {}
    }
}

$record = Join-Path $State 'medium.json'
if ($Phase -eq 'prepare') {
    $original = Get-PhysicalMediaEndpoint -Letter $Letter -FileSystem ntfs
    if (![SumaFile.TestDiskGuard]::CreateDirectoryW($State, [IntPtr]::Zero)) {
        throw 'The run requires a new local state directory.'
    }
    $id = [guid]::NewGuid().ToString('N')
    [IO.File]::WriteAllText($record, (@{id=$id; original=$original} | ConvertTo-Json))
} else {
    $run = [IO.File]::ReadAllText($record) | ConvertFrom-Json
    $original = $run.original
    $id = $run.id
    if ($id -cnotmatch '\A[a-f0-9]{32}\z' -or $original.Letter -cne $Letter -or
        $original.FileSystem -ne 'ntfs' -or $original.OrdinaryRefs -ne $false) {
        throw 'The supplied run does not match the selected media.'
    }
    $previous = @{absent='prepare'; replacement='absent'; return='replacement'; reformatted='replacement'}[$Phase]
    if ([IO.File]::ReadAllText("$State\$previous.ok") -cne $id) { throw 'Unexpected phase.' }
}

$leaf = 'SumaFile-Remount-' + $id
$prior = $env:SUMAFILE_REMOUNT_FOLDER, $env:SUMAFILE_REMOUNT_STATE, $env:SUMAFILE_REMOUNT_PHASE
try {
    if ($Phase -eq 'reformatted') {
        # Diagnostic for an independently reformatted device. Never open
        # the saved folder name or request a format from this script.
        Assert-SamePhysicalMedia -Expected $original -AfterReconnect
        Invoke-RecoveryCase $Phase
    } elseif ($Phase -eq 'absent') {
        Assert-OriginalAbsent
        if ([Environment]::GetLogicalDrives() -contains $drive) { throw 'The letter is still assigned.' }
        Invoke-RecoveryCase $Phase
    } else {
        Invoke-MountedCase
    }
    [IO.File]::WriteAllText("$State\$Phase.ok", $id)
    Write-Host "SUMAFILE_REMOUNT_VERIFIED $Phase"
} finally {
    $env:SUMAFILE_REMOUNT_FOLDER, $env:SUMAFILE_REMOUNT_STATE, $env:SUMAFILE_REMOUNT_PHASE = $prior
}
