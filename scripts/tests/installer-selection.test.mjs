// Exercise Setup's actual section flags and switch parsing, with no installer payload.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import { compileNsisProbe } from './nsis-probe.mjs';

const source = readFileSync(new URL('../../packaging/winui/sumafile-winui.nsi', import.meta.url), 'utf8');
const plugins = ['SevenZip', 'Remote', 'Git', 'TextInspector', 'FileMix', 'IntelligentAutoTagger'];
const defaults = 0b000111;
const all = 0b111111;
const success = 64; // Keep valid selection masks distinct from Setup's error codes.

function instructions(script) {
  return script.split(/\r?\n/u).map(line => line.trim()).filter(line => line && !line.startsWith(';'));
}

function block(lines, start, end) {
  const first = lines.indexOf(start);
  const last = lines.indexOf(end, first + 1);
  assert.ok(first >= 0 && first === lines.lastIndexOf(start) && last > first, `Expected one ${start} block`);
  return lines.slice(first + 1, last);
}

// Only these instructions can enter the compiler from the production macros.
// Redirect reads to the fixture and capture each would-be write in memory.
const substitutes = new Map([
  ['ReadRegDWORD $R2 HKCU "${PluginKey}" "Plugin${NAME}"', 'ReadEnvStr $R2 "SF_${NAME}"'],
  ['WriteRegDWORD HKCU "${PluginKey}" "Plugin${NAME}" $0', [
    'StrCpy $Saved${NAME} $0', 'StrCmp $Fault "write-Plugin${NAME}" 0 +2', 'SetErrors',
  ].join('\n')],
  ['MessageBox MB_OK|MB_ICONSTOP "Use /${NAME}=1 to include the plugin or /${NAME}=0 to leave it out." /SD IDOK', ''],
]);
const decisions = new Set([
  'StrCpy $R2 ""', '${If} $R1 == $INSTDIR', '${EndIf}', 'ClearErrors',
  '${GetOptions} $R0 "/${NAME}=" $R3', '${IfNot} ${Errors}',
  '${If} $R3 != "0"', '${AndIf} $R3 != "1"', 'SetErrorLevel 4', 'Abort',
  'StrCpy $R2 $R3', '${If} $R2 == "1"', '!insertmacro SelectSection ${${NAME}}',
  '${ElseIf} $R2 == "0"', '!insertmacro UnselectSection ${${NAME}}',
  'SectionGetFlags ${${NAME}} $0', 'IntOp $0 $0 & ${SF_SELECTED}',
  'IfErrors changed', 'StrCmpS $R2 $0 0 changed', 'IfErrors registrationFailed',
]);

function selectionProbe(script, checked = false) {
  const lines = instructions(script);
  const body = (start, end) => block(lines, start, end);

  function macro(name) {
    const header = `!macro ${name} NAME`;
    const instructions = body(header, '!macroend').map(line => {
      if (substitutes.has(line)) {
        const redirected = substitutes.get(line);
        if (name !== 'RequirePlugin') return redirected;
        return [
          '${If} $CheckingSaved == "1"',
          '  StrCpy $R2 $Saved${NAME}',
          '  StrCmp $Fault "read-Plugin${NAME}" 0 +2', '  StrCpy $R2 "changed"',
          '${Else}', redirected.replace('SF_', 'CURRENT_'), '${EndIf}',
        ].join('\n');
      }
      assert.ok(decisions.has(line), `Unexpected ${name} instruction: ${line}`);
      return line;
    });
    return [header, ...instructions, '!macroend'].join('\n');
  }

  // Keep the real section declarations. Verify the mapping to plugin files,
  // then discard every installation action, including the entire core body.
  const sections = lines.filter(line => /^Section\b/iu.test(line));
  const core = 'Section "SumaFile (required)" CoreSection';
  assert.equal(sections[0], core);
  assert.equal(body(core, 'SectionEnd')[0], 'SectionIn RO');
  assert.deepEqual(sections.slice(plugins.length + 1), ['Section -Register', 'Section "Uninstall"']);
  const emptySections = plugins.map((name, index) => {
    const header = sections[index + 1];
    const match = /^Section (\/o )?"[-A-Za-z0-9 .,()]+" (\w+)$/u.exec(header);
    assert.equal(match?.[2], name);
    const optional = !(defaults & (1 << index));
    assert.equal(Boolean(match[1]), optional, name);
    const id = 'com.sumafile.' + name.toLowerCase();
    const from = optional ? '${SETUP_PLUGINS}' : '${PAYLOAD}\\plugins';
    const to = optional ? '$INSTDIR\\plugins\\.sumafile-setup' : '$INSTDIR\\plugins';
    assert.deepEqual(body(header, 'SectionEnd'), [
      `SetOutPath "${to}\\${id}"`, `File /r "${from}\\${id}\\*.*"`,
    ]);
    return header + '\nSectionEnd';
  });

  const init = body('Function .onInit', 'FunctionEnd');
  assert.deepEqual(init, [
    '${GetParameters} $R0', '!insertmacro ParseUpdateHandoff', '!insertmacro ReserveSetupRegistration',
    'ReadRegStr $R1 HKCU "${PluginKey}" "InstallLocation"',
    ...plugins.map(name => '!insertmacro LoadPlugin ' + name), 'ClearErrors',
  ]);
  // The handoff and account gate have separate compiled probes.
  init.splice(1, 3, 'StrCpy $INSTDIR "fixture"', 'ReadEnvStr $R1 SF_LOCATION');
  const registration = body('Section -Register', 'SectionEnd');
  assert.deepEqual(registration.slice(0, 2), ['!insertmacro VerifyUpdateTarget', 'SetOutPath "$INSTDIR"']);
  const saves = registration.slice(2, 2 + plugins.length);
  assert.deepEqual(saves, plugins.map(name => '!insertmacro SavePlugin ' + name));
  assert.deepEqual(lines.filter(line => line.includes('!insertmacro SavePlugin')), saves);
  const readback = registration.slice(2 + plugins.length, 4 + plugins.length);
  assert.deepEqual(readback, ['Call UpdateChoicesMatch', 'StrCmp $0 "1" 0 registrationFailed']);
  const compare = body('Function UpdateChoicesMatch', 'FunctionEnd');
  assert.deepEqual(compare, [
    ...plugins.map(name => '!insertmacro RequirePlugin ' + name),
    'StrCpy $0 1', 'Return', 'changed:', 'StrCpy $0 0',
  ]);
  const requireChoices = body('Function RequireUpdateChoices', 'FunctionEnd');
  assert.deepEqual(requireChoices, [
    'Call UpdateChoicesMatch', '${If} $0 != 1', 'SetErrorLevel 7',
    'Abort "Installed components changed. Review the installation before updating."', '${EndIf}',
  ]);
  assert.deepEqual(lines.filter(line => line.startsWith('!define PluginKey ')), [
    '!define PluginKey "Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\SumaFile-WinUI"',
  ]);

  return `
!include "Sections.nsh"
Var Fault
Var CheckingSaved
${plugins.map(name => 'Var Saved' + name).join('\n')}
${core}
  SectionIn RO
SectionEnd
${emptySections.join('\n')}
${macro('LoadPlugin')}
Function .onInit
ReadEnvStr $Fault SF_REG_FAULT
ClearErrors
${init.join('\n')}
FunctionEnd
${macro('SavePlugin')}
${macro('RequirePlugin')}
Function UpdateChoicesMatch
${compare.join('\n')}
FunctionEnd
${checked ? ['Function RequireUpdateChoices', ...requireChoices, 'FunctionEnd'].join('\n') : ''}
Section -Register
${checked ? 'Call RequireUpdateChoices' : ''}
${saves.join('\n')}
  StrCpy $CheckingSaved 1
${readback.join('\n')}
  StrCpy $0 ${success}
${plugins.map((name, index) => `  IntOp $1 $Saved${name} << ${index}\n  IntOp $0 $0 | $1`).join('\n')}
  SetErrorLevel $0
  Return
  registrationFailed:
    SetErrorLevel 9
    Abort
SectionEnd
`;
}

test('selection probe rejects unexpected code, section drift and misrouted payloads before compilation', () => {
  const body = selectionProbe(source);
  assert.doesNotMatch(body, /::|^\s*(?:File|SetOutPath|MessageBox|Call (?!UpdateChoicesMatch$)|ReadReg\w+|WriteReg\w+)\b/imu);
  for (const [before, after] of [
    ['!macro LoadPlugin NAME', '!macro LoadPlugin NAME\n!system "unexpected"'],
    ['!macro SavePlugin NAME', '!macro SavePlugin NAME\nFileOpen $1 "unexpected" w'],
    ['Function .onInit', 'Function .onInit\nCall SetupOwnership'],
    ['Section /o "File Mix"', 'Section "File Mix"'],
    ['Section "Uninstall"', 'Section "Extra" Extra\nSectionEnd\nSection "Uninstall"'],
    ['File /r "${PAYLOAD}\\plugins\\com.sumafile.git', 'File /r "${PAYLOAD}\\plugins\\com.sumafile.remote'],
    ['!insertmacro SavePlugin Remote', ''],
    ['!insertmacro SavePlugin Git', 'Goto skip\n!insertmacro SavePlugin Git\nskip:'],
    ['!insertmacro VerifyUpdateTarget', ''],
    ['StrCmp $0 "1" 0 registrationFailed', ''],
    ['!define PluginKey ', '!define PreviousKey '],
  ]) {
    assert.throws(() => selectionProbe(source.replace(before, after)), assert.AssertionError, before);
  }
});

test('Setup checks uninstaller creation and registration and preserves V2 shortcuts', () => {
  const lines = instructions(source);
  const registration = block(lines, 'Section -Register', 'SectionEnd');
  const start = registration.indexOf('WriteUninstaller "$INSTDIR\\uninstall.exe"');
  assert.deepEqual(registration.slice(start - 1, start + 2), [
    'ClearErrors', 'WriteUninstaller "$INSTDIR\\uninstall.exe"', 'IfErrors registrationFailed',
  ]);
  assert.deepEqual(registration.slice(-5, -2), ['Goto registered', 'registrationFailed:', 'SetErrorLevel 9']);
  assert.match(registration.at(-2), /^Abort .*repair/u);
  assert.equal(registration.at(-1), 'registered:');
  assert.deepEqual(block(lines, '!macro SaveSetupString NAME VALUE', '!macroend'), [
    'ClearErrors', 'WriteRegStr HKCU "${PluginKey}" "${NAME}" "${VALUE}"', 'IfErrors registrationFailed',
    'ReadRegStr $0 HKCU "${PluginKey}" "${NAME}"', 'IfErrors registrationFailed',
    'StrCmpS $0 "${VALUE}" 0 registrationFailed',
  ]);
  const strings = registration.filter(line => line.startsWith('!insertmacro SaveSetupString '));
  assert.deepEqual(strings.map(line => line.split(' ')[2]), [
    'DisplayName', 'Publisher', 'InstallLocation', 'DisplayIcon', 'UninstallString', 'QuietUninstallString', 'DisplayVersion',
  ]);
  const version = registration.indexOf(strings.at(-1));
  assert.deepEqual(registration.slice(version - 2, version + 1), [
    'Call SetupOwnership', 'StrCmp $0 "registered" 0 registrationFailed', '!insertmacro SaveSetupString DisplayVersion "${VERSION}"',
  ]);
  const shortcuts = block(registration, '${If} $UpdateCheckpoint == ""', '${EndIf}');
  assert.equal(shortcuts.filter(line => line.startsWith('CreateShortCut ')).length, 2);
  assert.deepEqual(registration.filter(line => line.includes('.lnk')), shortcuts.filter(line => line.includes('.lnk')));
});

test('checked updates require every registered choice to remain valid after waiting', t => {
  const probe = compileNsisProbe(t, selectionProbe(source, true));
  if (!probe) return;
  function snapshot(mask) {
    const fixture = { SF_LOCATION: 'fixture' };
    plugins.forEach((name, i) => {
      fixture['CURRENT_' + name] = fixture['SF_' + name] = String((mask >> i) & 1);
    });
    return fixture;
  }
  for (let mask = 0; mask <= all; mask++) {
    probe.check(success + mask, snapshot(mask), ['/S']);
  }
  plugins.forEach((name, i) => {
    for (const value of ['', '2', '00', String(1 - ((defaults >> i) & 1))]) {
      probe.check(7, { ...snapshot(defaults), ['CURRENT_' + name]: value }, ['/S']);
    }
    for (const fault of ['write', 'read']) {
      probe.check(9, { ...snapshot(defaults), SF_REG_FAULT: fault + '-Plugin' + name }, ['/S']);
    }
  });
});

test('silent Setup restores registered choices, honors per-plugin switches and saves the selected flags', t => {
  const probe = compileNsisProbe(t, selectionProbe(source));
  if (!probe) return;
  function check(expected, saved, args = [], location = 'fixture', count = plugins.length) {
    const fixture = { SF_LOCATION: location };
    plugins.forEach((name, index) => {
      fixture['SF_' + name] = saved == null || index >= count ? '' : String((saved >> index) & 1);
    });
    probe.check(expected === null ? 4 : success + expected, fixture, ['/S', ...args]);
  }

  check(defaults, null, [], '');
  check(defaults, all, [], 'different');
  for (let mask = 0; mask <= all; mask++) {
    check(mask, mask);
    if (mask < 32) check(mask, mask, [], 'fixture', 5); // Older registration without Auto-Tagger.
    const switches = plugins.map((name, index) => `/${name}=${(mask >> index) & 1}`);
    check(mask, all ^ mask, switches);
  }
  plugins.forEach((name, index) => {
    const bit = 1 << index;
    check(all ^ bit, all, [`/${name}=0`]);
    check(bit, 0, [`/${name}=1`]);
    check(null, defaults, [`/${name}=2`]);
  });

  // The same sequence as smoke-winui-plugin-lifecycle.ps1.
  check(0b001101, null, ['/TextInspector=1', '/Remote=0'], '');
  check(0b101101, 0b001101, ['/IntelligentAutoTagger=1']);
  check(0b101101, 0b101101);
  check(0b001101, 0b101101, ['/IntelligentAutoTagger=0']);
});
