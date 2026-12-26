import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import test from 'node:test';

const script = ['lib/test-disk-guard.ps1', 'lib/test-vhd.ps1', 'lib/filesystem-suite.ps1', 'test-on-filesystem.ps1']
  .map(file => readFileSync(new URL('../' + file, import.meta.url), 'utf8').replaceAll('\r\n', '\n'))
  .join('\n');

test('filesystem qualification refuses reuse and only cleans up its own detached image', () => {
  assert.match(script, /\$id = \[guid\]::NewGuid\(\)[\s\S]*?GetTempPath\(\)\) "sumafile-\$id"/u);
  assert.match(script, /GetLogicalDrives\(\)[\s\S]*?Get-PSDrive -Name \$Letter/u);
  assert.match(script, /Open\(\$commands, 'CreateNew'/u);
  assert.match(script, /#Requires -RunAsAdministrator/u);
  assert.match(script, /\[ValidateSet\('exfat', 'fat32', 'refs'\)\]/u);
  assert.match(script, /if \(\$FileSystem -eq 'refs'\) \{ 65536 \} else \{ 512 \}/u);
  const main = script.slice(script.indexOf('$failure = $null'));
  let position = -1;
  for (const item of [
    'Assert-FreeTestLetter', '::CreateDirectoryW($scratch', '::Pin($scratch, $true, $false)',
    'if (Test-Path -LiteralPath $vhd) { throw', 'create vdisk file=', '::Pin($vhd, $false, $false)',
    'Assert-FreeTestLetter', '::CheckImage($vhd, $imagePin, $false)', "'attach vdisk'", 'assign letter=$Letter',
    '::CheckImage($vhd, $imagePin, $false)', '$volumeId = Get-VerifiedTestVolumeId',
    'Invoke-TestSuite -FileSystem $FileSystem -TestRoot $volumeId', '(Get-VerifiedTestVolumeId) -ne $volumeId',
    '} finally {', 'if ($null -ne $imagePin)', '::CheckImage($vhd, $imagePin, $false)', 'detach vdisk',
    '(Get-TestImage).Attached -ne $false', '::CheckImage($vhd, $imagePin, $true)', '$imagePin.Dispose()',
    '[IO.Directory]::Delete($scratch, $false)', 'throw $failure', 'SUMAFILE_FILESYSTEM_VERIFIED $mode',
  ]) {
    position = main.indexOf(item, position + 1);
    assert.notEqual(position, -1, item);
  }
  assert.match(script, /expected.Volume != actual.Volume \|\| expected.Index != actual.Index[\s\S]*SetFileInformationByHandle\(current/u);
  assert.doesNotMatch(main, /Remove-Item/u);
  assert.doesNotMatch(script, /-Recurse|Remove-Item[^\n]*-Force|select disk\s+\d/iu);
  const dev = body('Initialize-TestReFS');
  assert.match(dev, /Get-EmptyReFSPartition\s+Assert-FreeTestLetter\s+\[SumaFile\.TestDiskGuard\]::CheckImage\([^\n]+\)\s+\$options = @\{\}\s+if \(\$DevDrive\) \{ \$options.DevDrive = \$true \}\s+Format-Volume -Partition \$partition -FileSystem ReFS /u);
  assert.doesNotMatch(dev, /-DriveLetter|-Force/iu);
});

// Exercise only the validation and test-environment functions. Never run
// the script, load native helpers, inspect a drive, call DiskPart or run Cargo.
function body(name) {
  const start = script.indexOf('function ' + name + ' {');
  const end = script.indexOf('\n}', start);
  assert.ok(start >= 0 && end > start, name);
  return script.slice(start, end + 2);
}

test('ReFS formatting requires one empty, file-backed, non-system partition of the expected size', t => {
  const check = body('Get-EmptyReFSPartition')
    .replace('Get-Disk ', 'Get-FixtureDisk ')
    .replace('Get-Volume ', 'Get-FixtureVolume ');
  assert.doesNotMatch(check, /Get-Disk|Get-Volume|Format-Volume|DiskPart|Add-PartitionAccessPath/iu);
  const result = spawnSync('pwsh', ['-NoProfile', '-NonInteractive', '-Command', `
    $ErrorActionPreference = 'Stop'
    ${check}
    function Get-TestPartition {
        $size = switch ($fault) { 'small' { 4GB } 'large' { 65GB } default { 63GB } }
        @{ DiskNumber = 7; Size = $size }
    }
    function Get-FixtureDisk($Number) {
        if ($Number -ne 7) { throw 'Unexpected disk' }
        @{ BusType = $(if ($fault -eq 'physical') { 'NVMe' } else { 'File Backed Virtual' })
           IsBoot = $fault -eq 'boot'
           IsSystem = $fault -eq 'system' }
    }
    function Get-FixtureVolume($Partition) {
        if ($Partition.DiskNumber -ne 7) { throw 'Unexpected partition' }
        if ($fault -eq 'missing') { return }
        if ($fault -eq 'multiple') { @{ FileSystemType = 'Unknown' } }
        @{ FileSystemType = $(if ($fault -eq 'formatted') { 'NTFS' } else { 'Unknown' }) }
    }
    foreach ($fault in 'ok','physical','boot','system','formatted','small','large','missing','multiple') {
        $accepted = $false
        try { $accepted = (Get-EmptyReFSPartition).DiskNumber -eq 7 } catch { if ($fault -eq 'ok') { throw } }
        if ($accepted -ne ($fault -eq 'ok')) { throw "Unexpected result for $fault" }
    }
    'partition checks passed'
  `], { encoding: 'utf8' });
  if (result.error?.code === 'ENOENT') return t.skip('PowerShell 7 unavailable');
  assert.equal(result.status, 0, result.stderr);
  assert.match(result.stdout, /partition checks passed/u);
});

test('mock volumes must match the image and test settings survive success or failure', t => {
  const validation = [body('Get-TestImage'), body('Get-TestPartition'), body('Get-VerifiedTestVolumeId'), body('Invoke-TestSuite')].join('\n')
    .replaceAll('Get-DiskImage ', 'Get-FixtureImage ')
    .replaceAll('Get-Partition ', 'Get-FixturePartition ')
    .replaceAll('Get-Volume ', 'Get-FixtureVolume ')
    .replace(/& cargo test [^\n]+/u, 'Invoke-FixtureTests')
    .replace(/^    \$root = \[IO\.Path\].+$/mu, '$root = "mock"')
    .replace('Push-Location -LiteralPath $root', '$null = $null')
    .replace('Pop-Location', '$null = $null');
  assert.doesNotMatch(validation, /Get-DiskImage|Get-Partition|Get-Volume|DiskPart|Add-Type|cargo|Location|TestDiskGuard/iu);
  const result = spawnSync('pwsh', ['-NoProfile', '-NonInteractive', '-Command', `
    $ErrorActionPreference = 'Stop'
    ${validation}
    $vhd = 'test.vhdx'
    $Letter = 'T'
    $label = 'SF12345678'
    $validId = '\\\\?\\Volume{12345678-90ab-cdef-1234-567890abcdef}\\'
    $FileSystem = 'exfat'
    function Assert-ReFSMode($VolumeId, $Mode) {
        if ($VolumeId -ne $validId -or $fault -eq 'mode') { throw 'Unexpected mode' }
    }
    function Get-FixtureImage($ImagePath) {
        if ($ImagePath -ne $vhd) { throw 'Missing image path' }
        if ($fault -eq 'missing') { return }
        @{ ImagePath = $(if ($fault -eq 'path') { 'other.vhdx' } else { $vhd })
           Number = 7
           DevicePath = $(if ($fault -eq 'foreign') { 'other' } else { '\\\\.\\PhysicalDrive7' })
           Attached = $fault -ne 'detached' }
    }
    function Get-FixturePartition($DiskNumber) {
        if ($DiskNumber -ne 7) { throw 'Expected the disk number from the image' }
        if ($fault -eq 'extra') { @{ DiskNumber = 7 } }
        @{ DiskNumber = $(if ($fault -eq 'mismatch') { 6 } else { 7 }) }
    }
    function Get-FixtureVolume($Partition, $DriveLetter) {
        $volume = @{ UniqueId = $validId; DriveLetter = $Letter; FileSystem = $FileSystem.ToUpperInvariant(); FileSystemLabel = $label }
        if ($fault -eq 'wrong-root') { $volume.UniqueId = 'T:\\' }
        if ($Partition) {
            if ($fault -eq 'multiple') { $volume }
            if ($fault -eq 'missing-id') { $volume.UniqueId = '' }
        } else {
            if ($DriveLetter -ne $Letter) { throw 'Missing letter' }
            switch ($fault) {
                'other' { $volume.UniqueId = 'two' }
                'letter' { $volume.DriveLetter = 'U' }
                'format' { $volume.FileSystem = 'NTFS' }
                'label' { $volume.FileSystemLabel = 'foreign' }
            }
        }
        $volume
    }
    foreach ($FileSystem in 'fat32','exfat','refs') {
      foreach ($fault in 'ok','missing','path','detached','foreign','extra','mismatch','multiple','missing-id','wrong-root','other','letter','format','label') {
        $accepted = $false
        try { $accepted = (Get-VerifiedTestVolumeId) -eq $validId } catch { if ($fault -eq 'ok') { throw } }
        if ($accepted -ne ($fault -eq 'ok')) { throw "Unexpected result for $fault" }
      }
    }
    $FileSystem = 'refs'
    $fault = 'mode'
    $accepted = $false
    try { Get-VerifiedTestVolumeId; $accepted = $true } catch {}
    if ($accepted) { throw 'A Dev Drive was accepted as ordinary ReFS' }
    function Write-Outcome {}
    function Invoke-FixtureTests {
        if ($env:SUMAFILE_TEST_ROOT -ne $validId -or $env:SUMAFILE_EFS -ne 'required' -or
            $env:SUMAFILE_TEST_FILESYSTEM -ne $FileSystem -or $env:SUMAFILE_CRASH_SWEEPS -ne '1') { throw 'Incorrect test environment' }
        if (($filters -contains 'drive_without_streams_or_eas') -ne ($FileSystem -in 'fat32','exfat') -or
            $filters -notcontains 'on_the_test_drive::') { throw 'Incorrect filesystem filters' }
        $script:ran = $true
        $script:LASTEXITCODE = $exitCode
    }
    foreach ($FileSystem in 'fat32','exfat','refs','ntfs') {
      foreach ($exitCode in 0, 1) {
        foreach ($prior in 'prior', $null) {
            $env:SUMAFILE_TEST_ROOT = $env:SUMAFILE_TEST_FILESYSTEM = $env:SUMAFILE_EFS = $env:SUMAFILE_CRASH_SWEEPS = $prior
            $script:ran = $failed = $false
            try { Invoke-TestSuite -FileSystem $FileSystem -TestRoot $validId } catch { $failed = $true }
            if (!$script:ran -or $failed -ne ($exitCode -ne 0) -or
                $env:SUMAFILE_TEST_ROOT -ne $prior -or $env:SUMAFILE_TEST_FILESYSTEM -ne $prior -or $env:SUMAFILE_EFS -ne $prior -or
                $env:SUMAFILE_CRASH_SWEEPS -ne $prior) { throw 'Test environment was not restored' }
        }
      }
    }
    'mock checks passed'
  `], { encoding: 'utf8' });
  if (result.error?.code === 'ENOENT') return t.skip('PowerShell 7 unavailable');
  assert.equal(result.status, 0, result.stderr);
  assert.match(result.stdout, /mock checks passed/u);
});
