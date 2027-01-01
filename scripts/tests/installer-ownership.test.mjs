// F15 and F16 of the audit of 2026-12-09. The NSIS uninstaller removes its whole folder, so the installer must
// never put SumaFile into a folder that holds somebody's files; and nothing is ended before the user has chosen to
// install. The Windows probe compiles only the read-only decision with a synthetic registration.
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { compileNsisProbe } from './nsis-probe.mjs';

const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const nsis = readFileSync(join(root, 'packaging', 'winui', 'sumafile-winui.nsi'), 'utf8');
const ownership = readFileSync(join(root, 'packaging', 'winui', 'SetupOwnership.nsh'), 'utf8');
const host = readFileSync(join(root, 'packaging', 'winui', 'SetupHost.nsh'), 'utf8');
const checkpoint = readFileSync(join(root, 'packaging', 'winui', 'UpdateCheckpoint.nsh'), 'utf8');
const processes = readFileSync(join(root, 'packaging', 'winui', 'InstalledProcesses.nsh'), 'utf8');
const product = readFileSync(join(root, 'packaging', 'winui', 'Product.wxs'), 'utf8');
const smoke = readFileSync(join(root, 'scripts', 'smoke-winui-nsis.ps1'), 'utf8');
const section = name => {
  const start = nsis.indexOf(`Section "${name}"`);
  assert.ok(start >= 0, `the script has the section ${name}`);
  // Keep the ordering checks on SetOutPath and File in the actual install section.
  const body = /^!macro ExtractSetupHost ROOT\r?\n([\s\S]*?)^!macroend/mu.exec(host)?.[1];
  assert.ok(body);
  return nsis.slice(start, nsis.indexOf('SectionEnd', start))
    .replace('!insertmacro ExtractSetupHost "$INSTDIR"', () => body.replaceAll('${ROOT}', '$INSTDIR'));
};

test('only extracted NSIS setup may supply a root uninstaller', () => {
  const build = readFileSync(join(root, 'scripts', 'build-winui-release.ps1'), 'utf8');
  const verify = readFileSync(join(root, 'scripts', 'verify-winui-packages.ps1'), 'utf8');
  for (const script of [build, verify]) assert.match(script, /lib\\payload-ownership\.ps1/u);
  assert.match(build, /New-WinUIPayload -PublishDir [^\n]+\s+Assert-WinUIPayloadOwnership -Path \$payloadDir/u);
  assert.match(verify, /Assert-WinUIPayloadOwnership -Path \$payload\s+\$expected = Read-Payload \$payload/u);
  assert.match(verify, /if \(-not \$Nsis\) \{ Assert-WinUIPayloadOwnership -Path \$Path \}/u);
  assert.match(verify, /Assert-PayloadMatches 'NSIS setup' [^\n]* -Nsis/u);
  for (const label of ['Portable ZIP', 'MSI', 'Staged WinUI payload']) {
    const call = verify.split(/\r?\n/u).find(line => line.includes("Assert-PayloadMatches '" + label + "'"));
    assert.ok(call);
    assert.doesNotMatch(call, /-Nsis/u);
  }
});

test('the candidate rechecks the original payload and both runs after installer extraction', () => {
  const verify = readFileSync(join(root, 'scripts', 'verify-winui-packages.ps1'), 'utf8');
  const extraction = verify.indexOf("Assert-PayloadMatches 'MSI' $msiPayload $installerFiles");
  const report = verify.indexOf('Out-File -LiteralPath $CandidateReport');
  assert.ok(extraction >= 0 && report > extraction);
  const checks = verify.slice(extraction, report);
  assert.match(checks, /Assert-PayloadMatches 'Staged WinUI payload' \$payload \$expected/u);
  assert.match(checks, /Assert-CandidateRunsUnchanged \$BackgroundResults \$PilotResults \$source \$expected \$runs/u);
});

test('the shared payload guard refuses a root marker and leaves nested files alone', t => {
  const dir = mkdtempSync(join(tmpdir(), 'sumafile-ownership-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const check = () => spawnSync('pwsh', ['-NoProfile', '-Command',
    '. ./scripts/lib/payload-ownership.ps1; try { Assert-WinUIPayloadOwnership -Path $env:TEST_PAYLOAD } ' +
    'catch { [Console]::Error.WriteLine($_.Exception.Message); exit 1 }'],
    { cwd: root, encoding: 'utf8', env: { ...process.env, TEST_PAYLOAD: dir } });
  const nested = join(dir, 'plugin');
  mkdirSync(nested);
  writeFileSync(join(nested, 'uninstall.exe'), 'nested');
  const clean = check();
  if (clean.error?.code === 'ENOENT') return t.skip('PowerShell 7 is unavailable');
  assert.equal(clean.status, 0, clean.stderr);
  const marker = join(dir, 'Uninstall.EXE');
  writeFileSync(marker, 'foreign');
  const refused = check();
  assert.notEqual(refused.status, 0);
  assert.match(refused.stderr, /reserved for NSIS/u);
  assert.equal(readFileSync(marker, 'utf8'), 'foreign');
  rmSync(marker);
  mkdirSync(marker);
  assert.notEqual(check().status, 0);
  rmSync(marker, { recursive: true });
  mkdirSync(join(dir, 'SumaFile.Setup.pending'));
  assert.notEqual(check().status, 0);
  assert.equal(readFileSync(join(nested, 'uninstall.exe'), 'utf8'), 'nested');
});

test('Setup requires ownership before stopping processes or writing to an existing folder', () => {
  const install = section('SumaFile (required)');
  const check = install.indexOf('Call SetupOwnership');
  assert.ok(check >= 0);
  assert.match(install, /Call SetupOwnership\s+\$\{If\} \$0 == "registered"\s+Call EnterMaintenance\s+Call SetupOwnership\s+StrCmp \$0 "registered" 0 foreign\s+\$\{If\} \$UpdateCheckpoint != ""/u);
  assert.match(install, /Call WaitForInstalledProcesses\s+!insertmacro VerifyUpdateCheckpoint "\$\{PAYLOAD\}\\simplefile-service\.exe"\s+!insertmacro VerifyUpdateSource\s+Call RequireUpdateChoices\s+\$\{Else\}\s+Call StopInstalledProcesses\s+\$\{EndIf\}/u);
  assert.ok(nsis.includes('!insertmacro DefineProcessScan "WaitForInstalledProcesses" "wait"'));
  assert.match(install, /Call StopInstalledProcesses[\s\S]*?Call SetupOwnership\s+StrCmp \$0 "registered" 0 foreign/u);
  assert.match(install, /\$\{ElseIf\} \$0 == "fresh"\s+StrCmp \$UpdateRequested 1 foreign\s+CreateDirectory "\$INSTDIR"\s+Call EnterMaintenance\s+Call SetupOwnership\s+StrCmp \$0 "fresh" 0 foreign\s+\$\{Else\}\s+foreign:\s+MessageBox .*\/SD IDOK\s+SetErrorLevel 2\s+Abort/u);
  for (const prefix of ['', 'un.']) {
    assert.ok(nsis.includes('!insertmacro DefineSetupOwnership "' + prefix + '"'));
  }
  for (const value of ['InstallLocation', 'UninstallString', 'InstallDir']) {
    assert.match(ownership, new RegExp('ReadRegStr .* HKCU .* "' + value + '"', 'u'));
  }
  for (const [, target] of install.matchAll(/RMDir \/r "([^"]+)"/gu)) {
    assert.ok(ownership.includes('CheckSetupEntry "' + target + '" 16 1'), 'inspect ' + target);
  }
  assert.doesNotMatch(ownership, /\b(?:WriteRegStr|Delete|RMDir|Exec|TerminateProcess)\b/u);
  // Before anything is written or removed there.
  for (const later of ['RMDir /r "$INSTDIR\\tools\\7zip"', 'SetOutPath "$INSTDIR"', 'File /r', 'Call StopInstalledProcesses']) {
    assert.ok(install.indexOf(later) > check, `the folder is checked before ${later}`);
  }
});

test('checked updates run the new readers from private staging and refuse a failed source check', () => {
  assert.match(nsis, /!include "SetupHost\.nsh"/u);
  assert.doesNotMatch(host + checkpoint, /\$INSTDIR|WriteReg|RMDir|Delete |StopInstalledProcesses/u);
  assert.match(checkpoint, /!ifdef SETUP_INVENTORY\s+!insertmacro ExtractSetupHost "\$PLUGINSDIR\\checkpoint"[\s\S]*?IfErrors checkpointFailed\s+nsExec::ExecToStack .*"\$PLUGINSDIR\\checkpoint\\simplefile-service\.exe" --verify-setup-trial \$UpdateCheckpoint/u);
  assert.match(checkpoint, /StrCmp \$0 "0" checkpointPassed\s+checkpointFailed:\s+SetErrorLevel 6\s+Abort /u);
  assert.match(checkpoint, /!macro VerifyUpdateSource\s+!ifdef SETUP_INVENTORY\s+nsExec::ExecToStack .*"\$PLUGINSDIR\\checkpoint\\simplefile-service\.exe" --verify-setup-source \$UpdateCheckpoint \$UpdateSource'\s+Pop \$0\s+Pop \$UpdateContinuity\s+StrCmp \$0 "0" 0 sourceFailed/u);
  assert.match(checkpoint, /!insertmacro RequireUpdateHex \$UpdateContinuity 64 sourceFailed\s+Goto sourcePassed\s+sourceFailed:\s+!endif\s+SetErrorLevel 6\s+Abort /u);
  assert.match(checkpoint, /SetOutPath "\$PLUGINSDIR\\checkpoint"\s+IfErrors targetFailed\s+nsExec::ExecToStack .*"\$PLUGINSDIR\\checkpoint\\simplefile-service\.exe" --verify-setup-target \$UpdateCheckpoint \$UpdateContinuity'/u);
  assert.match(nsis, /Section -Register\s+!insertmacro VerifyUpdateTarget\s+SetOutPath "\$INSTDIR"\s+!insertmacro SavePlugin/u);
  assert.match(nsis, /Function \.onInstSuccess\s+!insertmacro ReleaseInstallationDirectory\s+!insertmacro ReleaseInstallationGate\s+\$\{If\} \$UpdateCheckpoint != ""\s+!insertmacro ActivateCheckedSetup\s+Return\s+\$\{EndIf\}/u);
  assert.match(checkpoint, /--activate-setup \$UpdateCheckpoint \$UpdateActivation'/u);
});

test('the compiled V2 gate requires a continuity proof and a verified target before registration', t => {
  const handoff = readFileSync(join(root, 'packaging', 'winui', 'UpdateHandoff.nsh'), 'utf8');
  // Simulate only external inputs. No files are installed and no process,
  // directory or registry operation is left in the compiled decision.
  const guards = checkpoint.slice(checkpoint.indexOf('!macro VerifyUpdateSource'))
    .replace(/nsExec::ExecToStack .*--verify-setup-source .*/u,
      'ReadEnvStr $0 SF_PROOF\nPush $0\nReadEnvStr $0 SF_SOURCE\nPush $0')
    .replace(/nsExec::ExecToStack .*--verify-setup-target .*/u,
      'ReadEnvStr $0 SF_ACTIVATION_PROOF\nPush $0\nReadEnvStr $0 SF_TARGET\nPush $0')
    .replace(/nsExec::ExecToStack .*--activate-setup .*/u,
      'ReadEnvStr $0 SF_RESULT\nPush $0\nReadEnvStr $0 SF_STARTUP\nPush $0')
    .replaceAll('SetOutPath "$PLUGINSDIR\\checkpoint"', 'ClearErrors');
  const probe = compileNsisProbe(t, `
    !define SETUP_INVENTORY fixture
    Var UpdateContinuity
    Var UpdateActivation
    Var UpdateRequested
    ${handoff}
    ${guards}
    Function SetupOwnership
      ReadEnvStr $0 SF_OWNER
    FunctionEnd
    Function UpdateChoicesMatch
      ReadEnvStr $0 SF_CHOICES
    FunctionEnd
    Section
      \${GetParameters} $R0
      !insertmacro ParseUpdateHandoff
      \${If} $UpdateCheckpoint != ""
        !insertmacro VerifyUpdateSource
      \${EndIf}
      !insertmacro VerifyUpdateTarget
      SetErrorLevel 0
      \${If} $UpdateCheckpoint != ""
        !insertmacro ActivateCheckedSetup
      \${EndIf}
    SectionEnd
  `);
  if (!probe) return;
  const args = ['/S', '/SumaFileUpdateV2=' + 'a'.repeat(192)];
  const good = { SF_SOURCE: '0', SF_PROOF: 'b'.repeat(64), SF_OWNER: 'registered', SF_CHOICES: '1', SF_TARGET: '0',
    SF_ACTIVATION_PROOF: 'c'.repeat(64), SF_STARTUP: '0' };
  probe.check(0, good, args);
  probe.check(11, { ...good, SF_RESULT: 'restored' }, args);
  probe.check(10, { ...good, SF_RESULT: 'unexpected' }, args);
  probe.check(10, { ...good, SF_STARTUP: 'timeout', SF_RESULT: 'restored' }, args);
  for (const proof of ['', 'a'.repeat(63), 'A'.repeat(64), good.SF_PROOF + ' ', 'a'.repeat(63) + '"']) {
    probe.check(6, { ...good, SF_PROOF: proof }, args);
    probe.check(8, { ...good, SF_ACTIVATION_PROOF: proof }, args);
  }
  for (const status of ['1', 'error', 'timeout', '']) probe.check(10, { ...good, SF_STARTUP: status }, args);
  probe.check(6, { ...good, SF_SOURCE: '1' }, args);
  probe.check(6, good, ['/S', '/SumaFileUpdateV2=' + 'A'.repeat(192)]);
  for (const changed of [{ SF_OWNER: 'fresh' }, { SF_CHOICES: '0' }, { SF_TARGET: '1' }, { SF_TARGET: 'timeout' }]) {
    probe.check(8, { ...good, ...changed }, args);
  }
  probe.check(0, { SF_TARGET: '1' }, ['/S', '/SumaFileUpdate']);
  probe.check(0, { SF_TARGET: '1' }, ['/S']);
});

test('the uninstaller removes its folder whole only because of that check, and the script says so', () => {
  const uninstall = section('Uninstall');
  assert.match(uninstall, /Call un\.SetupOwnership\s+\$\{If\} \$0 == "registered"\s+Call un\.EnterMaintenance\s+Call un\.SetupOwnership\s+StrCmp \$0 "registered" 0 invalid\s+Call un\.StopInstalledProcesses/u);
  assert.match(uninstall, /Call un\.StopInstalledProcesses\s+Call un\.SetupOwnership[\s\S]*?\$\{If\} \$0 != "registered"[\s\S]*?Abort[\s\S]*?DeleteShortcut/u);
  assert.match(uninstall, /RMDir \/r "\$INSTDIR"/u);
  assert.match(nsis, /; The uninstaller removes \$INSTDIR whole[^\n]*\n(?:\s*;[^\n]*\n)*/u);
});

test('compiled preflight rejects marker copies, stale registration, redirects and MSI overlap', t => {
  // Stub the OS reads, keeping the production handling of missing keys,
  // access denied and incomplete owner records in the compiled probe.
  const stub = ownership
    .replace(/System::Call 'advapi32::RegOpenKeyExW[^']+'/u, 'ReadEnvStr $2 "${KEY}"')
    .replace(/System::Call 'advapi32::RegCloseKey[^']+'/u, '')
    .replace(/ReadRegStr (\$R\d) HKCU \S+ "(\w+)"/gu, 'ReadEnvStr $1 SF_$2');
  const probe = compileNsisProbe(t, `
!define PluginKey SF_NSIS_KEY
!define MsiKey SF_MSI_KEY
${stub}
!insertmacro DefineSetupOwnership ""
Section
  ReadEnvStr $INSTDIR SF_ROOT
  Call SetupOwnership
  StrCmp $0 "fresh" 0 +2
  SetErrorLevel 20
  StrCmp $0 "registered" 0 +2
  SetErrorLevel 21
  StrCmp $0 "refused" 0 +2
  SetErrorLevel 22
SectionEnd
`);
  if (!probe) return;
  const { dir } = probe;
  const target = join(dir, 'My SumaFile Ω');
  const msi = target + ' MSI';
  const fresh = 20, registered = 21, refused = 22;
  function check(expected, folder = target, owner = folder, msiDir = '', uninstall = owner ? '"' + join(owner, 'uninstall.exe') + '"' : '') {
    probe.check(expected, {
      SF_ROOT: folder, SF_NSIS_KEY: owner || uninstall ? '0' : '2', SF_MSI_KEY: msiDir ? '0' : '2',
      SF_InstallLocation: owner, SF_UninstallString: uninstall, SF_InstallDir: msiDir,
    });
  }
  for (const key of ['SF_NSIS_KEY', 'SF_MSI_KEY']) {
    for (const code of ['5', '0']) { // Access denied or a present key without values.
      probe.check(refused, {
        SF_ROOT: target, SF_NSIS_KEY: '2', SF_MSI_KEY: '2', [key]: code,
        SF_InstallLocation: '', SF_UninstallString: '', SF_InstallDir: '',
      });
    }
  }
  check(fresh, target, '');
  check(refused, target, msi);
  check(refused, target, target, '', '');
  check(refused, target, '', '', '"' + join(target, 'uninstall.exe') + '"');
  mkdirSync(target);
  check(fresh, target, '');
  check(fresh, target, target);
  check(refused, target, msi);
  check(refused, target, '', target);
  writeFileSync(join(target, 'notes.txt'), 'preserve');
  check(refused);
  for (const name of ['uninstall.exe', 'simplefile-service.exe', 'SimpleFile.exe']) {
    writeFileSync(join(target, name), 'inert');
  }
  check(registered);
  writeFileSync(join(target, 'SumaFile.exe'), 'inert');
  check(registered);
  check(refused, target, '');
  check(refused, target, msi);
  check(refused, target, target, '', '"' + join(msi, 'uninstall.exe') + '"');
  mkdirSync(msi);
  check(registered, target, target, msi);
  check(refused, target, target, target + '\\');
  check(refused, target, target, dir);
  check(refused, target, target, join(target, 'child'));
  mkdirSync(join(target, 'child'));
  check(refused, join(target, 'child'), target);
  check(refused, join(target, 'new-child'), target);
  check(refused, target, target, join(target, 'child'));
  const alias = join(dir, 'alias');
  symlinkSync(target, alias, 'junction');
  check(refused, alias);
  check(refused, join(alias, 'nested'));
  symlinkSync(msi, join(target, 'plugins'), 'junction');
  check(refused);
  rmSync(join(target, 'plugins'));
  mkdirSync(join(target, 'plugins'));
  symlinkSync(msi, join(target, 'plugins', 'com.sumafile.remote'), 'junction');
  check(refused);
  rmSync(join(target, 'plugins', 'com.sumafile.remote'));
  check(registered);
  rmSync(join(target, 'uninstall.exe'));
  mkdirSync(join(target, 'uninstall.exe'));
  check(refused);
  assert.equal(readFileSync(join(target, 'notes.txt'), 'utf8'), 'preserve');
});

test('nothing is ended before the user has chosen to install', () => {
  const onInit = /Function \.onInit[\s\S]*?FunctionEnd/u.exec(nsis)?.[0] ?? '';
  assert.doesNotMatch(onInit, /StopInstalledProcesses|TerminateProcess/u, 'opening the setup ends no program');
  assert.doesNotMatch(nsis + processes, /\btaskkill\b/iu);
  const install = section('SumaFile (required)');
  for (const image of ['SumaFile.exe', 'simplefile-service.exe', 'sumafile-media.exe', 'sumafile-video.exe',
    'sumafile-sevenzip-backend.exe', 'sumafile-remote-backend.exe', 'sumafile-git-backend.exe']) {
    assert.ok(processes.includes(`StrCmp $4 "${image}" inspect`), `the installer checks ${image}`);
  }
  assert.ok(install.indexOf('Call StopInstalledProcesses') < install.indexOf('SetOutPath "$INSTDIR"'));
  assert.match(processes, /QueryFullProcessImageNameW\(p r7[\s\S]*?StrCmp \$8 \$5 0 closeHandle[\s\S]*?TerminateProcess\(p r7/u);
  assert.doesNotMatch(processes, /"(?:7za|git)\.exe"/iu);
});

test('both installers expose the same six independent plugins and defaults', () => {
  assert.match(product, /<Property Id="INSTALLLEVEL" Value="1" \/>/u);
  const levels = { SevenZip: 1, Remote: 1, Git: 1, TextInspector: 2, FileMix: 2, IntelligentAutoTagger: 2 };
  for (const [id, level] of Object.entries(levels)) {
    assert.match(nsis, new RegExp(`^Section ${level === 2 ? '/o ' : ''}"[^"]+" ${id}\\s*$`, 'mu'));
    assert.ok(nsis.includes(`!insertmacro LoadPlugin ${id}`));
    assert.ok(nsis.includes(`!insertmacro SavePlugin ${id}`));
    assert.match(product, new RegExp(`<Feature Id="${id}"[^>]* Level="${level}"[^>]*>\\s*<ComponentGroupRef Id="${id}PluginFiles"`, 'u'));
  }
});

test('optional plugins only replace copies owned by setup', () => {
  for (const id of ['textinspector', 'filemix', 'intelligentautotagger']) {
    const folder = `$INSTDIR\\plugins\\.sumafile-setup\\com.sumafile.${id}`;
    assert.ok(nsis.includes(`RMDir /r "${folder}"`));
    assert.ok(nsis.includes(`SetOutPath "${folder}"`));
    assert.ok(!nsis.includes(`$INSTDIR\\plugins\\com.sumafile.${id}`));
  }
});

test('the installer smoke tries a folder with a file of its own in it', () => {
  assert.match(smoke, /Set-Content -LiteralPath \$foreignFile/u);
  assert.match(smoke, /-ArgumentList "\/S \/D=\$foreignDir"/u);
  assert.match(smoke, /if \(\$refused\.ExitCode -eq 0\)/u, 'the install must not report success');
  assert.match(smoke, /Test-Path -LiteralPath \(Join-Path \$foreignDir "SumaFile\.exe"\)/u, 'nothing was installed there');
  assert.match(smoke, /Get-Content -LiteralPath \$foreignFile/u, 'and the file is as it was');
});
