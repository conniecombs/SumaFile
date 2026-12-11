// F15 and F16 of the audit of 2026-12-09. The NSIS uninstaller removes its whole folder, so the installer must
// never put SumaFile into a folder that holds somebody's files; and nothing is ended before the user has chosen to
// install. The installer is built and run on Windows only, so this reads its script and its smoke.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const nsis = readFileSync(join(root, 'packaging', 'winui', 'sumafile-winui.nsi'), 'utf8');
const smoke = readFileSync(join(root, 'scripts', 'smoke-winui-nsis.ps1'), 'utf8');
const section = name => {
  const start = nsis.indexOf(`Section "${name}"`);
  assert.ok(start >= 0, `the script has the section ${name}`);
  return nsis.slice(start, nsis.indexOf('SectionEnd', start));
};

test('SumaFile is not installed into a folder that holds files and is not a SumaFile folder', () => {
  const install = section('Install');
  const check = install.indexOf('${DirState} "$INSTDIR" $0');
  assert.ok(check >= 0, 'the folder is looked at');
  const refusal = install.slice(check, install.indexOf('${EndIf}', check));
  assert.match(refusal, /\$\{If\} \$0 == 1/u, 'a folder that holds something');
  assert.match(refusal, /\$\{AndIfNot\} \$\{FileExists\} "\$INSTDIR\\SumaFile\.exe"/u, 'and is not an install of SumaFile');
  assert.match(refusal, /\/SD IDOK/u, 'a silent install is not left waiting for an answer');
  assert.match(refusal, /SetErrorLevel 2\s+Abort/u, 'the install ends, and says so to whoever started it');
  // Before anything is written or removed there.
  for (const later of ['RMDir /r "$INSTDIR\\tools\\7zip"', 'SetOutPath "$INSTDIR"', 'File /r', 'taskkill']) {
    assert.ok(install.indexOf(later) > check, `the folder is checked before ${later}`);
  }
});

test('the uninstaller removes its folder whole only because of that check, and the script says so', () => {
  const uninstall = section('Uninstall');
  assert.match(uninstall, /RMDir \/r "\$INSTDIR"/u);
  assert.match(nsis, /; The uninstaller removes \$INSTDIR whole[^\n]*\n(?:\s*;[^\n]*\n)*/u);
});

test('nothing is ended before the user has chosen to install', () => {
  const onInit = /Function \.onInit[\s\S]*?FunctionEnd/u.exec(nsis)?.[0] ?? '';
  assert.doesNotMatch(onInit, /taskkill/u, 'opening the setup ends no program');
  const install = section('Install');
  for (const image of ['SumaFile.exe', 'simplefile-service.exe', 'sumafile-media.exe', 'sumafile-video.exe',
    'sumafile-sevenzip-backend.exe', 'sumafile-remote-backend.exe', 'sumafile-git-backend.exe']) {
    assert.ok(install.includes(`taskkill /F /IM ${image}`), `the install ends ${image}`);
  }
  assert.ok(install.indexOf('taskkill') < install.indexOf('SetOutPath "$INSTDIR"'), 'before it writes its files');
  assert.doesNotMatch(nsis, /taskkill \/F \/IM (?:7za|git)\.exe/u, 'never the user\'s own 7-Zip or Git');
});

test('the installer smoke tries a folder with a file of its own in it', () => {
  assert.match(smoke, /Set-Content -LiteralPath \$foreignFile/u);
  assert.match(smoke, /-ArgumentList "\/S \/D=\$foreignDir"/u);
  assert.match(smoke, /if \(\$refused\.ExitCode -eq 0\)/u, 'the install must not report success');
  assert.match(smoke, /Test-Path -LiteralPath \(Join-Path \$foreignDir "SumaFile\.exe"\)/u, 'nothing was installed there');
  assert.match(smoke, /Get-Content -LiteralPath \$foreignFile/u, 'and the file is as it was');
});
