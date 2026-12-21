import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { existsSync, mkdtempSync, readFileSync, readdirSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test, { after, before } from 'node:test';
import { fileURLToPath } from 'node:url';

const script = fileURLToPath(new URL('../expand-plugin-archive.ps1', import.meta.url));
const root = mkdtempSync(join(tmpdir(), "SumaFile's archive tests "));
after(() => rmSync(root, { recursive: true, force: true }));

const index = { name: 'set.json' };
const plugin = { name: 'plugins/com.sumafile.git/plugin.json' };
const paths = [index.name, plugin.name];
const unexpected = /Unexpected or duplicate plugin entry/u;
const link = /Link or directory/u;
const invalidLayout = /Invalid host archive layout/u;
const cases = [
  // Reverse the host order and cross the extractor's 64 KiB buffer boundary.
  { id: 'valid', entries: [{ ...plugin, repeat: 3000 }, index] },
  { id: 'bad-digest', badDigest: true, error: /SHA-256 mismatch/u },
  { id: 'malformed', malformed: true, error: /InvalidDataException|EndOfStreamException/u },
  { id: 'existing-destination', existing: true, error: /fresh extraction directory/u },
  { id: 'missing', entries: [index], error: /Missing plugin archive entries/u },
  { id: 'duplicate', entries: [index, plugin, index], error: unexpected },
  { id: 'extra', entries: [index, plugin, { name: 'extra.dll' }], error: unexpected },
  { id: 'case-mismatch', entries: [index, { name: plugin.name.toUpperCase() }], error: unexpected },
  { id: 'traversal', entries: [index, { name: '../escaped.dll' }], error: unexpected },
  { id: 'windows-traversal', entries: [index, { name: '..\\escaped.dll' }], error: unexpected },
  { id: 'unsafe-host-path', paths: [index.name, '../escaped.dll'], error: invalidLayout },
  { id: 'repeated-host-path', paths: [...paths, index.name], error: invalidLayout },
  { id: 'empty-entry', entries: [index, { ...plugin, repeat: 0 }], error: /Invalid plugin entry size/u },
  { id: 'over-budget', overBudget: true, error: /Invalid plugin entry size/u },
  // ExternalAttributes is a signed Int32. The high 16 bits carry the Unix file type.
  { id: 'symlink', entries: [index, { ...plugin, attributes: 0xa1ff << 16 }], error: link },
  { id: 'reparse-point', entries: [index, { ...plugin, attributes: 0x400 }], error: link },
  { id: 'directory', entries: [index, { ...plugin, attributes: 0x10 }], error: link },
];

let results;
before(() => {
  // One PowerShell launch for the whole matrix. The real extractor runs in its
  // own script scope for each independent ZIP, pin, allowlist and destination.
  const fixtures = cases.map(({ error, ...item }) => ({ entries: [index, plugin], paths, ...item }));
  results = JSON.parse(execFileSync(process.platform === 'win32' ? 'powershell.exe' : 'pwsh', [
    '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-Command', String.raw`
      $ErrorActionPreference = 'Stop'
      Add-Type -AssemblyName System.IO.Compression.FileSystem
      $results = @{}
      foreach ($case in ($env:SF_CASES | ConvertFrom-Json)) {
        $dir = [IO.Directory]::CreateDirectory((Join-Path $PWD $case.id)).FullName
        $archive = Join-Path $dir 'set.zip'
        $dest = Join-Path $dir 'out'
        if ($case.existing) {
          [void][IO.Directory]::CreateDirectory($dest)
          [IO.File]::WriteAllText((Join-Path $dest 'keep'), 'original')
        }
        if ($case.malformed) {
          [IO.File]::WriteAllText($archive, 'ZIP content without a central directory')
        } else {
          $zip = [IO.Compression.ZipFile]::Open($archive, 'Create')
          try {
            foreach ($file in $case.entries) {
              $entry = $zip.CreateEntry($file.name)
              if ($file.attributes) { $entry.ExternalAttributes = [int]$file.attributes }
              $count = if ($null -eq $file.repeat) { 1 } else { $file.repeat }
              $data = [Text.Encoding]::UTF8.GetBytes($file.name * $count)
              $stream = $entry.Open()
              try { $stream.Write($data, 0, $data.Length) } finally { $stream.Dispose() }
            }
          } finally { $zip.Dispose() }
        }
        if ($case.overBudget) {
          # In this comment-free ZIP the last six bytes start with the central directory
          # offset. Give the first entry the entire budget without allocating 512 MiB.
          $bytes = [IO.File]::ReadAllBytes($archive)
          $directory = [BitConverter]::ToInt32($bytes, $bytes.Length - 6)
          [BitConverter]::GetBytes([int]512MB).CopyTo($bytes, $directory + 24)
          [IO.File]::WriteAllBytes($archive, $bytes)
        }
        $sha = [Security.Cryptography.SHA256]::Create()
        try { $pin = [BitConverter]::ToString($sha.ComputeHash([IO.File]::ReadAllBytes($archive))).Replace('-', '').ToLowerInvariant() }
        finally { $sha.Dispose() }
        if ($case.badDigest) { $pin = '0' * 64 }
        $env:SF_ARCHIVE_PATHS = ConvertTo-Json -InputObject $case.paths -Compress
        $results[$case.id] = $null
        try { & $env:SF_EXTRACTOR -Archive $archive -Destination $dest -Sha256 $pin }
        catch {
          $results[$case.id] = if ($case.malformed) { $_.Exception.GetBaseException().GetType().Name }
                               else { $_.Exception.Message }
        }
      }
      $results | ConvertTo-Json -Compress`,
  ], { cwd: root, encoding: 'utf8', windowsHide: true,
    env: { ...process.env, SF_EXTRACTOR: script, SF_CASES: JSON.stringify(fixtures) } }));
});

for (const { id, entries, error, existing } of cases) {
  test('plugin archive extraction: ' + id, () => {
    const dir = join(root, id);
    const dest = join(dir, 'out');
    if (!error) {
      assert.equal(results[id], null);
      for (const { name, repeat = 1 } of entries) {
        assert.equal(readFileSync(join(dest, name), 'utf8'), name.repeat(repeat));
      }
      return;
    }
    assert.match(results[id], error);
    assert.equal(existsSync(join(dir, 'escaped.dll')), false);
    if (existing) {
      assert.deepEqual(readdirSync(dest), ['keep']);
      assert.equal(readFileSync(join(dest, 'keep'), 'utf8'), 'original');
    } else {
      assert.equal(existsSync(dest), false, 'rejected archive was partially extracted');
    }
  });
}
