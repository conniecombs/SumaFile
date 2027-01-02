// Synthetic administrative images only. Never launch Windows Installer.
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, realpathSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { test } from 'node:test';

function fixture(t) {
  const image = mkdtempSync(join(realpathSync.native(tmpdir()), 'sumafile msi image-'));
  t.after(() => rmSync(image, { recursive: true, force: true }));
  const app = join('Programs', 'SumaFile-WinUI');
  function add(relative) {
    const destination = join(image, relative);
    mkdirSync(dirname(destination), { recursive: true });
    writeFileSync(destination, 'inert');
  }
  function verify(reason) {
    const command = "$ErrorActionPreference = 'Stop'; Set-StrictMode -Version 3; . ./lib/msi-image.ps1; " +
      "Get-WinUIMsiPayload -Image $env:SF_TEST_IMAGE -MsiPath ./candidate.msi";
    const result = spawnSync('pwsh', ['-NoProfile', '-NonInteractive', '-Command', command], {
      cwd: join(import.meta.dirname, '..'), env: { ...process.env, SF_TEST_IMAGE: image },
      encoding: 'utf8', windowsHide: true, timeout: 20000 });
    if (result.error?.code === 'ENOENT' && process.platform !== 'win32') return t.skip('PowerShell unavailable');
    assert.ifError(result.error);
    if (reason) {
      assert.notEqual(result.status, 0);
      assert.match(result.stderr, reason);
    } else {
      assert.equal(result.status, 0, result.stderr);
      assert.equal(result.stdout.trim(), join(image, app));
    }
  }
  return { image, app, add, verify };
}

test('MSI image requires its database and host in the authored locations', t => {
  const { app, add, verify } = fixture(t);
  add(join(app, 'plugins', 'nested.dll'));
  verify(/Missing MSI image file/);
  add('candidate.msi');
  verify(/Missing MSI image file/);
  add(join(app, 'SumaFile.exe'));
  verify();
  add(join(app, 'nested', 'SumaFile.exe'));
  verify(/Unexpected additional MSI application/);
});

test('MSI image rejects siblings that share the application folder prefix', t => {
  const { app, add, verify } = fixture(t);
  add('candidate.msi');
  add(join(app, 'SumaFile.exe'));
  add(join(app + '-extra', 'unrelated.dll'));
  verify(/File outside the MSI application folder/);
});

test('only the expected administrative database may sit beside the application', t => {
  const { app, add, verify } = fixture(t);
  add('candidate.msi');
  add(join(app, 'SumaFile.exe'));
  add('other.msi');
  verify(/File outside the MSI application folder/);
});

test('MSI image rejects redirected entries before comparing the payload', t => {
  const { image, app, add, verify } = fixture(t);
  add('candidate.msi');
  add(join(app, 'SumaFile.exe'));
  symlinkSync(join(image, app), join(image, 'alias'), 'junction');
  verify(/Linked entry in administrative MSI image/);
});
