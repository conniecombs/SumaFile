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

// Only these instructions can enter the compiler from the production macros.
// Redirect reads to the fixture and capture each would-be write in memory.
const substitutes = new Map([
  ['ReadRegDWORD $R2 HKCU "${PluginKey}" "Plugin${NAME}"', 'ReadEnvStr $R2 "SF_${NAME}"'],
  ['WriteRegDWORD HKCU "${PluginKey}" "Plugin${NAME}" $0', 'StrCpy $Saved${NAME} $0'],
  ['MessageBox MB_OK|MB_ICONSTOP "Use /${NAME}=1 to include the plugin or /${NAME}=0 to leave it out." /SD IDOK', ''],
]);
const decisions = new Set([
  'StrCpy $R2 ""', '${If} $R1 == $INSTDIR', '${EndIf}', 'ClearErrors',
  '${GetOptions} $R0 "/${NAME}=" $R3', '${IfNot} ${Errors}',
  '${If} $R3 != "0"', '${AndIf} $R3 != "1"', 'SetErrorLevel 4', 'Abort',
  'StrCpy $R2 $R3', '${If} $R2 == "1"', '!insertmacro SelectSection ${${NAME}}',
  '${ElseIf} $R2 == "0"', '!insertmacro UnselectSection ${${NAME}}',
  'SectionGetFlags ${${NAME}} $0', 'IntOp $0 $0 & ${SF_SELECTED}',
  'IfErrors changed', 'StrCmpS $R2 $0 0 changed',
]);

function selectionProbe(script, checked = false) {
  const lines = script.split(/\r?\n/u).map(line => line.trim()).filter(line => line && !line.startsWith(';'));
  function body(start, end) {
    const first = lines.indexOf(start);
    const last = lines.indexOf(end, first + 1);
    assert.ok(first >= 0 && first === lines.lastIndexOf(start) && last > first, `Expected one ${start} block`);
    return lines.slice(first + 1, last);
  }

  function macro(name) {
    const header = `!macro ${name} NAME`;
    const instructions = body(header, '!macroend').map(line => {
      if (substitutes.has(line)) {
        const redirected = substitutes.get(line);
        return name === 'RequirePlugin' ? redirected.replace('SF_', 'CURRENT_') : redirected;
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
    '${GetParameters} $R0', '!insertmacro ParseUpdateHandoff', 'ReadRegStr $R1 HKCU "${PluginKey}" "InstallLocation"',
    ...plugins.map(name => '!insertmacro LoadPlugin ' + name), 'ClearErrors',
  ]);
  // The separate handle-only installation probe executes the handoff parser.
  init.splice(1, 2, 'StrCpy $INSTDIR "fixture"', 'ReadEnvStr $R1 SF_LOCATION');
  const registration = body('Section -Register', 'SectionEnd');
  const saves = registration.slice(1, 1 + plugins.length);
  assert.equal(registration[0], 'SetOutPath "$INSTDIR"');
  assert.deepEqual(saves, plugins.map(name => '!insertmacro SavePlugin ' + name));
  assert.deepEqual(lines.filter(line => line.includes('!insertmacro SavePlugin')), saves);
  const compare = body('Function RequireUpdateChoices', 'FunctionEnd');
  assert.deepEqual(compare, [
    ...plugins.map(name => '!insertmacro RequirePlugin ' + name),
    'Return', 'changed:', 'SetErrorLevel 7',
    'Abort "Installed components changed. Review the installation before updating."',
  ]);
  assert.deepEqual(lines.filter(line => line.startsWith('!define PluginKey ')), [
    '!define PluginKey "Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\SumaFile-WinUI"',
  ]);

  return `
!include "Sections.nsh"
${plugins.map(name => 'Var Saved' + name).join('\n')}
${core}
  SectionIn RO
SectionEnd
${emptySections.join('\n')}
${macro('LoadPlugin')}
Function .onInit
${init.join('\n')}
FunctionEnd
${macro('SavePlugin')}
${checked ? [macro('RequirePlugin'), 'Function RequireUpdateChoices', ...compare, 'FunctionEnd'].join('\n') : ''}
Section -Register
${checked ? 'Call RequireUpdateChoices' : ''}
${saves.join('\n')}
  StrCpy $0 ${success}
${plugins.map((name, index) => `  IntOp $1 $Saved${name} << ${index}\n  IntOp $0 $0 | $1`).join('\n')}
  SetErrorLevel $0
SectionEnd
`;
}

test('selection probe rejects unexpected code, section drift and misrouted payloads before compilation', () => {
  const body = selectionProbe(source);
  assert.doesNotMatch(body, /::|^\s*(?:File|SetOutPath|MessageBox|Call|ReadReg\w+|WriteReg\w+)\b/imu);
  for (const [before, after] of [
    ['!macro LoadPlugin NAME', '!macro LoadPlugin NAME\n!system "unexpected"'],
    ['!macro SavePlugin NAME', '!macro SavePlugin NAME\nFileOpen $1 "unexpected" w'],
    ['Function .onInit', 'Function .onInit\nCall SetupOwnership'],
    ['Section /o "File Mix"', 'Section "File Mix"'],
    ['Section "Uninstall"', 'Section "Extra" Extra\nSectionEnd\nSection "Uninstall"'],
    ['File /r "${PAYLOAD}\\plugins\\com.sumafile.git', 'File /r "${PAYLOAD}\\plugins\\com.sumafile.remote'],
    ['!insertmacro SavePlugin Remote', ''],
    ['!insertmacro SavePlugin Git', 'Goto skip\n!insertmacro SavePlugin Git\nskip:'],
    ['!define PluginKey ', '!define PreviousKey '],
  ]) {
    assert.throws(() => selectionProbe(source.replace(before, after)), assert.AssertionError, before);
  }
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
