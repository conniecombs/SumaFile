import assert from 'node:assert/strict';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import test from 'node:test';
import { pluginSentErrorCodes } from '../lib/plugin-errors.mjs';
import { checkIpcSources } from '../lib/ipc-sources.mjs';

const root = resolve(import.meta.dirname, '../..');
const read = path => readFileSync(resolve(root, path), 'utf8');
const json = path => JSON.parse(read(path));
const commands = json('ipc/schema/v1/commands.json');
const domainMethods = Object.keys(commands.methods).filter(name => !name.startsWith('ipc.'));

test('events.json lists only events the service emits', () => {
  // The retired app's event names and an app.restart-required notification nothing sends were listed beside them.
  const events = json('ipc/schema/v1/events.json');
  assert.deepEqual(Object.keys(events).sort(), ['emitted', 'protocolVersion']);
  assert.doesNotMatch(read('ipc/schema/v1/events.json'), /tauri|restart-required/i);
});

test('declared events can grow without changing the independently required subset', () => {
  const { emitted } = json('ipc/schema/v1/events.json');
  const { types } = json('ipc/schema/v1/types.json');
  const counts = checkIpcSources(root, emitted, types);
  assert.equal(counts.declared, Object.keys(emitted).length);
  emitted.extra = { source: emitted['operation-progress'].source };
  assert.deepEqual(checkIpcSources(root, emitted, types), { ...counts, declared: counts.declared + 1 });
  delete emitted['update-chunk'];
  assert.throws(() => checkIpcSources(root, emitted, types), /missing emitted event: update-chunk/);
});

test('missing Rust sources identify the event or type, including later array entries', () => {
  const { emitted } = json('ipc/schema/v1/events.json');
  const valid = emitted['update-chunk'].source;
  const missing = 'crates/simplefile-service/src/missing.rs';
  emitted['update-chunk'].source = missing;
  assert.throws(() => checkIpcSources(root, emitted, {}), /update-chunk.*src\/missing\.rs/);
  emitted['update-chunk'].source = [valid, missing];
  assert.throws(() => checkIpcSources(root, emitted, {}), /update-chunk.*src\/missing\.rs/);
  emitted['update-chunk'].source = valid;
  for (const source of [missing, [], '../outside.rs', undefined]) {
    assert.throws(() => checkIpcSources(root, emitted, { FileEntry: { source } }), /types\.json FileEntry/);
  }
});

test('the protocol notes follow commands.json', () => {
  const protocol = json('ipc/schema/v1/protocol.json');
  // A count in prose goes stale at the next method; commands.json's domainMethodCount is the count.
  assert.doesNotMatch(protocol.compatibility.notes, /\b\d{2,}\b/);
  assert.equal(commands.domainMethodCount, domainMethods.length);
  assert.deepEqual([...protocol.cancellation.commands].sort(),
    domainMethods.filter(name => commands.methods[name].cancellation === true).sort());
  // The service writes the reason to its error stream, which the app keeps in SumaFile's service.log.
  assert.equal(protocol.inboundOversize.log, '%LOCALAPPDATA%\\SumaFile\\service.log');
});

// A count compared with a number of two or more digits written in the script, such as `handlers.size !== 98`, either
// way round. Other numbers in the scripts (a limit, `.length === 0`) are not a method count.
const countLiteral = /(?:\.size|\.length|domainMethodCount)\s*[!=<>]=?=?\s*\d{2,}\b|\b\d{2,}\s*[!=<>]=?=?\s*\S*(?:\.size|\.length|domainMethodCount)\b/;

test('the schema checks take the method count from commands.json', () => {
  for (const shape of ['if (handlers.size !== 98) {', 'commands.domainMethodCount !== 98', 'if (99 === commands.length)']) {
    assert.match(shape, countLiteral, shape);
  }
  for (const shape of ['const previewLimit = 98;', 'if (handlers.size !== commands.domainMethodCount) {']) {
    assert.doesNotMatch(shape, countLiteral, shape);
  }
  for (const path of ['scripts/check-ipc-schema.mjs', 'scripts/check-winui-parity-gate.mjs']) {
    assert.doesNotMatch(read(path), countLiteral, path);
  }
});

test('the plugin protocol lists every error code the plugin crate sends', () => {
  const sent = [...pluginSentErrorCodes(root)];
  assert.ok(sent.includes('-32700'), 'a malformed frame is answered with -32700');
  assert.deepEqual(Object.keys(json('ipc/schema/plugin/v1/protocol.json').errors).sort(), sent.sort());
});

test('the plugin error codes are read from every source file of the crate', () => {
  // handshake.rs and host.rs send no error today; a code one of them sends later must still reach the table.
  const fake = mkdtempSync(join(tmpdir(), 'plugin-errors-'));
  try {
    mkdirSync(join(fake, 'crates/simplefile-ipc/src'), { recursive: true });
    mkdirSync(join(fake, 'crates/sumafile-plugin/src/nested'), { recursive: true });
    writeFileSync(join(fake, 'crates/simplefile-ipc/src/lib.rs'),
      'pub const ERR_PARSE: i32 = -32700;\npub const ERR_HOST_OWNED: i32 = -32001;\npub const ERR_BUSY: i32 = -32002;\n');
    writeFileSync(join(fake, 'crates/sumafile-plugin/src/lib.rs'), 'use simplefile_ipc::ERR_PARSE;\n');
    writeFileSync(join(fake, 'crates/sumafile-plugin/src/server.rs'), '');
    writeFileSync(join(fake, 'crates/sumafile-plugin/src/handshake.rs'), 'reply(ERR_HOST_OWNED)\n');
    writeFileSync(join(fake, 'crates/sumafile-plugin/src/nested/mod.rs'), 'reply(ERR_BUSY)\n');
    writeFileSync(join(fake, 'crates/sumafile-plugin/src/notes.md'), 'ERR_UNUSED\n');
    assert.deepEqual([...pluginSentErrorCodes(fake)].sort(), ['-32001', '-32002', '-32700']);
  } finally {
    rmSync(fake, { recursive: true, force: true });
  }
});
