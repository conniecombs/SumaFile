import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import test from 'node:test';

const script = name => readFileSync(new URL('../' + name, import.meta.url), 'utf8').replaceAll('\r\n', '\n');
const disks = script('lib/fixed-remount-disks.ps1');
const controller = script('test-fixed-remount.ps1');

test('only the image helper runs elevated and it never launches tests or selects a physical disk', () => {
  assert.match(disks, /#Requires -RunAsAdministrator/u);
  assert.doesNotMatch(disks, /\b(?:cargo|dotnet|Invoke-Expression|Start-Process|Format-Volume|Remove-Item)\b|select disk /iu);
  assert.doesNotMatch(controller, /Invoke-DiskPart|Set-Partition|Format-Volume|-Recurse/iu);
  assert.match(controller, /assert-pilot-token\.ps1/u);
  assert.match(controller, /--ListTests[\s\S]+-Verb RunAs[\s\S]+& dotnet vstest .*--TestCaseFilter/u);
  assert.match(controller, /testName -cne \$test[\s\S]*outcome -cne 'Passed'/u);
  assert.match(disks, /if \(!\$Image\.Volume\) \{[^}]*create partition primary[^}]*format fs=ntfs/iu);
  assert.match(disks, /finally \{\s*foreach \(\$image in \$images\)[\s\S]*?Dismount-TestImage \$image\s*\[SumaFile\.TestDiskGuard\]::CheckImage\(\$image\.Path, \$image\.Pin, \$true\)/u);
});

test('a returning virtual disk must match its GUID and label before restoring a vacant letter', t => {
  // Extract only the predicate. Replace every storage operation before executing it.
  const restore = disks.match(/^function Restore-TestLetter\b[\s\S]*?^\}/mu)?.[0]
    .replace('Get-Volume ', 'Get-FixtureVolume ')
    .replace('Set-Partition ', 'Set-FixturePartition ')
    .replace('Add-PartitionAccessPath ', 'Add-FixtureAccessPath ')
    .replace('[SumaFile.TestDiskGuard]::CheckImage($Image.Path, $Image.Pin, $false)', 'Confirm-FixturePin');
  assert.ok(restore);
  assert.doesNotMatch(restore, /Get-Volume|Set-Partition|Add-PartitionAccessPath|TestDiskGuard|DiskPart|Add-Type/iu);
  const result = spawnSync('pwsh', ['-NoProfile', '-NonInteractive', '-Command', String.raw`
    $ErrorActionPreference = 'Stop'
    ${restore}
    $Letter = 'T'
    $image = [pscustomobject]@{Volume='owned'; Label='test'}
    $part = [pscustomobject]@{Id=42}
    function Get-FixtureVolume($Partition) {
        if ($Partition -ne $part) { throw 'wrong partition' }
        $volume
        if ($case -eq 'multiple') { $volume }
    }
    function Assert-FreeTestLetter {
        if ($case -eq 'occupied') { throw 'occupied' }
        $script:free = $true
    }
    function Confirm-FixturePin {
        if ($case -eq 'changed') { throw 'changed' }
        $script:pinned = $true
    }
    function Set-FixturePartition($InputObject, $NewDriveLetter) {
        if (!$pinned -or !$free -or $InputObject -ne $part -or $NewDriveLetter -ne 'T') { throw 'wrong letter' }
        $script:operation = 'set'
    }
    function Add-FixtureAccessPath($InputObject, $AccessPath) {
        if (!$pinned -or !$free -or $InputObject -ne $part -or $AccessPath -ne 'T:\') { throw 'wrong path' }
        $script:operation = 'add'
    }
    foreach ($case in 'missing','remapped','same','multiple','wrongId','label','format','removable','occupied','changed') {
        $volume = [pscustomobject]@{ UniqueId='owned'; FileSystemLabel='test'; FileSystem='NTFS'; DriveType='Fixed'; DriveLetter='H' }
        $free = $pinned = $false
        $operation = 'none'
        switch ($case) {
            missing { $volume.DriveLetter = [char]0 }
            same { $volume.DriveLetter = 'T' }
            wrongId { $volume.UniqueId = 'other' }
            label { $volume.FileSystemLabel = 'other' }
            format { $volume.FileSystem = 'FAT32' }
            removable { $volume.DriveType = 'Removable' }
        }
        $rejected = $false
        try { Restore-TestLetter $image $part } catch { $rejected = $true }
        $expected = @{missing='add'; remapped='set'; same='none'}[$case]
        if ($expected) {
            if ($rejected -or $operation -ne $expected) { throw "Expected $expected for $case" }
        } elseif (!$rejected -or $operation -ne 'none') { throw "Unsafe assignment for $case" }
    }
    'fixture checks passed'
  `], { encoding: 'utf8', windowsHide: true });
  if (result.error?.code === 'ENOENT') return t.skip('PowerShell 7 unavailable');
  assert.equal(result.status, 0, result.stderr);
  assert.match(result.stdout, /fixture checks passed/u);
});
