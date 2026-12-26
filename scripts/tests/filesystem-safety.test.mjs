import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import test from 'node:test';

const script = readFileSync(new URL('../test-on-filesystem.ps1', import.meta.url), 'utf8').replaceAll('\r\n', '\n');

test('filesystem qualification refuses reuse and only cleans up its own detached image', () => {
  assert.match(script, /\$id = \[guid\]::NewGuid\(\)[\s\S]*?GetTempPath\(\)\) "sumafile-\$id"/u);
  assert.match(script, /GetLogicalDrives\(\)[\s\S]*?Get-PSDrive -Name \$Letter/u);
  assert.match(script, /Open\(\$commands, 'CreateNew'/u);
  const main = script.slice(script.indexOf('$failure = $null'));
  let position = -1;
  for (const item of [
    'Assert-FreeTestLetter', '::CreateDirectoryW($scratch', '::Pin($scratch, $true, $false)',
    'if (Test-Path -LiteralPath $vhd) { throw', 'create vdisk file=', '::Pin($vhd, $false, $false)',
    'Assert-FreeTestLetter', '::CheckImage($vhd, $imagePin, $false)', "'attach vdisk'", 'assign letter=$Letter',
    '::CheckImage($vhd, $imagePin, $false)', 'Assert-TestVolume', 'Invoke-TestSuite',
    '} finally {', 'if ($null -ne $imagePin)', '::CheckImage($vhd, $imagePin, $false)', 'detach vdisk',
    '(Get-TestImage).Attached -ne $false', '::CheckImage($vhd, $imagePin, $true)', '$imagePin.Dispose()',
    '[IO.Directory]::Delete($scratch, $false)',
  ]) {
    position = main.indexOf(item, position + 1);
    assert.notEqual(position, -1, item);
  }
  assert.match(script, /expected.Volume != actual.Volume \|\| expected.Index != actual.Index[\s\S]*SetFileInformationByHandle\(current/u);
  assert.doesNotMatch(main, /Remove-Item/u);
  assert.doesNotMatch(script, /-Recurse|Remove-Item[^\n]*-Force|select disk\s+\d/iu);
});

// Exercise only the validation and test-environment functions. Never run
// the script, load native helpers, inspect a drive, call DiskPart or run Cargo.
function body(name) {
  const start = script.indexOf('function ' + name + ' {');
  const end = script.indexOf('\n}', start);
  assert.ok(start >= 0 && end > start, name);
  return script.slice(start, end + 2);
}

test('mock volumes must match the image and test settings survive success or failure', t => {
  const validation = [body('Get-TestImage'), body('Assert-TestVolume'), body('Invoke-TestSuite')].join('\n')
    .replaceAll('Get-DiskImage ', 'Get-FixtureImage ')
    .replaceAll('Get-Volume ', 'Get-FixtureVolume ')
    .replace(/& cargo test [^\n]+/u, 'Invoke-FixtureTests')
    .replace('Push-Location -LiteralPath $root', '$null = $null')
    .replace('Pop-Location', '$null = $null');
  assert.doesNotMatch(validation, /Get-DiskImage|Get-Volume|DiskPart|Add-Type|cargo|Location|TestDiskGuard/iu);
  const result = spawnSync('pwsh', ['-NoProfile', '-NonInteractive', '-Command', `
    $ErrorActionPreference = 'Stop'
    ${validation}
    $vhd = 'test.vhdx'
    $Letter = 'T'
    $label = 'SF12345678'
    $FileSystem = 'exfat'
    function Get-FixtureImage($ImagePath) {
        if ($ImagePath -ne $vhd) { throw 'Missing image path' }
        if ($fault -eq 'missing') { return }
        @{ ImagePath = $(if ($fault -eq 'path') { 'other.vhdx' } else { $vhd })
           Attached = $fault -ne 'detached' }
    }
    function Get-FixtureVolume($DiskImage, $DriveLetter) {
        $volume = @{ UniqueId = 'one'; DriveLetter = $Letter; FileSystem = 'exFAT'; FileSystemLabel = $label }
        if ($DiskImage) {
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
    foreach ($fault in 'ok','missing','path','detached','multiple','missing-id','other','letter','format','label') {
        $accepted = $false
        try { Assert-TestVolume; $accepted = $true } catch { if ($fault -eq 'ok') { throw } }
        if ($accepted -ne ($fault -eq 'ok')) { throw "Unexpected result for $fault" }
    }
    function Write-Outcome {}
    function Invoke-FixtureTests {
        if ($env:SUMAFILE_TEST_ROOT -ne 'T:\\' -or $env:SUMAFILE_EFS -ne 'required' -or
            $env:SUMAFILE_TEST_FILESYSTEM -ne 'exfat' -or $env:SUMAFILE_CRASH_SWEEPS -ne '1') { throw 'Incorrect test environment' }
        $script:ran = $true
        $script:LASTEXITCODE = $exitCode
    }
    foreach ($exitCode in 0, 1) {
        foreach ($prior in 'prior', $null) {
            $env:SUMAFILE_TEST_ROOT = $env:SUMAFILE_TEST_FILESYSTEM = $env:SUMAFILE_EFS = $env:SUMAFILE_CRASH_SWEEPS = $prior
            $script:ran = $failed = $false
            try { Invoke-TestSuite } catch { $failed = $true }
            if (!$script:ran -or $failed -ne ($exitCode -ne 0) -or
                $env:SUMAFILE_TEST_ROOT -ne $prior -or $env:SUMAFILE_TEST_FILESYSTEM -ne $prior -or $env:SUMAFILE_EFS -ne $prior -or
                $env:SUMAFILE_CRASH_SWEEPS -ne $prior) { throw 'Test environment was not restored' }
        }
    }
    'mock checks passed'
  `], { encoding: 'utf8' });
  if (result.error?.code === 'ENOENT') return t.skip('PowerShell 7 unavailable');
  assert.equal(result.status, 0, result.stderr);
  assert.match(result.stdout, /mock checks passed/u);
});
