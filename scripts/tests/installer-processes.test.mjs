// Compile the actual NSIS decisions against a synthetic process list.
// No generated fixture can enumerate, open, stop or wait on a real process.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import { compileNsisProbe } from './nsis-probe.mjs';

const source = readFileSync(new URL('../../packaging/winui/InstalledProcesses.nsh', import.meta.url), 'utf8');

function simulate(call) {
  if (call.startsWith('*$3')) return 'StrCpy $4 "SumaFile.exe"';
  if (call.startsWith('*$1')) return '';
  const name = /^kernel32::(\w+)\(/u.exec(call)?.[1];
  switch (name) {
    case 'CreateToolhelp32Snapshot': return 'StrCpy $0 1';
    case 'GetTickCount':
      if (call.endsWith('.R6')) return 'StrCpy $R6 -100';
      return `StrCpy $R7 25
        \${If} $Scenario == "expired"
          StrCpy $R7 4900
        \${EndIf}`;
    case 'Process32FirstW': return 'StrCpy $2 1';
    case 'OpenProcess':
      assert.match(call, / \?e$/u);
      return `StrCpy $7 1
        \${If} $R9 == "wait"
        \${AndIf} ${call.includes('0x101000') ? '1' : '0'} == 0
          SetErrorLevel 98
          Quit
        \${EndIf}
        \${If} $Scenario == "vanished"
          StrCpy $7 0
          Push 87
        \${Else}
          \${If} $Scenario == "inaccessible"
            StrCpy $7 0
          \${ElseIf} $R9 != "query"
          \${AndIf} $Scenario == "unrelated"
            StrCpy $7 0
          \${EndIf}
          Push 5
        \${EndIf}`;
    case 'QueryFullProcessImageNameW':
      return `StrCpy $9 1
        StrCpy $8 $5
        \${If} $Scenario == "unrelated"
          StrCpy $8 "elsewhere"
        \${ElseIf} $Scenario == "unreadable"
        \${OrIf} $Scenario == "exited"
          StrCpy $9 0
        \${ElseIf} $R8 == "confirm"
        \${AndIf} $Scenario != "relaunch"
          StrCpy $8 "elsewhere"
        \${EndIf}`;
    case 'TerminateProcess':
      return `IntOp $Stops $Stops + 1
        StrCpy $9 1`;
    case 'WaitForSingleObject':
      if (call.includes('i 0)')) return `StrCpy $9 258
        \${If} $Scenario == "exited"
          StrCpy $9 0
        \${EndIf}`;
      return `StrCpy $9 258
        \${If} $R8 == "stop"
        \${OrIf} $R7 == 4875
        \${AndIf} $Scenario != "timeout"
          StrCpy $9 0
        \${EndIf}`;
    case 'Process32NextW':
      assert.match(call, / \?e$/u);
      return `StrCpy $2 0
        \${If} $Scenario == "incomplete"
          Push 5
        \${Else}
          Push 18
        \${EndIf}`;
    case 'CloseHandle': return '';
    default: throw new Error('Unmodeled NSIS system call ' + call);
  }
}

function processProbe(t, waitOnly) {
  // Leave the NSIS control flow intact while simulating every system call.
  const stub = source.replace(/System::Call '([^']+)'/gu, (_, call) => simulate(call))
    .replace(/System::Alloc [^\r\n]+/gu, 'Push 1').replace(/System::Free \$1/gu, '')
    .replace(/SetErrorLevel 3\s+Abort [^\r\n]+/u, 'IntOp $Stops $Stops + 30\nSetErrorLevel $Stops\nQuit');
  assert.doesNotMatch(stub, /System::|TerminateProcess|\bExec\w*\b|\bAbort\b/u);
  return compileNsisProbe(t, `
Var WasRunning
Var Scenario
Var Stops
${stub}
${waitOnly ? '!insertmacro DefineProcessScan "Scan" "wait"' : '!insertmacro DefineStopInstalledProcesses ""'}
Section
  ReadEnvStr $Scenario SF_SCENARIO
  StrCpy $Stops 0
  StrCpy $WasRunning 0
  Call ${waitOnly ? 'Scan' : 'StopInstalledProcesses'}
  StrCmp $R8 "confirm" 0 wrong
  StrCmp $WasRunning $Stops 0 wrong
  IntOp $Stops $Stops + 20
  SetErrorLevel $Stops
  Quit
  wrong:
    SetErrorLevel 99
SectionEnd
`);
}

test('setup scans before stopping and refuses ambiguous owners or a relaunch', t => {
  const probe = processProbe(t, false);
  if (!probe) return;
  // 20 + stop attempts on success, 30 + stop attempts on refusal.
  const cases = {
    normal: 21, unrelated: 20, vanished: 20, exited: 20, unreadable: 30,
    incomplete: 30, inaccessible: 30, timeout: 31, relaunch: 31,
  };
  for (const [scenario, expected] of Object.entries(cases)) {
    probe.check(expected, { SF_SCENARIO: scenario });
  }
});

test('the bridge waits for normal exit within one budget and never requests termination', t => {
  const adapter = readFileSync(new URL('../../tools/SumaFile.PilotTests/NsisBridge.nsi', import.meta.url), 'utf8');
  assert.match(adapter, /DefineProcessScan "WaitForInstalledProcesses" "wait"[\s\S]*?Call WaitForInstalledProcesses[\s\S]*?ExecWait/u);
  assert.doesNotMatch(adapter, /StopInstalledProcesses|TerminateProcess/u);
  const probe = processProbe(t, true);
  if (!probe) return;
  // No stop attempts are allowed on either success or refusal.
  for (const scenario of ['normal', 'unrelated', 'vanished', 'exited']) {
    probe.check(20, { SF_SCENARIO: scenario });
  }
  for (const scenario of ['unreadable', 'incomplete', 'inaccessible', 'timeout', 'expired', 'relaunch']) {
    probe.check(30, { SF_SCENARIO: scenario });
  }
});
