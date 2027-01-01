import assert from 'node:assert/strict';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { missing, pwsh, root } from './powershell-fixture.mjs';

test('Setup, WinUI and the portable launcher use one startup protocol and verify the original payload', () => {
  const reader = readFileSync(join(root, 'src-winui/SimpleFile.Core/UpdateActivation.cs'), 'utf8');
  const launcher = readFileSync(join(root, 'scripts/verify-winui-packages.ps1'), 'utf8');
  const setup = readFileSync(join(root, 'crates/simplefile-core/src/updater/ownership/activation.rs'), 'utf8');
  for (const source of [reader, launcher, setup]) {
    assert.ok(source.includes('SUMAFILE_SETUP_ACTIVATION'));
    assert.match(source, /Local\\{1,2}SumaFile\.SetupActivation\.v1\./u);
    assert.ok(source.includes('Ready') && source.includes('Failed'));
  }
  assert.match(launcher, /\$failed\.WaitOne\(0\)[\s\S]+?\$ready\.WaitOne\(0\)/u);
  assert.match(launcher, /Test-LocalLauncher \$project \$expected/u);
  assert.match(launcher, /Assert-PayloadMatches 'Portable files after closing' \$folder \$Expected/u);
});

test('portable startup failures report exit state and the last safe timing marker', { skip: missing }, t => {
  const profile = mkdtempSync(join(tmpdir(), 'sumafile-launch-'));
  t.after(() => rmSync(profile, { recursive: true, force: true }));
  const stamp = '[2026-12-27T23:37:10.6992962-06:00]';
  writeFileSync(join(profile, 'startup-timing.log'), [
    `${stamp} BackendSession.Start.ready total_ms=124.7 delta_ms=124.7`,
    `${stamp} MainWindow.Connect.first-sync total_ms=432.0 delta_ms=124.7`,
    `${stamp} MainWindow.Connect.ready interrupted before measurement`,
    'User file content, paths and exception messages must stay private.',
  ].join('\n'));
  const run = pwsh(['-NonInteractive', '-Command', String.raw`
    $ErrorActionPreference = 'Stop'
    Set-StrictMode -Version 3
    . ./scripts/lib/smoke-processes.ps1
    $dir = $env:LAUNCH_TEST_PROFILE
    Get-SumaFileLaunchStatus $null (Join-Path $dir missing)
    Get-SumaFileLaunchStatus (Get-Process -Id $PID) $dir
    $info = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path, '-NoProfile -NonInteractive -Command "exit 3"')
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $child = [Diagnostics.Process]::Start($info)
    try {
        $child.WaitForExit()
        Get-SumaFileLaunchStatus $child $dir
    } finally { $child.Dispose() }
  `], { env: { ...process.env, LAUNCH_TEST_PROFILE: profile } });
  assert.equal(run.status, 0, run.stderr || run.stdout);
  assert.deepEqual(run.stdout.trim().split(/\r?\n/u), [
    'process not observed, no timing marker',
    'process running, MainWindow.Connect.first-sync',
    'process exited with code 3, MainWindow.Connect.first-sync',
  ]);
});
