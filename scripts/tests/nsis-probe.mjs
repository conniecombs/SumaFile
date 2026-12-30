import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { existsSync, mkdtempSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

export function nsisCompiler() {
  if (process.platform !== 'win32') return;
  return [process.env['ProgramFiles(x86)'], process.env.ProgramFiles]
    .filter(Boolean).map(dir => join(dir, 'NSIS', 'makensis.exe')).find(path => existsSync(path));
}

// Compile only a decision probe with simulated inputs. Fail before compiling
// if a fixture accidentally retains registry access or process control.
export function compileNsisProbe(t, body) {
  // The account gate reads only the current process identity. Keep registry
  // access and every other advapi32 entry point out of executable probes.
  const checked = body.replace(/advapi32::(?:GetTokenInformation|ConvertSidToStringSidW)\(/gu, '(');
  assert.doesNotMatch(checked, /(?:advapi32|OpenProcess|TerminateProcess|WriteUninstaller|\bExec\w*|\b\w*Reg(?:Key|Str|DWORD|Value)|\bRMDir\b|\bDelete\b)/iu);
  const compiler = nsisCompiler();
  if (!compiler) return t.skip('NSIS compiler unavailable');
  const dir = mkdtempSync(join(realpathSync.native(tmpdir()), 'sf-nsis-probe-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  writeFileSync(join(dir, 'probe.nsi'), `
Unicode True
!include "FileFunc.nsh"
!include "LogicLib.nsh"
Name "SumaFile decision probe"
OutFile "probe.exe"
RequestExecutionLevel user
SilentInstall silent
${body}
`);
  const options = { cwd: dir, windowsHide: true, timeout: 15_000, encoding: 'utf8' };
  const build = spawnSync(compiler, ['/V2', '/WX', '/NOCONFIG', 'probe.nsi'], options);
  assert.ifError(build.error);
  assert.equal(build.status, 0, build.stdout + build.stderr);

  function check(expected, fixture, args = []) {
    const env = { ...process.env, ...fixture };
    const result = spawnSync(join(dir, 'probe.exe'), args, { ...options, env });
    assert.ifError(result.error);
    assert.equal(result.status, expected, JSON.stringify({ fixture, args }));
  }
  return { dir, check };
}
