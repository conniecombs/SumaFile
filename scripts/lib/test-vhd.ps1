# Shared by disposable image runners. The caller owns and pins $scratch
# and $vhd, and supplies the expected $Letter, $label and $FileSystem.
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

function Get-VerifiedTestVolumeId {
    $partition = Get-TestPartition
    $volumes = @(Get-Volume -Partition $partition -ErrorAction Stop)
    $assigned = @(Get-Volume -DriveLetter $Letter -ErrorAction Stop)
    if ($volumes.Count -ne 1 -or $assigned.Count -ne 1 -or
        $volumes[0].UniqueId -notmatch '\A\\\\\?\\Volume\{[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12}\}\\\z' -or
        $volumes[0].UniqueId -ne $assigned[0].UniqueId -or
        $assigned[0].DriveLetter -ne $Letter -or $assigned[0].FileSystem -ne $FileSystem -or
        $assigned[0].FileSystemLabel -ne $label) {
        throw "Expected $label ($FileSystem) on $Letter. Found $($assigned[0].FileSystemLabel) ($($assigned[0].FileSystem)), image volume '$($volumes[0].UniqueId)', assigned '$($assigned[0].UniqueId)'."
    }
    if ($FileSystem -eq 'refs') { Assert-ReFSMode $assigned[0].UniqueId $DevDrive }
    return $volumes[0].UniqueId
}
