import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import test from 'node:test';

// Run only the storage predicates. No disk, mount, file or transfer operations
// are needed, even on a Windows host with physical test media attached.
const helper = readFileSync(new URL('../lib/physical-media.ps1', import.meta.url), 'utf8')
  .replaceAll('Get-Partition ', 'Get-FixturePartition ')
  .replaceAll('Get-Disk ', 'Get-FixtureDisk ')
  .replaceAll('Get-Volume ', 'Get-FixtureVolume ');

function runFixture(t, checks) {
  assert.doesNotMatch(helper, /\b(?:Get-(?:Volume|Partition|Disk|Item|PSDrive)|Test-Path|Add-Type|DiskPart|Format-Volume|Remove-Item|New-Item|cargo)\b|\[.*IO\./iu);
  const result = spawnSync('pwsh', ['-NoProfile', '-NonInteractive', '-Command', String.raw`
    $ErrorActionPreference = 'Stop'
    ${helper}
    function Reset-Fixture {
        $script:part = [pscustomobject]@{
            DriveLetter = 'Q'; DiskNumber = 5; PartitionNumber = 1; Offset = 1MB; Size = 4GB
            IsReadOnly = $null; IsOffline = $false
        }
        $script:disk = [pscustomobject]@{
            Number = 5; BusType = 'USB'; UniqueId = 'card1'; HealthStatus = 'Healthy'
            IsOffline = $false; IsReadOnly = $false; IsBoot = $false; IsSystem = $false
        }
        $script:volume = [pscustomobject]@{
            UniqueId = '\\?\Volume{12345678-90ab-cdef-1234-567890abcdef}\'; DriveLetter = 'Q'
            DriveType = 'Removable'; FileSystem = 'exFAT'; HealthStatus = 'Healthy'; SizeRemaining = 1GB
        }
        $script:assigned = $volume
        $script:query = ''
        $script:volumeQueries = 0
    }
    function Get-FixturePartition($DriveLetter) {
        if ($DriveLetter -cne 'Q') { throw 'Wrong requested letter' }
        if ($query -eq 'missing-partition') { return }
        if ($query -eq 'extra-partition') { $part }
        $part
    }
    function Get-FixtureDisk($Partition) {
        if ($Partition -ne $part) { throw 'Wrong disk lookup' }
        if ($query -eq 'missing-disk') { return }
        if ($query -eq 'extra-disk') { $disk }
        $disk
    }
    function Get-FixtureVolume($Partition, $DriveLetter) {
        $script:volumeQueries++
        if ($Partition -eq $part) {
            if ($query -eq 'missing-volume') { return }
            if ($query -eq 'extra-volume') { $volume }
            return $volume
        }
        if ($DriveLetter -cne 'Q') { throw 'Wrong letter lookup' }
        if ($query -eq 'missing-letter') { return }
        if ($query -eq 'extra-letter') { $assigned }
        $assigned
    }
    function Read-Fixture {
        Get-PhysicalMediaEndpoint -Letter q -FileSystem exfat
    }
    function Expect-Rejection([string]$Name, [scriptblock]$Action) {
        try { & $Action | Out-Null } catch { return }
        throw "Unexpected acceptance of $Name"
    }
    ${checks}
    'media checks passed'
  `], { encoding: 'utf8', windowsHide: true });
  if (result.error?.code === 'ENOENT') return t.skip('PowerShell 7 unavailable');
  assert.equal(result.status, 0, result.error?.message ?? result.stderr);
  assert.match(result.stdout, /media checks passed/u);
}

test('physical media require a local hardware association before volume discovery', t => {
  runFixture(t, String.raw`
    foreach ($bus in 'USB','SD','MMC') {
        Reset-Fixture
        $disk.BusType = $bus
        $endpoint = Read-Fixture
        if ($endpoint.Letter -cne 'Q' -or $endpoint.FileSystem -cne 'exfat' -or
            $endpoint.VolumeId -ne $volume.UniqueId -or $endpoint.DiskId -ne 'card1' -or
            $endpoint.BusType -ne $bus -or $endpoint.OrdinaryRefs) { throw 'Incorrect endpoint' }
        Assert-SamePhysicalMedia -Expected $endpoint
    }
    foreach ($fault in 'missing-partition','extra-partition','missing-disk','extra-disk',
                        'missing-volume','extra-volume','missing-letter','extra-letter') {
        Reset-Fixture
        $script:query = $fault
        Expect-Rejection $fault { Read-Fixture }
        if ($fault -match 'partition|disk' -and $volumeQueries) { throw 'Unverified volume queried' }
    }
    foreach ($bus in 'NVMe','SATA','ATA','SAS','File Backed Virtual','Virtual','iSCSI','Unknown',$null) {
        Reset-Fixture
        $disk.BusType = $bus
        Expect-Rejection 'unsupported bus' { Read-Fixture }
        if ($volumeQueries) { throw 'Volume queried before validating hardware' }
    }
  `);
});

test('storage checks reject unsafe, mismatched or ambiguous metadata and changed media', t => {
  runFixture(t, String.raw`
    foreach ($mutate in @(
        { $part.DriveLetter = 'Z' }, { $part.DiskNumber = 7 }, { $part.PartitionNumber = $null },
        { $part.IsOffline = $true }, { $part.IsReadOnly = $true }, { $part.Offset = $null },
        { $disk.HealthStatus = 'Warning' }, { $disk.UniqueId = ' ' }, { $disk.IsOffline = $true },
        { $disk.IsBoot = $true }, { $disk.IsSystem = $true }, { $disk.IsReadOnly = $true },
        { $disk.IsReadOnly = $null },
        { $script:assigned = $volume.PSObject.Copy(); $assigned.UniqueId = 'other' },
        { $script:assigned = $volume.PSObject.Copy(); $assigned.FileSystem = 'NTFS' },
        { $script:assigned = $volume.PSObject.Copy(); $assigned.DriveLetter = 'Z' },
        { $volume.UniqueId = $assigned.UniqueId = 'invalid' }, { $volume.DriveType = 'Network' },
        { $volume.FileSystem = 'NTFS' }, { $volume.HealthStatus = 'Warning' }, { $volume.SizeRemaining = 255MB }
    )) {
        Reset-Fixture
        & $mutate
        Expect-Rejection "$mutate" { Read-Fixture }
    }
    foreach ($mutate in @(
        { $part.DiskNumber = $disk.Number = 6 }, { $disk.UniqueId = 'card2' }, { $disk.BusType = 'SD' },
        { $part.Offset = 2MB }, { $part.Size = 3GB }, { $part.PartitionNumber = 2 },
        { $volume.UniqueId = $assigned.UniqueId = '\\?\Volume{abcdef12-90ab-cdef-1234-567890abcdef}\' }
    )) {
        Reset-Fixture
        $before = Read-Fixture
        & $mutate
        $null = Read-Fixture
        Expect-Rejection "$mutate" { Assert-SamePhysicalMedia -Expected $before }
        if ($disk.Number -ne $before.DiskNumber) {
            Assert-SamePhysicalMedia -Expected $before -AfterReconnect
        } else {
            Expect-Rejection "reconnect $mutate" { Assert-SamePhysicalMedia -Expected $before -AfterReconnect }
        }
    }
  `);
});

test('remount checks are opt-in, never manage disks and only remove the empty returned folder', () => {
  const script = readFileSync(new URL('../test-media-remount.ps1', import.meta.url), 'utf8');
  assert.doesNotMatch(script, /Format-Volume|\b(?:Dis)?Mount-|Remove-Item|DiskPart|-Recurse|\.Delete\(/iu);
  assert.match(script, /'File Backed Virtual'/u);
  assert.match(script, /Invoke-RecoveryCase 'empty'[\s\S]+::CreateDirectoryW\(\$folder/u);
  assert.match(script, /--offline --locked [^\n]+--exact --ignored/u);
  assert.match(script, /if \(\$Phase -eq 'return'\) \{ \[SumaFile\.TestDiskGuard\]::RemoveEmptyFolder\(\$pin\) \}/u);
  assert.match(script, /finally \{\s+\$pin\.Dispose\(\)/u);
});

test('a fixed internal disk needs a separate ReFS request', t => {
  runFixture(t, String.raw`
    Reset-Fixture
    $volume.DriveType = 'Fixed'
    $null = Read-Fixture
    $disk.BusType = 'NVMe'
    Expect-Rejection 'non-ReFS request' { Get-PhysicalMediaEndpoint Q exfat -OrdinaryRefs }
    $volume.FileSystem = 'ReFS'
    Expect-Rejection 'internal media' { Get-PhysicalMediaEndpoint Q refs }
    foreach ($bus in 'NVMe','SAS','ATA','SATA','USB') {
        $disk.BusType = $bus
        $before = Get-PhysicalMediaEndpoint Q refs -OrdinaryRefs
        if (!$before.OrdinaryRefs) { throw 'Missing ReFS mode' }
        $volume.SizeRemaining -= 1MB
        Assert-SamePhysicalMedia -Expected $before
    }
    $volume.DriveType = 'Removable'
    Expect-Rejection 'non-fixed ReFS' { Get-PhysicalMediaEndpoint Q refs -OrdinaryRefs }
    $volume.DriveType = 'Fixed'
    $disk.BusType = 'File Backed Virtual'
    Expect-Rejection 'virtual ReFS' { Get-PhysicalMediaEndpoint Q refs -OrdinaryRefs }
  `);
});

test('the media runner rechecks the device and cleans up only the exact empty folder it pinned', () => {
  const script = readFileSync(new URL('../test-on-physical-media.ps1', import.meta.url), 'utf8');
  assert.doesNotMatch(script, /Format-Volume|(?:Dis)?Mount-|Remove-Item|DiskPart|-Recurse|\.Delete\(/iu);
  let prior = -1;
  for (const step of [
    'Get-PhysicalMediaEndpoint', 'Assert-ReFSMode', '$folder = $endpoint.VolumeId',
    '::CreateDirectoryW($folder', '::Pin($folder, $true, $true)', 'Assert-SamePhysicalMedia',
    'Invoke-TestSuite -FileSystem $endpoint.FileSystem -TestRoot $folder', 'Assert-SamePhysicalMedia',
    '::RemoveEmptyFolder($pin)', '$pin.Dispose()', 'Assert-SamePhysicalMedia', '::GetAttributes($folder)',
    'catch [IO.FileNotFoundException]', 'SUMAFILE_PHYSICAL_VERIFIED',
  ]) {
    prior = script.indexOf(step, prior + 1);
    assert.notEqual(prior, -1, step);
  }
});

// Exercise the real handles in TEMP only. Nothing is mounted or formatted.
test('a pinned test folder cannot be replaced and cleanup refuses unexpected files', { skip: process.platform !== 'win32' }, t => {
  const guard = fileURLToPath(new URL('../lib/test-disk-guard.ps1', import.meta.url));
  const result = spawnSync('pwsh', ['-NoProfile', '-NonInteractive', '-Command', String.raw`
    $ErrorActionPreference = 'Stop'
    . $env:SUMAFILE_GUARD
    $dir = Join-Path ([IO.Path]::GetTempPath()) ('SumaFile-Guard-' + [guid]::NewGuid().ToString('N'))
    if (![SumaFile.TestDiskGuard]::CreateDirectoryW($dir,[IntPtr]::Zero)) { throw 'create failed' }
    if ([SumaFile.TestDiskGuard]::CreateDirectoryW($dir,[IntPtr]::Zero)) { throw 'occupied path accepted' }
    $pin = [SumaFile.TestDiskGuard]::Pin($dir, $true, $true)
    try {
        $file = Join-Path $dir 'keep.txt'
        [IO.File]::WriteAllText($file, 'preserve')
        $renamed = $removed = $false
        try { [IO.Directory]::Move($dir, "$dir-other"); $renamed = $true } catch {}
        try { [SumaFile.TestDiskGuard]::RemoveEmptyFolder($pin); $removed = $true } catch {}
        if ($renamed -or $removed -or [IO.File]::ReadAllText($file) -ne 'preserve') { throw 'unexpected cleanup' }
        [IO.File]::Delete($file)
        [SumaFile.TestDiskGuard]::RemoveEmptyFolder($pin)
    } finally { $pin.Dispose() }
    if ([IO.Directory]::Exists($dir)) { throw 'folder remained' }
    'native cleanup passed'
  `], { encoding: 'utf8', windowsHide: true, env: { ...process.env, SUMAFILE_GUARD: guard } });
  if (result.error?.code === 'ENOENT') return t.skip('PowerShell 7 unavailable');
  assert.equal(result.status, 0, result.stderr);
  assert.match(result.stdout, /native cleanup passed/u);
});
