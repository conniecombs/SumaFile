import assert from 'node:assert/strict';
import { existsSync, readdirSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import test from 'node:test';
import { runRustTests } from '../test-rust.mjs';

test('Rust runs use fresh settings and cache folders and return the Cargo exit status', () => {
  const original = process.env.SIMPLEFILE_METADATA_DB;
  const roots = new Set();
  for (const status of [101, 0]) {
    const exit = runRustTests((command, args, { env }) => {
      assert.equal(command, 'cargo');
      assert.deepEqual(args, ['test', '--locked', '--all-features', '--no-fail-fast']);
      const root = dirname(env.SIMPLEFILE_APP_DATA_DIR);
      assert(!roots.has(root));
      roots.add(root);
      for (const folder of [env.SIMPLEFILE_APP_DATA_DIR, env.LOCALAPPDATA, env.APPDATA]) {
        assert.equal(dirname(folder), root);
        assert.deepEqual(readdirSync(folder), []);
      }
      assert.equal(dirname(env.SIMPLEFILE_METADATA_DB), env.SIMPLEFILE_APP_DATA_DIR);
      writeFileSync(env.SIMPLEFILE_METADATA_DB, 'settings', { flag: 'wx' });
      writeFileSync(join(env.LOCALAPPDATA, 'thumbnail'), 'cache', { flag: 'wx' });
      return { status };
    });
    assert.equal(exit, status);
    assert.equal(process.env.SIMPLEFILE_METADATA_DB, original);
    for (const root of roots) assert(!existsSync(root));
  }
});
