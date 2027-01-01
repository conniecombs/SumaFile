import { execFileSync } from 'node:child_process';
import { copyFileSync, readFileSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { verifyImport } from './prepare-plugins.mjs';
import { pluginComponents, nugetComponents, renderNotices, rustComponents } from './lib/third-party-notices.mjs';

const root = fileURLToPath(new URL('../', import.meta.url));
if (process.argv.length !== 3) throw new Error('Supply the staged WinUI payload folder');
const payload = resolve(process.argv[2]);
const metadata = JSON.parse(execFileSync('cargo', [
  'metadata', '--format-version', '1', '--locked', '--features', 'simplefile-service/engine',
  '--filter-platform', 'x86_64-pc-windows-msvc',
], { cwd: root, encoding: 'utf8', maxBuffer: 32 * 1024 * 1024, windowsHide: true }));
const crates = rustComponents(metadata, [
  'simplefile-service', 'sumafile-media', 'sumafile-video',
]);

const manifests = ['SumaFile.deps.json', 'SumaFile.Supervisor.deps.json'].map(name => join(payload, name));
const { inventory, notices } = verifyImport(payload, 'Release');
const external = pluginComponents(inventory, notices);
const folder = join(payload, 'plugins/com.sumafile.sevenzip');
const provenance = readFileSync(join(folder, 'SUMAFILE_BUNDLE.md'), 'utf8');
const version = provenance.match(/^- Version: ([0-9.]+) /m)?.[1];
if (!version) throw new Error('Missing 7-Zip bundle version');
external.push({ ecosystem: 'Native', name: '7-Zip Extra', version, source: 'https://www.7-zip.org/download.html',
  license: 'See the bundled License.txt', folder });
const assets = JSON.parse(readFileSync(join(root, 'src-winui/SimpleFile.App/obj/project.assets.json'), 'utf8')
  .replace(/^\uFEFF/, ''));
const dependencies = nugetComponents(manifests, Object.keys(assets.packageFolders));
if (!crates.length || !dependencies.length) throw new Error('Empty release dependency inventory');
const combined = new Map();
for (const item of [...external, ...crates, ...dependencies]) {
  combined.set([item.ecosystem, item.name, item.version].join('/'), item);
}
const { text, index } = renderNotices([...combined.values()], join(root, 'packaging/third-party'));
copyFileSync(join(root, 'LICENSE'), join(payload, 'LICENSE.txt'));
writeFileSync(join(payload, 'THIRD-PARTY-NOTICES.txt'), text);
writeFileSync(join(payload, 'THIRD-PARTY.json'), JSON.stringify(index, null, 2) + '\n');
const missing = index.packages.filter(entry => !entry.notices.length).length;
console.log('Third-party notices for %d dependencies. %d include metadata only.', index.packages.length, missing);
