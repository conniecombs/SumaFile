import assert from 'node:assert/strict';
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { test } from 'node:test';
import { compileNsisProbe } from './nsis-probe.mjs';

const read = name => readFileSync(new URL('../../packaging/winui/' + name, import.meta.url), 'utf8');
const gates = read('UpdateAdmission.nsh');

test('checked Setup brackets every replacement write with admission under maintenance', () => {
  const setup = read('sumafile-winui.nsi');
  assert.match(setup, /Call RequireUpdateChoices[\s\S]*?Call SetupOwnership\s+StrCmp \$0 "registered" 0 foreign\s+!insertmacro BeginUpdateAdmission/u);
  assert.ok(setup.indexOf('!insertmacro BeginUpdateAdmission') < setup.indexOf('RMDir /r'));
  assert.match(setup, /!insertmacro SaveSetupString DisplayVersion "\$\{VERSION\}"\s+!insertmacro FinishUpdateAdmission/u);
  assert.match(gates, /--verify-setup-registration \$UpdateCheckpoint \$UpdateActivation'/u);
  assert.doesNotMatch(gates, /\b(?:Delete|RMDir|WriteReg\w+)\b/iu);
});

// Run the actual marker operations only beside this disposable probe.
// Substitute the private reader and ownership queries. No payload or
// registration is written, even when an interruption is simulated.
function fixture(t, signed) {
  const stub = gates
    .replace(/nsExec::ExecToStack .*--verify-setup-registration .*/u,
      'Push ""\nReadEnvStr $0 SF_CONFIRM\nPush $0')
    .replace(/nsExec::ExecToStack .*--verify-setup-repair.*/u,
      'Push ""\nReadEnvStr $0 SF_REPAIR\nPush $0')
    .replace('SetOutPath "$PLUGINSDIR\\checkpoint"', 'ClearErrors');
  return compileNsisProbe(t, `
    ${signed ? '!define SETUP_INVENTORY fixture' : ''}
    Var UpdateCheckpoint
    !ifdef SETUP_INVENTORY
      Var UpdateRequested
      !macro ExtractSetupHost ROOT
        ClearErrors
      !macroend
      Function SetupOwnership
        ReadEnvStr $0 SF_OWNER
      FunctionEnd
      Function UpdateChoicesMatch
        ReadEnvStr $0 SF_CHOICES
      FunctionEnd
    !endif
    ${stub}
    Section
      StrCpy $INSTDIR "$EXEDIR\\owned"
      ReadEnvStr $UpdateCheckpoint SF_CHECKED
      !ifdef SETUP_INVENTORY
        ReadEnvStr $UpdateRequested SF_UPDATE
      !endif
      !insertmacro BeginUpdateAdmission
      !insertmacro FinishUpdateAdmission
      SetErrorLevel 0
      Return
      !ifdef SETUP_INVENTORY
        registrationFailed:
          SetErrorLevel 9
      !endif
    SectionEnd
  `);
}

test('interrupted replacement blocks another update until a verified manual repair', t => {
  const probe = fixture(t, true);
  if (!probe) return;
  const target = join(probe.dir, 'owned');
  const pending = join(target, 'SumaFile.Setup.pending');
  mkdirSync(target);
  const owner = { SF_OWNER: 'registered', SF_CHOICES: '1' };
  const update = { ...owner, SF_CHECKED: 'checkpoint', SF_UPDATE: '1', SF_CONFIRM: '0', SF_REPAIR: '1' };
  const repair = { ...owner, SF_CHECKED: '', SF_UPDATE: '0', SF_CONFIRM: '1', SF_REPAIR: '0' };
  probe.check(0, update);
  assert.ok(!existsSync(pending));
  for (const fault of [{ SF_CONFIRM: 'timeout' }, { SF_OWNER: 'fresh' }, { SF_CHOICES: '0' }]) {
    probe.check(9, { ...update, ...fault });
    assert.ok(existsSync(pending));
    probe.check(9, update);
    probe.check(9, { ...repair, SF_UPDATE: '1' });
    probe.check(9, { ...repair, SF_REPAIR: '1' });
    assert.ok(existsSync(pending));
    probe.check(0, repair);
    assert.ok(!existsSync(pending));
  }
  mkdirSync(pending);
  const other = join(pending, 'other');
  writeFileSync(other, 'untouched');
  probe.check(9, repair);
  assert.equal(readFileSync(other, 'utf8'), 'untouched');
});

test('an unsigned installer cannot clear a pending generation', t => {
  const probe = fixture(t, false);
  if (!probe) return;
  const target = join(probe.dir, 'owned');
  mkdirSync(target);
  probe.check(0, { SF_CHECKED: '' });
  const pending = join(target, 'SumaFile.Setup.pending');
  mkdirSync(pending);
  probe.check(9, { SF_CHECKED: '' });
  assert.ok(existsSync(pending));
});
