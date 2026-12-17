import test from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { identityInputs } from '../lib/identity-inputs.mjs';

test('a restored source tree has its own identity inputs even inside another checkout', (t) => {
  const root = mkdtempSync(path.join(tmpdir(), 'sumafile-restore-'));
  t.after(() => rmSync(root, { recursive: true, force: true }));
  const archive = path.join(root, 'restored');
  const inputs = ['README.md', 'crates/demo/src/bin/run.rs', 'src-winui/App/Main.cs', 'docs/Æ samples.md'];
  const excluded = ['target/debug/app.exe', 'src-winui/App/bin/Debug/app.dll', 'src-winui/App/obj/assets.json',
    'dist/winui/setup.exe', 'node_modules/yaml/index.js', '.sumafile-local/profile/names', 'token.key', '.env'];
  for (const file of [...inputs, ...excluded]) {
    mkdirSync(path.dirname(path.join(archive, file)), { recursive: true });
    writeFileSync(path.join(archive, file), '');
  }
  const git = (...args) => execFileSync('git', args, { cwd: root, stdio: 'pipe' });
  git('init', '--quiet');
  git('add', '--force', '--', 'restored/docs/Æ samples.md');
  assert.deepEqual(identityInputs(root), ['restored/docs/Æ samples.md']);
  assert.deepEqual([...identityInputs(archive)].sort(), inputs.sort());
});
