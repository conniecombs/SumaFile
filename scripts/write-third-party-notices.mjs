import { execFileSync } from 'node:child_process';
import { copyFileSync, readFileSync, readdirSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { nugetComponents, renderNotices, rustComponents } from './lib/third-party-notices.mjs';

const root = fileURLToPath(new URL('../', import.meta.url));
if (process.argv.length !== 3) throw new Error('Supply the staged WinUI payload folder');
const payload = resolve(process.argv[2]);
const metadata = JSON.parse(execFileSync('cargo', [
  'metadata', '--format-version', '1', '--locked', '--filter-platform', 'x86_64-pc-windows-msvc',
], { cwd: root, encoding: 'utf8', maxBuffer: 32 * 1024 * 1024, windowsHide: true }));
const crates = rustComponents(metadata, [
  'simplefile-service', 'sumafile-media', 'sumafile-video',
  'sumafile-sevenzip-backend', 'sumafile-remote-backend', 'sumafile-git-backend',
]);

const manifests = [join(payload, 'SumaFile.deps.json')];
const plugins = join(payload, 'plugins');
for (const dir of readdirSync(plugins, { withFileTypes: true }).filter(entry => entry.isDirectory())) {
  for (const file of readdirSync(join(plugins, dir.name))) {
    if (file.endsWith('.deps.json')) manifests.push(join(plugins, dir.name, file));
  }
}
const assets = JSON.parse(readFileSync(join(root, 'src-winui/SimpleFile.App/obj/project.assets.json'), 'utf8')
  .replace(/^\uFEFF/, ''));
const dependencies = nugetComponents(manifests, Object.keys(assets.packageFolders));
if (!crates.length || !dependencies.length) throw new Error('Empty release dependency inventory');
const { text, index } = renderNotices([...crates, ...dependencies], join(root, 'packaging/third-party'));
copyFileSync(join(root, 'LICENSE'), join(payload, 'LICENSE.txt'));
writeFileSync(join(payload, 'THIRD-PARTY-NOTICES.txt'), text);
writeFileSync(join(payload, 'THIRD-PARTY.json'), JSON.stringify(index, null, 2) + '\n');
const missing = index.packages.filter(entry => !entry.notices.length).length;
console.log('Third-party notices for %d crates and %d NuGet packages. %d include metadata only.',
  crates.length, dependencies.length, missing);
