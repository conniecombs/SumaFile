// Windows x64 plugin set v1. Export knows the build layout. Import uses only the
// approved index digest, the set directory and the host's allowlist below.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import {
  closeSync, copyFileSync, lstatSync, mkdirSync, mkdtempSync, openSync, readdirSync,
  readFileSync, readSync, renameSync, rmdirSync, rmSync, writeFileSync,
} from 'node:fs';
import { dirname, join, resolve, relative, isAbsolute, sep } from 'node:path';

const bundled = [
  { folder: 'sevenzip', id: 'com.sumafile.sevenzip' },
  { folder: 'remote', id: 'com.sumafile.remote', ui: 'SumaFile.Remote' },
  { folder: 'git', id: 'com.sumafile.git', ui: 'SumaFile.Git' },
];
const optional = [
  { folder: 'text-inspector', id: 'com.sumafile.textinspector', ui: 'SumaFile.TextInspector' },
  { folder: 'file-mix', id: 'com.sumafile.filemix', ui: 'SumaFile.FileMix' },
  { folder: 'intelligent-auto-tagger', id: 'com.sumafile.intelligentautotagger', ui: 'SumaFile.IntelligentAutoTagger' },
];
const sevenZip = ['7za.exe', '7za.dll', '7zxa.dll', 'License.txt', 'SUMAFILE_BUNDLE.md'];
const backend = folder => `sumafile-${folder}-backend.exe`;
const marketplace = ui => `marketplace/${ui}.sfplugin`;
const manifest = id => `plugins/${id}/plugin.json`;
const json = bytes => JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(bytes));
const digest = bytes => createHash('sha256').update(bytes).digest('hex');

// Destination paths are constants. Never resolve a path supplied by an index or ZIP.
function layout(configuration) {
  assert(['Debug', 'Release'].includes(configuration), 'Expected Debug or Release');
  const sources = new Map();
  for (const { folder, id, ui } of bundled) {
    const root = `plugins/${id}`;
    sources.set(manifest(id), `plugins/${folder}/plugin.json`);
    sources.set(`${root}/${backend(folder)}`, `target/${configuration.toLowerCase()}/${backend(folder)}`);
    if (ui) {
      const bin = `plugins/${folder}/ui/${ui}/bin/${configuration}/net10.0-windows10.0.19041.0`;
      for (const suffix of ['.dll', '.Model.dll', '.deps.json']) {
        sources.set(`${root}/${ui}${suffix}`, `${bin}/${ui}${suffix}`);
      }
    } else {
      for (const file of sevenZip) sources.set(`${root}/${file}`, `third_party/7zip/win-x64/${file}`);
    }
  }
  for (const { ui } of optional) sources.set(marketplace(ui), `target/marketplace/${configuration}/${ui}.sfplugin`);
  return sources;
}

function fileHash(file) {
  const sha = createHash('sha256');
  const buffer = Buffer.allocUnsafe(1024 * 1024);
  const fd = openSync(file, 'r');
  try {
    let length;
    while ((length = readSync(fd, buffer))) sha.update(buffer.subarray(0, length));
  } finally {
    closeSync(fd);
  }
  return sha.digest('hex');
}

// Inspect the optional packages with the same .NET ZIP reader as the installer.
// Read flat entries in memory. The child process sees paths as data, never as commands.
function readMarketplace(root) {
  const script = String.raw`
    $ErrorActionPreference = 'Stop'
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $result = @{}
    foreach ($ui in ($env:SF_ASSEMBLIES -split ',')) {
      $zip = [IO.Compression.ZipFile]::OpenRead([IO.Path]::Combine($env:SF_MARKET, "$ui.sfplugin"))
      $sha = [Security.Cryptography.SHA256]::Create()
      try {
        $entries = [ordered]@{}
        if ($zip.Entries.Count -ne 3) { throw "Unexpected entries in $ui" }
        $remaining = 512MB
        foreach ($name in @('plugin.json', "$ui.dll", "$ui.deps.json")) {
          $entry = $zip.GetEntry($name)
          if (!$entry -or $entry.Length -le 0 -or $entry.Length -gt $remaining) { throw "Invalid $name in $ui" }
          $remaining -= $entry.Length
          $stream = $entry.Open()
          try {
            if ($name -eq 'plugin.json') {
              if ($entry.Length -gt 1MB) { throw "Oversized manifest in $ui" }
              $bytes = [IO.BinaryReader]::new($stream).ReadBytes($entry.Length + 1)
              if ($bytes.Length -ne $entry.Length) { throw "Invalid manifest size in $ui" }
              $manifest = [Convert]::ToBase64String($bytes)
              $hash = $sha.ComputeHash($bytes)
            } else {
              # The ZIP length is a claim. Enforce it on the decompressed bytes too.
              $buffer = [byte[]]::new(65536)
              $count = 0L
              $sha.Initialize()
              while (($n = $stream.Read($buffer, 0, $buffer.Length)) -gt 0) {
                $count += $n
                if ($count -gt $entry.Length) { throw "Oversized $name in $ui" }
                [void]$sha.TransformBlock($buffer, 0, $n, $buffer, 0)
              }
              if ($count -ne $entry.Length) { throw "Truncated $name in $ui" }
              [void]$sha.TransformFinalBlock($buffer, 0, 0)
              $hash = $sha.Hash
            }
            $entries[$name] = [BitConverter]::ToString($hash).Replace('-', '').ToLowerInvariant()
          } finally { $stream.Dispose() }
        }
        $result[$ui] = @{ entries = $entries; manifest = $manifest }
      } finally { $sha.Dispose(); $zip.Dispose() }
    }
    ConvertTo-Json -InputObject $result -Depth 4 -Compress`;
  const tool = process.platform === 'win32' ? 'powershell.exe' : 'pwsh';
  return json(execFileSync(tool, ['-NoProfile', '-NonInteractive', '-Command', script], {
    env: { ...process.env, SF_MARKET: join(root, 'marketplace'), SF_ASSEMBLIES: optional.map(p => p.ui).join(',') },
    maxBuffer: 4 * 1024 * 1024, stdio: 'pipe',
  }));
}

function inspectContents(root, configuration, expectedFiles) {
  const files = {};
  for (const path of layout(configuration).keys()) {
    const file = join(root, path);
    const size = lstatSync(file).size;
    assert(size > 0, `Empty file ${path}`);
    assert(size <= (path.endsWith('/plugin.json') ? 1 : 512) * 1024 * 1024, 'Oversized file ' + path);
    files[path] = fileHash(file);
    if (expectedFiles) assert.equal(files[path], expectedFiles[path], `SHA-256 mismatch for ${path}`);
  }
  function describe({ id, folder, ui }, pkg) {
    const bytes = pkg ? Buffer.from(pkg.manifest, 'base64') : readFileSync(join(root, manifest(id)));
    assert(bytes.length <= 1024 * 1024, `Oversized manifest for ${id}`);
    const doc = json(bytes);
    assert.equal(doc.id, id, `Unexpected plugin ID for ${folder}`);
    assert.equal(doc.ui?.assembly, ui && `${ui}.dll`, `Unexpected UI assembly for ${id}`);
    assert.equal(doc.backend?.executable, pkg ? undefined : backend(folder), `Unexpected backend for ${id}`);
    assert.match(doc.version, /^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$/, `Invalid version for ${id}`);
    assert.match(doc.sdkVersion, /^1\.[012]\.(0|[1-9]\d*)$/, `Incompatible SDK for ${id}`);
    const metadata = { id, version: doc.version, sdkVersion: doc.sdkVersion, manifestSha256: digest(bytes) };
    if (pkg) metadata.entries = pkg.entries;
    return metadata;
  }
  const plugins = bundled.map(plugin => describe(plugin));
  const packages = readMarketplace(root);
  for (const plugin of optional) plugins.push(describe(plugin, packages[plugin.ui]));
  return { plugins, files };
}

function inspect(root, configuration, sourceCommit, sdkCommit, expectedFiles) {
  for (const commit of [sourceCommit, sdkCommit]) assert.match(commit, /^[a-f0-9]{40}$/, 'Expected full commit ID');
  const { plugins, files } = inspectContents(root, configuration, expectedFiles);
  return { schemaVersion: 1, platform: 'win-x64', configuration, sourceCommit, sdkCommit, plugins, files };
}

// Demand exact directory contents too, including case. Never follow a junction
// when reading a set or replacing an earlier staging tree.
function checkTree(root, paths, { allowEmpty = false } = {}) {
  assert(lstatSync(root).isDirectory(), `Expected a directory at ${root}`);
  const actual = [];
  function visit(prefix) {
    for (const entry of readdirSync(join(root, prefix), { withFileTypes: true })) {
      const name = prefix + entry.name;
      if (entry.isDirectory()) {
        assert(paths.some(p => p.startsWith(name + '/')), `Unexpected directory ${name}`);
        visit(name + '/');
      } else {
        assert(entry.isFile(), `Link or special file ${name}`);
        actual.push(name);
      }
    }
  }
  visit('');
  // A CI cache may restore only the directory layout. Accept this for an
  // old destination after validating every directory and rejecting links.
  if (allowEmpty && actual.length === 0) return;
  assert.deepEqual(actual.sort(), paths.toSorted(), `Unexpected or missing files in ${root}`);
}

function copy(root, source, destination, path) {
  const file = join(root, source);
  assert(lstatSync(file).isFile(), `Expected a regular file at ${file}`);
  const output = join(destination, path);
  mkdirSync(dirname(output), { recursive: true });
  copyFileSync(file, output);
  return output;
}

// Validate a complete sibling tree before moving anything. If Windows refuses
// the second rename, put the previous tree back. Never clean up a failed restore.
function replaceTree(destination, allowed, populate) {
  assert(destination?.trim(), 'Missing output directory');
  const target = resolve(destination);
  assert(dirname(target) !== target, 'Refusing to replace a filesystem root');
  if (process.platform === 'win32') {
    assert(!/[:*?"<>|]|[. ](?:\\|$)/.test(target.replace(/^[a-z]:/i, '')), 'Ambiguous Windows output path');
  }
  for (let path = target; path !== dirname(path); path = dirname(path)) {
    const stat = lstatSync(path, { throwIfNoEntry: false });
    assert(!stat || stat.isDirectory(), `Unsafe output path ${path}`);
  }
  const parent = dirname(target);
  mkdirSync(parent, { recursive: true });
  const work = mkdtempSync(join(parent, '.plugin-set-'));
  const next = join(work, 'new');
  const old = join(work, 'previous');
  try {
    mkdirSync(next);
    const result = populate(next);
    checkTree(next, allowed);
    const existing = lstatSync(target, { throwIfNoEntry: false });
    if (existing) {
      checkTree(target, allowed, { allowEmpty: true });
      renameSync(target, old);
    }
    try {
      renameSync(next, target);
    } catch (error) {
      if (existing) renameSync(old, target);
      throw error;
    }
    if (existing) rmSync(old, { recursive: true, maxRetries: 3 });
    return result;
  } finally {
    rmSync(next, { recursive: true, force: true });
    if (!lstatSync(old, { throwIfNoEntry: false })) rmdirSync(work);
  }
}

export function exportSet(buildRoot, destination, configuration, sourceCommit, sdkCommit) {
  const sources = layout(configuration);
  return replaceTree(destination, [...sources.keys(), 'set.json'], next => {
    for (const [path, file] of sources) copy(buildRoot, file, next, path);
    const index = inspect(next, configuration, sourceCommit, sdkCommit);
    for (const { folder, id } of optional) {
      const actual = index.plugins.find(p => p.id === id);
      assert.equal(actual.manifestSha256, fileHash(join(buildRoot, 'plugins', folder, 'plugin.json')),
        `Stale marketplace manifest for ${id}`);
    }
    const bytes = JSON.stringify(index, null, 2) + '\n';
    writeFileSync(join(next, 'set.json'), bytes);
    return digest(bytes);
  });
}

export function verifySet(root, configuration, expectedSha256) {
  assert.match(expectedSha256, /^[a-f0-9]{64}$/, 'Expected SHA-256 of set.json');
  checkTree(root, [...layout(configuration).keys(), 'set.json']);
  assert(lstatSync(join(root, 'set.json')).size <= 1024 * 1024, 'Oversized set.json');
  const bytes = readFileSync(join(root, 'set.json'));
  assert.equal(digest(bytes), expectedSha256, 'SHA-256 mismatch for set.json');
  const index = json(bytes);
  assert.equal(index.configuration, configuration, 'Unexpected build configuration');
  assert.deepEqual(index, inspect(root, configuration, index.sourceCommit, index.sdkCommit, index.files),
    'Plugin set metadata disagrees with its payload');
  return index;
}

const debugTools = new Map([
  ['test-tools/sumafile-remote-test-server.exe', 'target/debug/sumafile-remote-test-server.exe'],
  ...['Example.Plugin.dll', 'Example.Plugin.deps.json', 'plugin.json'].map(file => [
    'test-tools/template/' + file, 'templates/sumafile-plugin/ui/Example.Plugin/bin/Debug/net10.0-windows/' + file,
  ]),
]);

// Archive names are defined by the host, including non-shipping Debug fixtures.
export function archiveEntries(configuration) {
  const paths = ['LICENSE.txt', 'THIRD-PARTY.json', 'THIRD-PARTY-NOTICES.txt', 'set.sha256', 'set/set.json'];
  for (const path of layout(configuration).keys()) paths.push('set/' + path);
  if (configuration === 'Debug') paths.push(...debugTools.keys());
  return paths;
}

export function importSet(root, destination, configuration, expectedSha256, build = undefined) {
  const inside = relative(resolve(root), resolve(destination));
  assert(isAbsolute(inside) || inside === '..' || inside.startsWith('..' + sep), 'Output overlaps plugin set');
  const index = verifySet(root, configuration, expectedSha256);
  const paths = [...layout(configuration).keys()];
  // The build record and test tools travel with the same directory rename.
  // They are siblings of the shipping folders and never enter the payload.
  const allowed = [...paths, 'plugins/bundled.json'];
  const tools = build && configuration === 'Debug' ? debugTools : new Map();
  if (build) allowed.push('receipt.json', ...tools.keys());
  return replaceTree(destination, allowed, next => {
    for (const path of paths) {
      const file = copy(root, path, next, path);
      assert.equal(fileHash(file), index.files[path], `Staged file changed: ${path}`);
    }
    const plugins = bundled.map(({ id }) => ({ id, manifestSha256: fileHash(join(next, manifest(id))) }));
    writeFileSync(join(next, 'plugins/bundled.json'), JSON.stringify({ plugins }));
    if (build) {
      for (const [path, file] of tools) copy(build.dir, build.archiveSha256 ? path : file, next, path);
      writeFileSync(join(next, 'receipt.json'), JSON.stringify({
        index, inventory: build.inventory, notices: build.notices, archiveSha256: build.archiveSha256,
      }));
    }
    return index;
  });
}

// Source migration comparison. Recompilation can change binary bytes and .deps.json,
// so report each difference for review. Identical manifests and tools are mandatory.
export function compareSets(first, second, configuration, firstSha256, secondSha256) {
  const a = verifySet(first, configuration, firstSha256);
  const b = verifySet(second, configuration, secondSha256);
  assert.equal(a.sdkCommit, b.sdkCommit, 'Different SDK revisions');
  return { configuration, first: a.sourceCommit, second: b.sourceCommit, differences: differencesBetween(a, b) };
}

// Publishing a self-contained app can change marketplace dependency descriptors.
// Read the actual portable files without touching them or trusting a claimed revision.
export function comparePortable(payload, candidate, sha256) {
  const b = verifySet(candidate, 'Release', sha256);
  return differencesBetween(inspectPayload(payload, 'Release'), b);
}

function inspectPayload(payload, configuration) {
  const expected = [...layout(configuration).keys(), 'plugins/bundled.json'];
  for (const folder of ['plugins', 'marketplace']) {
    const prefix = folder + '/';
    checkTree(join(payload, folder), expected.filter(f => f.startsWith(prefix)).map(f => f.slice(prefix.length)));
  }
  const a = inspectContents(payload, configuration);
  const plugins = bundled.map(({ id }) => ({ id, manifestSha256: a.files[manifest(id)] }));
  const approvals = join(payload, 'plugins/bundled.json');
  assert(lstatSync(approvals).size <= 1024 * 1024, 'Oversized portable approvals');
  assert.deepEqual(json(readFileSync(approvals)), { plugins }, 'Unexpected portable approvals');
  return a;
}

// A clean copy of an installed payload can demonstrate compatibility but has
// neither a trusted set index nor the original archive. Never emit a receipt.
export function inventoryPayload(payload, versions) {
  const { plugins, files } = inspectPayload(payload, 'Release');
  assert.deepEqual(Object.fromEntries(plugins.map(p => [p.id, p.version])), versions,
    'Installed plugin versions differ from plugins.lock.json');
  return { archiveVerified: false, plugins, files };
}

// Run again after MSBuild publish and the final payload copy. No rebuilt files
// or extra marketplace packages are acceptable at this point.
export function verifyPayload(payload, configuration, index) {
  assert.equal(index.configuration, configuration, 'Unexpected build configuration');
  const actual = inspectPayload(payload, configuration);
  assert.deepEqual(actual.files, index.files, 'Published plugin files differ from the imported set');
  assert.deepEqual(actual.plugins, index.plugins, 'Published plugin metadata differs from the imported set');
}

function differencesBetween(a, b) {
  const differences = [];
  function compare(file, before, after, reason) {
    if (before !== after) differences.push({ file, before, after, reason });
  }
  for (const [i, plugin] of a.plugins.entries()) {
    const other = b.plugins[i];
    assert.equal(plugin.manifestSha256, other.manifestSha256, `Different manifest for ${plugin.id}`);
    for (const [entry, hash] of Object.entries(plugin.entries ?? {})) {
      compare(`${plugin.id}/${entry}`, hash, other.entries[entry],
        entry.endsWith('.dll') ? 'Managed assembly' : 'Managed dependency metadata');
    }
  }
  for (const [path, hash] of Object.entries(a.files)) {
    if (sevenZip.some(name => path.endsWith('/' + name))) {
      assert.equal(hash, b.files[path], `Different 7-Zip payload: ${path}`);
    }
    const reason = path.endsWith('.sfplugin') ? 'ZIP package, including timestamps and compression'
      : path.endsWith('.exe') ? 'Rust backend' : path.endsWith('.dll') ? 'Managed assembly' : 'Managed dependency metadata';
    compare(path, hash, b.files[path], reason);
  }
  return differences;
}

if (import.meta.main) {
  const [command, ...args] = process.argv.slice(2);
  const action = { export: exportSet, verify: verifySet, import: importSet, compare: compareSets };
  try {
    assert(Object.hasOwn(action, command) && action[command].length === args.length,
      'Expected export <build> <out> <config> <sourceCommit> <sdkCommit>, verify <set> <config> <sha256>, ' +
      'import <set> <stage> <config> <sha256>, or compare <first> <second> <config> <firstSha256> <secondSha256>');
    const result = action[command](...args);
    console.log(command === 'export' ? result : JSON.stringify(result, null, 2));
  } catch (error) {
    console.error(error.message);
    process.exitCode = 1;
  }
}
