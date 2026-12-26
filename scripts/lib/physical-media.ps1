#Requires -Version 7

# Use Windows storage associations before opening any path. Cloud clients can
# advertise a removable drive and a familiar filesystem without a local disk.
function Get-PhysicalMediaEndpoint {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][ValidatePattern('\A(?-i:[a-zA-Z])\z')][string] $Letter,
        [Parameter(Mandatory)][ValidateSet('fat32','exfat','ntfs','refs')][string] $FileSystem,
        [switch] $OrdinaryRefs
    )

    $Letter = $Letter.ToUpperInvariant()
    $FileSystem = $FileSystem.ToLowerInvariant()
    if ($OrdinaryRefs -and $FileSystem -ne 'refs') { throw 'Ordinary ReFS requires a ReFS target.' }

    $parts = @(Get-Partition -DriveLetter $Letter -ErrorAction Stop)
    if ($parts.Count -ne 1) { throw "Expected one local partition assigned to $Letter." }
    $part = $parts[0]
    # Some USB partitions omit these flags. Their backing disk must still
    # affirm both states below, even when the partition has no override.
    if ([string]$part.DriveLetter -ne $Letter -or $null -eq $part.DiskNumber -or
        $part.PartitionNumber -lt 1 -or $null -eq $part.Offset -or $part.Size -lt 256MB -or
        $part.IsOffline -eq $true -or $part.IsReadOnly -eq $true) {
        throw "Cannot confirm a writable local partition on $Letter."
    }

    # An external USB disk can report DriveType Fixed. Its physical bus is
    # required regardless of that flag. Internal buses need a separate opt-in.
    $buses = if ($OrdinaryRefs) { 'SATA','ATA','SAS','NVMe','USB' } else { 'USB','SD','MMC' }
    $disks = @(Get-Disk -Partition $part -ErrorAction Stop)
    if ($disks.Count -ne 1) { throw "Expected one physical disk for $Letter." }
    $disk = $disks[0]
    if ($disk.Number -ne $part.DiskNumber -or $disk.BusType -notin $buses -or
        [string]::IsNullOrWhiteSpace($disk.UniqueId) -or $disk.HealthStatus -ne 'Healthy' -or
        $disk.IsOffline -ne $false -or $disk.IsReadOnly -ne $false -or
        $disk.IsBoot -ne $false -or $disk.IsSystem -ne $false) {
        throw "Cannot confirm a healthy, writable, non-system disk on $Letter with bus $($buses -join ', ')."
    }

    $volumes = @(Get-Volume -Partition $part -ErrorAction Stop)
    $assigned = @(Get-Volume -DriveLetter $Letter -ErrorAction Stop)
    if ($volumes.Count -ne 1 -or $assigned.Count -ne 1) { throw "Expected one mounted volume on $Letter." }
    $volumeId = [string]$volumes[0].UniqueId
    $driveType = [string]$volumes[0].DriveType
    if ($volumeId -notmatch '\A\\\\\?\\Volume\{[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12}\}\\\z' -or
        $driveType -notin 'Removable','Fixed' -or ($OrdinaryRefs -and $driveType -ne 'Fixed')) {
        throw "Expected a local volume GUID path and supported drive type on $Letter."
    }
    foreach ($volume in $volumes[0], $assigned[0]) {
        if ($volume.UniqueId -ne $volumeId -or $volume.DriveType -ne $driveType -or
            [string]$volume.DriveLetter -ne $Letter -or $volume.FileSystem -ne $FileSystem -or
            $volume.HealthStatus -ne 'Healthy' -or $volume.SizeRemaining -lt 256MB) {
            throw "Expected one healthy $FileSystem volume with at least 256 MiB free on $Letter."
        }
    }

    # A ReFS format alone cannot distinguish a Dev Drive. The runner checks
    # that property separately before testing an ordinary ReFS endpoint.
    [pscustomobject]@{
        Letter = $Letter
        FileSystem = $FileSystem
        OrdinaryRefs = [bool]$OrdinaryRefs
        VolumeId = $volumeId
        DriveType = $driveType
        DiskNumber = $disk.Number
        DiskId = [string]$disk.UniqueId
        BusType = [string]$disk.BusType
        PartitionNumber = $part.PartitionNumber
        Offset = $part.Offset
        Size = $part.Size
    }
}

function Assert-SamePhysicalMedia {
    [CmdletBinding()]
    param([Parameter(Mandatory)] $Expected, [switch] $AfterReconnect)

    $current = Get-PhysicalMediaEndpoint -Letter $Expected.Letter -FileSystem $Expected.FileSystem -OrdinaryRefs:$Expected.OrdinaryRefs
    foreach ($name in $current.PSObject.Properties.Name) {
        # Windows can assign a new ordinal when the same disk returns.
        if ($AfterReconnect -and $name -eq 'DiskNumber') { continue }
        if ($current.$name -ne $Expected.$name) {
            throw "Physical test media changed on $($Expected.Letter) ($name)."
        }
    }
}
