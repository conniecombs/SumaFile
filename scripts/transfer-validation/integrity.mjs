import assert from 'node:assert/strict';
import { mkdirSync, writeFileSync, utimesSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { compare, manifest, summary, verifyCopy } from './manifest.mjs';
import { reset, success, windows } from './engine.mjs';

const stamp = 1_700_000_000;

export function makeTree(dir) {
  const tree = join(dir, 'in/tree');
  mkdirSync(join(tree, 'empty'), { recursive: true });
  mkdirSync(join(tree, 'nested/深い'), { recursive: true });
  for (const [i, name] of [
    'zero',
    '.dotfile',
    'file with spaces.txt',
    'nested/深い/Δ 🚀.bin',
    'nested/one',
    'nested/two',
    'nested/three',
    'deep.bin',
  ].entries()) {
    const size = [0, 1, 4095, 4096, 65535, 65536, 65537, 1048579][i];
    const file = join(tree, name);
    const data = Buffer.alloc(size);
    for (let j = 0; j < size; j++) data[j] = (j * 17 + (j >>> 9) + i) & 255;
    writeFileSync(file, data);
    utimesSync(file, stamp, stamp);
  }
}

export async function integrity(c) {
  const { dir, client } = c;
  for (const operation of ['copy', 'move'])
    for (const verifyContents of [false, true]) {
      await c.test(operation + (verifyContents ? ' verified' : ' default'), async () => {
        reset(dir);
        makeTree(dir);
        const src = join(dir, 'in'),
          out = join(dir, 'out');
        const options = { times: true };
        const before = manifest(src, options);
        const result = success(await client.transfer({ operation, policy: { verifyContents } }), 1);
        if (operation === 'copy') verifyCopy(before, src, out, options);
        else {
          compare(before, manifest(out, options));
          compare(new Map(), manifest(src));
        }
        return { ...summary(before), seconds: result.seconds };
      });
    }
  if (windows)
    await c.test('NTFS streams, attributes and creation time', async () => {
      reset(dir);
      const file = join(dir, 'in', 'metadata.bin');
      writeFileSync(file, 'ordinary stream');
      writeFileSync(file + ':notes', 'private annotation');
      writeFileSync(file + ':second', Buffer.alloc(4097, 13));
      const inspect = (path, prepare = false) =>
        JSON.parse(c.powershell('metadata.ps1', ['-File', path, ...(prepare ? ['-Prepare'] : [])]));
      const before = inspect(file, true),
        contents = manifest(join(dir, 'in'));
      assert.equal(before.streams.length, 2);
      success(await client.transfer({ sources: ['in/metadata.bin'], policy: { verifyContents: true } }), 1);
      assert.deepEqual(inspect(file), before);
      assert.deepEqual(inspect(join(dir, 'out', 'metadata.bin')), before);
      verifyCopy(contents, join(dir, 'in'), join(dir, 'out'));
      return before;
    });
}

export async function operations(c) {
  const { dir, client } = c;
  for (const operation of ['copy', 'move']) {
    for (const [conflict, newer, expected] of [
      ['skip', true, 'old'],
      ['replace', false, 'new'],
      ['keep-both', false, 'both'],
      ['replace-older', true, 'new'],
      ['replace-older', false, 'old'],
      ['replace-different', false, 'new'],
    ])
      await c.test(`${operation} ${conflict} source ${newer ? 'newer' : 'older'}`, async () => {
        reset(dir);
        const src = join(dir, 'in'),
          dst = join(dir, 'out');
        const name = 'item.bin';
        writeFileSync(join(src, name), 'new');
        writeFileSync(join(dst, name), 'old');
        writeFileSync(join(dst, 'item (1).bin'), 'untouched');
        utimesSync(join(src, name), stamp, stamp + (newer ? 60 : -60));
        utimesSync(join(dst, name), stamp, stamp);
        const original = manifest(src),
          target = manifest(dst);
        const r = success(
          await client.transfer({
            sources: ['in/' + name],
            operation,
            conflict,
            policy: { checkMode: 'ignore_times' },
          }),
        );
        if (expected !== 'old') target.set(expected === 'both' ? 'item (2).bin' : name, original.get(name));
        compare(target, manifest(dst));
        compare(operation === 'move' && expected !== 'old' ? new Map() : original, manifest(src));
        return { committed: r.committed };
      });
    await c.test(operation + ' merges preserve unselected children', async () => {
      reset(dir);
      makeTree(dir);
      mkdirSync(join(dir, 'out/tree/nested'), { recursive: true });
      writeFileSync(join(dir, 'out/tree/nested/sentinel'), 'do not delete');
      const dst = join(dir, 'out'),
        src = join(dir, 'in'),
        before = manifest(src);
      const expected = new Map([...manifest(dst), ...before]);
      success(await client.transfer({ operation, conflict: 'replace' }));
      compare(expected, manifest(dst));
      compare(operation === 'move' ? new Map() : before, manifest(src));
      return summary(expected);
    });
  }
}

export async function regressions(c) {
  const { dir, client } = c;
  await c.test('equal length and mtime do not bypass content comparison', async () => {
    reset(dir);
    for (const [side, value] of [
      ['in', 'AAAA'],
      ['out', 'BBBB'],
    ]) {
      const file = join(dir, side, 'same.dat');
      writeFileSync(file, value);
      utimesSync(file, stamp, stamp);
    }
    const before = manifest(join(dir, 'in'));
    const request = { sources: ['in/same.dat'], conflict: 'replace-different' };
    success(await client.transfer({ ...request, policy: { checkMode: 'size_only' } }));
    assert.equal(readFileSync(join(dir, 'out/same.dat'), 'utf8'), 'BBBB');
    success(await client.transfer({ ...request, policy: { checkMode: 'ignore_times', verifyContents: true } }));
    verifyCopy(before, join(dir, 'in'), join(dir, 'out'));
  });
  await c.test('refuse a tree inside itself without side effects', async () => {
    reset(dir);
    makeTree(dir);
    const before = manifest(join(dir, 'in'));
    const result = await client.transfer({ destination: 'in/tree/nested', operation: 'move' });
    assert(result.error, 'recursive move accepted');
    compare(before, manifest(join(dir, 'in')));
  });
  await c.test('a move with no overwrite consent retains both matching files', async () => {
    reset(dir);
    for (const side of ['in', 'out']) writeFileSync(join(dir, side, 'conflict.bin'), 'same');
    const result = await client.transfer({ operation: 'move', sources: ['in/conflict.bin'] });
    assert(result.error);
    for (const side of ['in', 'out']) assert.equal(readFileSync(join(dir, side, 'conflict.bin'), 'utf8'), 'same');
  });
  for (const operation of ['copy', 'move'])
    for (const incoming of ['file', 'folder']) {
      await c.test(operation + ' refuses a ' + incoming + ' over a different type', async () => {
        reset(dir);
        const src = join(dir, 'in'),
          dst = join(dir, 'out');
        const folder = join(incoming === 'file' ? dst : src, 'item');
        mkdirSync(folder);
        writeFileSync(join(folder, 'child'), 'must survive');
        writeFileSync(join(incoming === 'file' ? src : dst, 'item'), 'separate data');
        const before = manifest(src),
          old = manifest(dst);
        const reply = await client.transfer({ operation, sources: ['in/item'], conflict: 'replace' });
        assert(reply.error, 'accepted a file/directory type change');
        assert.equal(reply.committed, 0);
        compare(before, manifest(src));
        compare(old, manifest(dst));
      });
    }
  await c.test('merge move leaves the skipped source and removes only published inputs', async () => {
    reset(dir);
    const src = join(dir, 'in'),
      dst = join(dir, 'out');
    for (const side of [src, dst]) {
      mkdirSync(join(side, 'tree'));
      writeFileSync(join(side, 'tree', 'conflict.txt'), side === src ? 'incoming bytes' : 'existing');
    }
    writeFileSync(join(src, 'tree', 'new.txt'), 'publish');
    const before = manifest(src),
      expected = manifest(dst);
    expected.set('tree/new.txt', before.get('tree/new.txt'));
    before.delete('tree/new.txt');
    success(await client.transfer({ operation: 'move', conflict: 'skip' }));
    compare(before, manifest(src));
    compare(expected, manifest(dst));
  });
  await c.service('destination ownership, retry collisions and source identity', [
    'progress::tests::retry_',
    'progress::tests::a_retried_folder_',
    'progress::tests::cancel_after_a_checksum_move_',
    'progress::kept::a_same_pass_retry_never_splices',
    ...(windows ? ['progress::kept::in_place_edits_between_publication_and_retirement'] : []),
  ]);
}
