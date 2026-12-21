// Build notices from the resolved Windows build, without adding a package manager.
// Prefer the files in the restored dependency. For packages that omit them,
// use the offline, version-pinned copies in packaging/third-party.
import { createHash } from 'node:crypto';
import { existsSync, readFileSync, readdirSync, realpathSync, statSync } from 'node:fs';
import { dirname, isAbsolute, join, relative, resolve, sep } from 'node:path';

const noticeName = /^(?:licen[cs]e|copying|unlicense|notice|copyright|third[-_ ]?party[-_ ]?notices?)(?:[-._ ]|$)/i;
const compare = (a, b) => a < b ? -1 : a > b ? 1 : 0;
const digest = (text) => createHash('sha256').update(text).digest('hex');
const json = (file) => JSON.parse(readFileSync(file, 'utf8').replace(/^\uFEFF/, ''));

export function rustComponents(metadata, roots) {
  const packages = new Map(metadata.packages.map(item => [item.id, item]));
  const edges = new Map(metadata.resolve.nodes.map(node => [node.id, node.deps]));
  const pending = roots.map(name => {
    const found = metadata.packages.find(pkg => !pkg.source && pkg.name === name);
    if (!found) throw new Error('Missing release crate ' + name);
    return found.id;
  });
  const seen = new Set();
  const output = [];
  while (pending.length > 0) {
    const id = pending.pop();
    if (seen.has(id)) continue;
    seen.add(id);
    const pkg = packages.get(id);
    if (!pkg || !edges.has(id)) throw new Error('Incomplete Cargo graph at ' + id);
    for (const edge of edges.get(id)) {
      if (edge.dep_kinds.some(kind => kind.kind === null)) pending.push(edge.pkg);
    }
    if (!pkg.source) continue;
    if (pkg.source !== 'registry+https://github.com/rust-lang/crates.io-index') {
      throw new Error('Review the new Cargo source for ' + pkg.name);
    }
    output.push({
      ecosystem: 'Cargo', name: pkg.name, version: pkg.version,
      license: pkg.license || pkg.license_file || 'See package',
      source: 'https://crates.io/crates/' + pkg.name + '/' + pkg.version,
      folder: dirname(pkg.manifest_path), explicit: pkg.license_file,
    });
  }
  return output;
}

// Only read simple text fields. Never expand DTDs, entities or external references.
function field(xml, element) {
  const match = new RegExp('<' + element + '(?:\\s[^>]*)?>([^<]+)</' + element + '>', 'i').exec(xml);
  return match?.[1].trim().replace(/&amp;/g, '&').replace(/\s+/g, ' ');
}

export function nugetComponents(manifests, folders) {
  const output = new Map();
  for (const file of manifests) {
    const { libraries } = json(file);
    for (const [key, item] of Object.entries(libraries)) {
      if (item.type !== 'package' && item.type !== 'runtimepack') continue;
      const normal = key.replace(/^runtimepack\./i, '');
      if (output.has(normal.toLowerCase())) continue;
      if (!/^[a-z0-9][a-z0-9._-]*\/[0-9][a-z0-9._+-]*$/i.test(normal)) throw new Error('Invalid package name ' + key);
      const [name, version] = normal.split('/');
      const folder = folders.map(dir => join(dir, normal.toLowerCase())).find(existsSync);
      if (!folder) throw new Error('Missing restored NuGet package ' + key);
      const xml = readFileSync(join(folder, name.toLowerCase() + '.nuspec'), 'utf8');
      const license = field(xml, 'license') || field(xml, 'licenseUrl');
      if (!license) throw new Error('Review missing license metadata for ' + key);
      output.set(normal.toLowerCase(), {
        ecosystem: 'NuGet', name, version, license,
        copyright: field(xml, 'copyright'), source: 'https://www.nuget.org/packages/' + normal,
        folder, explicit: /<license\s+[^>]*type=["']file["']/i.test(xml) ? license : null,
      });
    }
  }
  return [...output.values()];
}

function relativeFile(folder, name) {
  const inside = relative(folder, realpathSync(resolve(folder, name)));
  if (!inside || isAbsolute(inside) || inside === '..' || inside.startsWith('..' + sep)) {
    throw new Error('Package notice points outside its package');
  }
  return inside.split(sep).join('/');
}

function readNotice(path) {
  if (statSync(path).size > 8 * 1024 * 1024) throw new Error('Review oversized notice ' + path);
  const bytes = readFileSync(path);
  const encoding = bytes[0] === 255 && bytes[1] === 254 ? 'utf-16le' : 'utf-8';
  const text = new TextDecoder(encoding, { fatal: true }).decode(bytes).replace(/\r\n?/g, '\n').trimEnd();
  if (!text || text.includes('\0')) throw new Error('Review unreadable notice ' + path);
  return text;
}

function notices(base, explicit) {
  const folder = realpathSync(base);
  const selected = new Set();
  if (explicit) selected.add(relativeFile(folder, explicit));
  function visit(current) {
    for (const entry of readdirSync(current, { withFileTypes: true })) {
      const file = join(current, entry.name);
      if (entry.isDirectory()) visit(file);
      if (entry.isFile() && noticeName.test(entry.name)) selected.add(relativeFile(folder, file));
    }
  }
  visit(folder);
  return [...selected].sort(compare).map(name => ({ name, text: readNotice(join(folder, name)) }));
}

function pinnedNotices(folder, pins, entry) {
  const key = [entry.ecosystem, entry.name, entry.version].join('/');
  const pin = pins[key];
  if (!pin) return [];
  if (pin.license !== entry.license) throw new Error('Review changed license for ' + key);
  return pin.files.map(({ file, source, sha256, shared }) => {
    if (!/^[a-z0-9-]+\.txt$/.test(file) ||
        !/^https:\/\/github\.com\/[\w.-]+\/[\w.-]+\/blob\/[a-f0-9]{40}\/[\w.-]+$/.test(source)) {
      throw new Error('Invalid notice source for ' + key);
    }
    if (shared && (shared !== 'Apache-2.0' || !entry.license.split(' OR ').includes(shared))) {
      throw new Error('Unexpected shared license for ' + key);
    }
    const text = readNotice(join(folder, relativeFile(folder, file)));
    if (digest(text) !== sha256) throw new Error('Changed notice text for ' + key);
    const name = shared ? 'Shared ' + shared + ' text' : 'Upstream ' + source.split('/').at(-1);
    return { name, text, source };
  });
}

// Reuse the producer's resolved notices, including optional plugin dependencies
// that have no entry in the host's dependency graph. Reassign IDs during rendering.
export function pluginComponents(inventory, text) {
  if (inventory.schema !== 1 || digest(text) !== inventory.noticesSha256 || !inventory.packages?.length) {
    throw new Error('Invalid plugin dependency inventory');
  }
  const parts = text.trimEnd().split(/\n\n======== \[(\d+)\] ========\n\n/);
  const texts = new Map();
  for (let i = 1; i < parts.length; i += 2) texts.set(Number(parts[i]), parts[i + 1]);
  return inventory.packages.map(({ notices, ...entry }) => {
    const embedded = notices.map(({ name, id, sha256, source }) => {
      const body = texts.get(id);
      if (!body || digest(body) !== sha256) throw new Error('Invalid plugin notice for ' + entry.name);
      return { name, text: body, source };
    });
    return { ...entry, embedded };
  });
}

// Repeated copies of, for example, the Apache license share a text section.
// Keep each distinct copyright and every file name associated with its package.
export function renderNotices(components, supplements) {
  const folderRoot = supplements && realpathSync(supplements);
  const pins = folderRoot ? json(join(folderRoot, 'sources.json')) : {};
  const texts = new Map();
  const packages = [];
  const seen = new Set();
  const key = c => c.ecosystem + ' / ' + c.name + ' ' + c.version;
  const lines = [
    'SumaFile   |   Third-party notices', '',
    'Windows x64   ·   Package index followed by license and notice texts',
    'Find a package by name. Search for its bracketed number to read the text below.',
    'A package with no enclosed text links to its declared source and license metadata.',
    'SumaFile uses the MIT license in LICENSE.txt. See LICENSE-oculante.txt for the media port',
    'and plugins/com.sumafile.sevenzip/License.txt for the bundled 7-Zip files.', '',
    'The index covers normal dependencies of the Windows Rust targets and the package and',
    'runtime pack records in the published application and plugin dependency manifests.',
    'This inventory can include transitive dependencies removed during linking.', '',
    'PACKAGE INDEX', '',
  ];
  for (const item of [...components].sort((a, b) => compare(key(a), key(b)))) {
    if (seen.has(key(item))) throw new Error('Duplicate package ' + key(item));
    seen.add(key(item));
    const { folder, explicit, embedded, ...entry } = item;
    entry.notices = [];
    lines.push(key(item), '  ' + entry.license, '  ' + entry.source);
    if (entry.copyright) lines.push('  ' + entry.copyright);
    const enclosed = embedded ?? notices(folder, explicit);
    const files = enclosed.length ? enclosed : pinnedNotices(folderRoot, pins, entry);
    for (const { name, text, source } of files) {
      const sha256 = digest(text);
      if (!texts.has(sha256)) texts.set(sha256, { id: texts.size + 1, text });
      const id = texts.get(sha256).id;
      lines.push('  [' + id + '] ' + name);
      if (source) lines.push('    ' + source);
      entry.notices.push({ name, id, sha256, ...(source && { source }) });
    }
    if (!entry.notices.length) lines.push('  No separate notice file in this package');
    packages.push(entry);
    lines.push('');
  }
  lines.push('LICENSE AND NOTICE TEXTS');
  for (const { id, text } of texts.values()) lines.push('', '======== [' + id + '] ========', '', text);
  const text = lines.join('\n') + '\n';
  return { text, index: { schema: 1, noticesSha256: digest(text), packages } };
}
