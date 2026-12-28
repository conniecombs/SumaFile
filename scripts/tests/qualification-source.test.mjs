import assert from 'node:assert/strict';
import { mkdirSync, mkdtempSync, renameSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { hashCheckout } from '../lib/qualification-source.mjs';

function checkout(t) {
  const path = mkdtempSync(join(tmpdir(), 'sumafile-source-'));
  t.after(() => rmSync(path, { recursive: true, force: true }));
  mkdirSync(join(path, 'src'));
  writeFileSync(join(path, 'src', '案 file'), 'first');
  return path;
}

test('qualification source binds every name and byte in a stable order', t => {
  const root = checkout(t);
  const path = join(root, 'entry');
  const bytes = Buffer.alloc(128 * 1024 + 1, 7);
  writeFileSync(path, bytes);
  const names = ['entry', 'src/案 file'];
  const original = hashCheckout(root, names);
  assert.equal(original.files, 2);
  assert.deepEqual(hashCheckout(root, [names[1], names[0], names[0], 'missing']), original);
  bytes[bytes.length - 1]++;
  writeFileSync(path, bytes);
  assert.notEqual(hashCheckout(root, names).sha256, original.sha256);
  bytes[bytes.length - 1]--;
  writeFileSync(path, bytes);
  assert.deepEqual(hashCheckout(root, names), original);
  renameSync(path, join(root, 'renamed'));
  assert.notEqual(hashCheckout(root, ['renamed', names[1]]).sha256, original.sha256);
  assert.equal(hashCheckout(root, names).files, 1);
});

test('qualification source refuses linked folders and non-file entries', t => {
  const root = checkout(t);
  symlinkSync(join(root, 'src'), join(root, 'redirect'), 'junction');
  assert.throws(() => hashCheckout(root, ['redirect/案 file']), /source folder/u);
  assert.throws(() => hashCheckout(root, ['src']), /source file/u);
  assert.throws(() => hashCheckout(root, ['src/../other']), /source path/u);
  assert.throws(() => hashCheckout(root, ['deleted']), /No source files/u);
});
