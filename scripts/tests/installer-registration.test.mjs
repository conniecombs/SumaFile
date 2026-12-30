import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { compileNsisProbe, nsisCompiler } from './nsis-probe.mjs';
import { missing, pwsh, root } from './powershell-fixture.mjs';

const packaging = join(root, 'packaging', 'winui');
const setup = readFileSync(join(packaging, 'sumafile-winui.nsi'), 'utf8');
const gate = readFileSync(join(packaging, 'RegistrationGate.nsh'), 'utf8');
const compiler = nsisCompiler();
const skip = missing || (!compiler && 'NSIS compiler unavailable');

test('Setup and Uninstall reserve the same user registration before acting on it', () => {
  assert.match(setup, /^!define SetupRegistration "Global\\SumaFile\.Setup\.v1"$/mu);
  assert.match(setup, /!insertmacro ParseUpdateHandoff\s+!insertmacro ReserveSetupRegistration\s+ReadRegStr/u);
  assert.match(setup, /Section "Uninstall"\s+!insertmacro ReserveSetupRegistration\s+Call un\.SetupOwnership/u);
  assert.doesNotMatch(gate, /\$(?:INSTDIR|EXEDIR|LOCALAPPDATA)/u);
});

test('a different target cannot bypass a busy registration or a conflicting Windows object', { skip }, t => {
  const scope = 'Global\\SumaFile.Probe.' + randomUUID();
  const probe = compileNsisProbe(t, [
    '!define SetupRegistration "' + scope + '"', gate,
    'Section', '  !insertmacro ReserveSetupRegistration', '  SetErrorLevel 0', 'SectionEnd',
  ].join('\n'));
  probe.check(0, {});
  // WindowsIdentity independently supplies the SID expected from NSIS.
  // Both objects are private to this test. Neither touches the real Setup lock.
  const result = pwsh(['-Command', `
    $ErrorActionPreference = 'Stop'
    $name = $env:SF_SCOPE + '.' + [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    foreach ($kind in 'mutex','event') {
      $owner = if ($kind -eq 'mutex') { [Threading.Mutex]::new($false, $name) }
               else { [Threading.EventWaitHandle]::new($false, 'ManualReset', $name) }
      try {
        $child = Start-Process -FilePath $env:SF_PROBE -ArgumentList "/S /D=$env:TEMP\\Another folder" -WindowStyle Hidden -PassThru -Wait
        if ($child.ExitCode -ne 3) { throw "Expected refusal for $kind, got $($child.ExitCode)" }
      } finally { $owner.Dispose() }
    }
  `], { timeout: 20_000, windowsHide: true, env: { ...process.env, SF_SCOPE: scope, SF_PROBE: join(probe.dir, 'probe.exe') } });
  assert.ifError(result.error);
  assert.equal(result.status, 0, result.stderr);
  probe.check(0, {}); // Releasing the prior owner allows another attempt.
});

test('the isolated NSIS lifecycle fixture compiles without a service launcher or production keys', { skip }, t => {
  const dir = mkdtempSync(join(realpathSync.native(tmpdir()), 'sf-lifecycle-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const id = randomUUID().replaceAll('-', '');
  const result = pwsh(['-Command', `
    $ErrorActionPreference = 'Stop'
    . ./scripts/lib/nsis-lifecycle.ps1
    New-NsisLifecycleSource -SourceDirectory "$PWD\\packaging\\winui" -Destination $env:SF_DIR -InstallDirectory "$env:SF_DIR\\My App" -Id $env:SF_ID
  `], { timeout: 15_000, env: { ...process.env, SF_DIR: dir, SF_ID: id } });
  assert.ifError(result.error);
  assert.equal(result.status, 0, result.stderr);
  const source = readFileSync(join(dir, 'fixture.nsi'), 'utf8');
  assert.doesNotMatch(source, /SumaFile-WinUI|UpdateCheckpoint\.nsh|VerifyUpdate|CreateShortCut|InstalledProcesses|\bExec(?:Wait|ToStack)?\b/iu);
  assert.ok(source.includes('Global\\SumaFile.Lifecycle.' + id));
  assert.ok(source.includes('Software\\SumaFile-NSIS-' + id));
  assert.ok(source.includes('Software\\SumaFile-MSI-' + id));
  const instructions = source.replace(/^\s*;[^\r\n]*/gmu, '');
  assert.match(instructions, /\$\{If\} \$UpdateCheckpoint != ""\s+Abort/u);

  // Compile only. Never run Setup or register a component.
  const payload = join(dir, 'payload');
  const stage = join(dir, 'setup-plugins');
  for (const [parent, ids] of [
    [join(payload, 'plugins'), ['sevenzip', 'remote', 'git']],
    [stage, ['textinspector', 'filemix', 'intelligentautotagger']],
  ]) {
    for (const name of ids) {
      const folder = join(parent, 'com.sumafile.' + name);
      mkdirSync(folder, { recursive: true });
      writeFileSync(join(folder, 'fixture.txt'), name);
    }
    writeFileSync(join(parent, 'bundled.json'), '[]');
  }
  writeFileSync(join(payload, 'host.txt'), 'fixture');
  const build = spawnSync(compiler, [
    '/V2', '/WX', '/NOCONFIG', '/DVERSION=1.0.1', '/DNUMERIC_VERSION=1.0.1',
    '/DPAYLOAD=' + payload, '/DSETUP_PLUGINS=' + stage, '/DOUTFILE=' + join(dir, 'fixture.exe'),
    '/DICON=' + join(packaging, 'icon.ico'), 'fixture.nsi',
  ], { cwd: dir, windowsHide: true, timeout: 15_000, encoding: 'utf8' });
  assert.ifError(build.error);
  assert.equal(build.status, 0, build.stdout + build.stderr);
});
