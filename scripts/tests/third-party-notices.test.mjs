import assert from 'node:assert/strict';
import { mkdtempSync, mkdirSync, readFileSync, writeFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { pluginComponents, nugetComponents, renderNotices, rustComponents } from '../lib/third-party-notices.mjs';

function fixture(t) {
  const root = mkdtempSync(join(tmpdir(), 'sumafile-notices-'));
  t.after(() => rmSync(root, { recursive: true, force: true }));
  return root;
}

test('Cargo release roots follow normal dependencies once, excluding tools and tests', () => {
  const packages = ['app', 'library', 'dep', 'dev', 'build'].map((id, i) => ({
    name: id, id, version: '1.2.3', license: 'MIT', manifest_path: id + '/Cargo.toml',
    source: i < 2 ? null : 'registry+https://github.com/rust-lang/crates.io-index',
  }));
  const edge = (pkg, kind = null) => ({ pkg, dep_kinds: [{ kind }] });
  const metadata = { packages, resolve: { nodes: [
    { id: 'app', deps: [edge('library'), edge('dep'), edge('dev', 'dev'), edge('build', 'build')] },
    { id: 'library', deps: [edge('dep')] }, { id: 'dep', deps: [] },
  ] } };
  const result = rustComponents(metadata, ['app']);
  assert.deepEqual(result.map(item => item.name), ['dep']);
  assert.throws(() => rustComponents(metadata, ['absent']), /Missing release crate/);
  packages[2].source = 'registry+unreviewed';
  assert.throws(() => rustComponents(metadata, ['app']), /new Cargo source/);
});

test('runtime packs and plugin manifests share the restored NuGet license, including file references', t => {
  const root = fixture(t);
  const folder = join(root, 'sdk', '1.2.3');
  mkdirSync(folder, { recursive: true });
  writeFileSync(join(folder, 'sdk.nuspec'),
    '<metadata><license type="file">terms.md</license><copyright>A &amp; B</copyright></metadata>');
  writeFileSync(join(folder, 'terms.md'), 'Contents');
  const file = join(root, 'app.deps.json');
  writeFileSync(file, JSON.stringify({ libraries: {
    'app/3.0.0': { type: 'project' },
    'runtimepack.SDK/1.2.3': { type: 'runtimepack' },
    'SDK/1.2.3': { type: 'package' },
  } }));
  const components = nugetComponents([file, file], [root]);
  assert.equal(components.length, 1);
  const { text } = renderNotices(components);
  assert.match(text, /A & B/);
  assert.match(text, /Contents/);
  assert.throws(() => nugetComponents([file], []), /Missing restored/);
  writeFileSync(file, JSON.stringify({ libraries: { '../1.2.3': { type: 'package' } } }));
  assert.throws(() => nugetComponents([file], [root]), /Invalid package name/);
});

test('notice sections retain nested native licenses, deduplicate texts and omit private paths', t => {
  const folder = fixture(t);
  const nested = join(folder, 'vendor', 'decoder');
  mkdirSync(nested, { recursive: true });
  writeFileSync(join(folder, 'LICENSE-MIT'), 'Terms\r\n');
  writeFileSync(join(nested, 'License.txt'), 'Additional decoder terms');
  writeFileSync(join(folder, 'NOTICE.txt'), 'Terms\n');
  const one = { ecosystem: 'Cargo', name: 'one', version: '1', license: 'MIT', source: 'registry', folder };
  const two = { ...one, name: 'two' };
  const first = renderNotices([one, two]);
  assert.deepEqual(first, renderNotices([two, one]));
  assert.equal(first.index.packages[0].notices.length, 3);
  assert.equal(first.text.split('Additional decoder terms').length, 2);
  assert.equal(first.text.split('\nTerms\n').length, 2);
  assert.match(first.text, /vendor\/decoder\/License.txt/);
  assert.equal(first.text.includes(folder), false);
  assert.equal('folder' in first.index.packages[0], false);
  assert.throws(() => renderNotices([{ ...one, folder: nested, explicit: '../../LICENSE-MIT' }]), /outside/);
  assert.throws(() => renderNotices([one, one]), /Duplicate/);
});

test('packages without an enclosed notice remain visible and damaged notice files fail the build', t => {
  const folder = fixture(t);
  const entry = { ecosystem: 'Cargo', name: 'only-metadata', version: '1', license: 'MIT', folder, source: 'registry' };
  assert.match(renderNotices([entry]).text, /No separate notice file/);
  writeFileSync(join(folder, 'COPYING'), Buffer.from([0, 1, 0]));
  assert.throws(() => renderNotices([entry]), /unreadable/);
});

test('upstream notices match each pinned package and never replace an enclosed file', t => {
  const folder = fixture(t);
  const dir = join(import.meta.dirname, '../../packaging/third-party');
  const pins = JSON.parse(readFileSync(join(dir, 'sources.json'), 'utf8'));
  const entries = Object.entries(pins).map(([key, { license }]) => {
    const [ecosystem, name, version] = key.split('/');
    return { ecosystem, name, version, license, folder, source: 'registry' };
  });
  const { text, index } = renderNotices(entries, dir);
  assert.ok(index.packages.length > 0);
  for (const pkg of index.packages) {
    assert.ok(pkg.notices.length);
    for (const notice of pkg.notices) {
      assert.ok(text.includes(notice.source));
      assert.match(notice.sha256, /^[0-9a-f]{64}$/);
    }
  }
  assert.match(text, /Shared Apache-2.0 text/);
  const pkg = entries[0];
  assert.throws(() => renderNotices([{ ...pkg, license: 'changed' }], dir), /changed license/);
  assert.deepEqual(renderNotices([{ ...pkg, version: '99.0.0' }], dir).index.packages[0].notices, []);
  writeFileSync(join(folder, 'LICENSE'), 'Enclosed text');
  const enclosed = renderNotices([pkg], dir).index.packages[0].notices;
  assert.equal(enclosed.length, 1);
  assert.equal(enclosed[0].name, 'LICENSE');
  assert.equal('source' in enclosed[0], false);
});

test('changed files, unsafe names and mismatched license references stop notice generation', t => {
  const folder = fixture(t);
  const dir = fixture(t);
  const component = { ecosystem: 'Cargo', name: 'demo', version: '1', license: 'MIT', folder, source: 'registry' };
  const file = { file: 'license.txt', sha256: 'a'.repeat(64), source: 'https://github.com/demo/demo/blob/' + 'b'.repeat(40) + '/LICENSE' };
  writeFileSync(join(dir, file.file), 'Changed after review');
  for (const [change, expected] of [
    [{}, /Changed notice text/],
    [{ file: '../license.txt' }, /Invalid notice source/],
    [{ source: 'https://github.com/demo/demo/blob/main/LICENSE' }, /Invalid notice source/],
    [{ shared: 'Apache-2.0' }, /Unexpected shared license/],
  ]) {
    const pins = { 'Cargo/demo/1': { license: component.license, files: [{ ...file, ...change }] } };
    writeFileSync(join(dir, 'sources.json'), JSON.stringify(pins));
    assert.throws(() => renderNotices([component], dir), expected);
  }
});

test('the import preserves optional plugin notices and rejects mismatched text and IDs', t => {
  const folder = fixture(t);
  writeFileSync(join(folder, 'LICENSE'), 'sample license');
  const item = { ecosystem: 'NuGet', name: 'Optional', version: '1.0', license: 'MIT', source: 'registry', folder };
  const { index, text } = renderNotices([item]);
  const imported = pluginComponents(index, text);
  assert.deepEqual(renderNotices(imported), { index, text });
  assert.throws(() => pluginComponents(index, text + 'changed'), /inventory/);
  index.packages[0].notices[0].id++;
  assert.throws(() => pluginComponents(index, text), /notice/);
});
