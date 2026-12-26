// F15 and F16 of the audit of 2026-12-09. The NSIS uninstaller removes its whole folder, so the installer must
// never put SumaFile into a folder that holds somebody's files; and nothing is ended before the user has chosen to
// install. The installer is built and run on Windows only, so this reads its script and its smoke.
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const nsis = readFileSync(join(root, 'packaging', 'winui', 'sumafile-winui.nsi'), 'utf8');
const processes = readFileSync(join(root, 'packaging', 'winui', 'InstalledProcesses.nsh'), 'utf8');
const product = readFileSync(join(root, 'packaging', 'winui', 'Product.wxs'), 'utf8');
const smoke = readFileSync(join(root, 'scripts', 'smoke-winui-nsis.ps1'), 'utf8');
const section = name => {
  const start = nsis.indexOf(`Section "${name}"`);
  assert.ok(start >= 0, `the script has the section ${name}`);
  return nsis.slice(start, nsis.indexOf('SectionEnd', start));
};

test('only extracted NSIS setup may supply a root uninstaller', () => {
  const build = readFileSync(join(root, 'scripts', 'build-winui-release.ps1'), 'utf8');
  const verify = readFileSync(join(root, 'scripts', 'verify-winui-packages.ps1'), 'utf8');
  for (const script of [build, verify]) assert.match(script, /lib\\payload-ownership\.ps1/u);
  assert.match(build, /New-WinUIPayload -PublishDir [^\n]+\s+Assert-WinUIPayloadOwnership -Path \$payloadDir/u);
  assert.match(verify, /Assert-WinUIPayloadOwnership -Path \$payload\s+\$expected = Read-Payload \$payload/u);
  assert.match(verify, /if \(-not \$Nsis\) \{ Assert-WinUIPayloadOwnership -Path \$Path \}/u);
  assert.match(verify, /Assert-PayloadMatches 'NSIS setup' [^\n]* -Nsis/u);
  for (const label of ['Portable ZIP', 'MSI']) {
    const call = verify.split(/\r?\n/u).find(line => line.includes("Assert-PayloadMatches '" + label + "'"));
    assert.ok(call);
    assert.doesNotMatch(call, /-Nsis/u);
  }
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
  assert.equal(readFileSync(join(nested, 'uninstall.exe'), 'utf8'), 'nested');
});

test('SumaFile is not installed into a folder that holds files and is not a SumaFile folder', () => {
  const install = section('SumaFile (required)');
  const check = install.indexOf('${DirState} "$INSTDIR" $0');
  assert.ok(check >= 0, 'the folder is looked at');
  const refusal = install.slice(check, install.indexOf('Call StopInstalledProcesses', check));
  assert.match(refusal, /\$\{If\} \$0 == 1/u, 'a folder that holds something');
  assert.match(refusal, /\$\{IfNot\} \$\{FileExists\} "\$INSTDIR\\uninstall\.exe"/u);
  assert.match(refusal, /\$\{OrIfNot\} \$\{FileExists\} "\$INSTDIR\\simplefile-service\.exe"/u);
  assert.match(refusal, /\$\{IfNot\} \$\{FileExists\} "\$INSTDIR\\SumaFile\.exe"/u);
  assert.match(refusal, /\$\{AndIfNot\} \$\{FileExists\} "\$INSTDIR\\SimpleFile\.exe"/u);
  assert.match(refusal, /\/SD IDOK/u, 'a silent install is not left waiting for an answer');
  assert.match(refusal, /SetErrorLevel 2\s+Abort/u, 'the install ends, and says so to whoever started it');
  // Before anything is written or removed there.
  for (const later of ['RMDir /r "$INSTDIR\\tools\\7zip"', 'SetOutPath "$INSTDIR"', 'File /r', 'Call StopInstalledProcesses']) {
    assert.ok(install.indexOf(later) > check, `the folder is checked before ${later}`);
  }
});

test('the uninstaller removes its folder whole only because of that check, and the script says so', () => {
  const uninstall = section('Uninstall');
  assert.match(uninstall, /ReadRegStr \$0 HKCU .*"InstallLocation"\s+\$\{If\} \$0 != \$INSTDIR[\s\S]*?Abort[\s\S]*?Call un\.StopInstalledProcesses/u);
  assert.match(uninstall, /RMDir \/r "\$INSTDIR"/u);
  assert.match(nsis, /; The uninstaller removes \$INSTDIR whole[^\n]*\n(?:\s*;[^\n]*\n)*/u);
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
