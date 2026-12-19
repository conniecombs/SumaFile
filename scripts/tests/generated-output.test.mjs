import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { copyFileSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import test from 'node:test';

const repo = resolve(import.meta.dirname, '../..');
const generators = [
  ['media-formats', 'src-winui/SimpleFile.Core/MediaFormats.Generated.cs', 'crates/sumafile-imaging/src/formats_generated.rs'],
  ['open-with-policy', 'src-winui/SimpleFile.Core/OpenWithPolicy.Generated.cs', 'crates/simplefile-core/src/open_with_policy_generated.rs'],
];

for (const [name, csharp, rust] of generators) {
  test(`${name} checks both outputs without writing and regenerates the checked-in content`, t => {
    const root = mkdtempSync(join(tmpdir(), 'sumafile-generator-'));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    const script = `scripts/generate-${name}.mjs`;
    for (const file of [script, 'scripts/lib/generated-output.mjs', `ipc/schema/v1/${name}.json`]) {
      mkdirSync(dirname(join(root, file)), { recursive: true });
      copyFileSync(join(repo, file), join(root, file));
    }
    const run = (...args) => spawnSync(process.execPath, [script, ...args], {
      cwd: root, encoding: 'utf8', windowsHide: true,
    });
    const stale = join(root, csharp);
    mkdirSync(dirname(stale), { recursive: true });
    writeFileSync(stale, 'stale\n');
    const check = run('--check');
    assert.equal(check.status, 1, check.stderr);
    for (const file of [csharp, rust]) {
      assert.ok(check.stderr.includes(`${file} is out of date. Run npm run generate:${name}.`), check.stderr);
    }
    assert.equal(readFileSync(stale, 'utf8'), 'stale\n');
    assert.equal(existsSync(dirname(join(root, rust))), false);

    const generated = run();
    assert.equal(generated.status, 0, generated.stderr);
    for (const file of [csharp, rust]) {
      const expected = readFileSync(join(repo, file), 'utf8').replaceAll('\r\n', '\n');
      assert.equal(readFileSync(join(root, file), 'utf8'), expected);
      writeFileSync(join(root, file), expected.replaceAll('\n', '\r\n'));
    }
    const verified = run('--check');
    assert.equal(verified.status, 0, verified.stderr);
    assert.ok(readFileSync(stale, 'utf8').endsWith('\r\n'));
  });
}
