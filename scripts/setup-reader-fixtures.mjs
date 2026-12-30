// Disposable profiles for the signed package check. Derive both digests
// independently so a desktop/service format change needs an explicit review.
import { createHash } from 'node:crypto';
import { mkdirSync, readFileSync } from 'node:fs';
import { isAbsolute, join } from 'node:path';
import { DatabaseSync } from 'node:sqlite';
import { setupReaders } from './lib/updater-artifacts.mjs';

const root = process.argv[2];
if (!root || !isAbsolute(root)) throw new Error('Expected a fresh absolute test directory.');
mkdirSync(root);

function workspace(values) {
  const digest = createHash('sha256').update('SumaFile update profile v1\0');
  for (const [key] of setupReaders.slice(0, 6)) {
    for (const text of [key, values.get(key)]) {
      const length = Buffer.alloc(4);
      length.writeInt32LE(text === undefined ? -1 : Buffer.byteLength(text));
      digest.update(length);
      if (text !== undefined) digest.update(text);
    }
  }
  return digest.digest('hex');
}

function fixture(name, layoutVersion, damaged = false) {
  const profile = join(root, name);
  const last = join(profile, 'Café # 📁');
  const values = new Map([
    ['workspace-layout', JSON.stringify({ version: layoutVersion, primary: { path: last } })],
    ['lastPath', last],
  ]);
  mkdirSync(profile);
  const metadata = new DatabaseSync(join(profile, 'metadata.db'));
  try {
    metadata.exec('CREATE TABLE settings(key TEXT PRIMARY KEY, value TEXT)');
    const add = metadata.prepare('INSERT INTO settings VALUES (?,?)');
    for (const pair of values) add.run(...pair);
  } finally { metadata.close(); }

  // The original v1 layout has no checksum columns. Even with a matching
  // database digest a target outside the declared destination must fail.
  const leaf = '1234567890abcdef1234567890abcdef.queue';
  const queue = join(profile, 'transfer-queue');
  mkdirSync(queue);
  const path = join(queue, leaf);
  const job = new DatabaseSync(path);
  try {
    job.exec('PRAGMA user_version=1; CREATE TABLE job(created INTEGER,move INTEGER,destination TEXT,' +
      'total INTEGER,example TEXT,state INTEGER,exact INTEGER,policy TEXT);' +
      'CREATE TABLE items(position INTEGER PRIMARY KEY,source TEXT NOT NULL,target TEXT NOT NULL);');
    const target = join(profile, 'output');
    const source = join(last, 'one.txt');
    job.prepare('INSERT INTO job VALUES(1,0,?,1,?,3,0,NULL)').run(target, source);
    job.prepare('INSERT INTO items VALUES(0,?,?)').run(source, join(damaged ? profile : target, 'one.txt'));
  } finally { job.close(); }
  const checkpoint = () => workspace(values) + createHash('sha256').update('SumaFile update transfers v1\0')
    .update('transfer-queue/' + leaf + '\0')
    .update(createHash('sha256').update(readFileSync(path)).digest()).digest('hex');
  if (name !== 'current') return { name, checkpoint: checkpoint() };

  // A newer desktop can commit both workspace and queue changes before
  // losing its startup confirmation. Old consent must not authorize either.
  const previous = checkpoint();
  const settings = new DatabaseSync(join(profile, 'metadata.db'));
  try {
    const updated = JSON.stringify({ version: layoutVersion, primary: { path: join(profile, 'later') } });
    settings.prepare("UPDATE settings SET value=? WHERE key='workspace-layout'").run(updated);
    values.set('workspace-layout', updated);
  } finally { settings.close(); }
  const transfer = new DatabaseSync(path);
  try { transfer.exec('UPDATE job SET created=2'); }
  finally { transfer.close(); }
  return { name, previous, checkpoint: checkpoint() };
}

console.log(JSON.stringify([
  fixture('original', 1), fixture('current', 2),
  fixture('future', 999), fixture('misdirected', 2, true),
]));
