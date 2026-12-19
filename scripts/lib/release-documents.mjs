import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { readReleaseNotes, releaseLabel } from './release-version.mjs';

// These are entry points for current users. Changelogs, archived release
// notes and qualification reports deliberately link to earlier releases.
const guides = ['README', 'USER_GUIDE', 'SUPPORT', 'REFERENCE', 'ROADMAP', 'VALIDATION'];

export function checkReleaseDocuments(root, version, read = file => readFileSync(join(root, file), 'utf8')) {
  const { file: notesPath, source: notes } = readReleaseNotes(root, version);
  const readme = read('README.md');
  const published = `https://github.com/conniecombs/SumaFile/blob/${version.tag}/`;
  const artifacts = ['-setup.exe', '.msi', '-portable.zip']
    .map(suffix => `SumaFile_${version.display}_x64-winui${suffix}`);
  const errors = [];

  function requireText(file, source, required) {
    for (const item of required) {
      if (!source.includes(item)) errors.push(`${file} is missing ${item}`);
    }
  }

  requireText('README.md', readme, [releaseLabel(version), artifacts[0], '## Known limitations',
    '### Switching from 1.x', '## AI-assisted development', '%APPDATA%\\com.simplefile.desktop']);
  // A badge alone doesn't get readers to the release notes section linked by the guides.
  const section = readme.split(/^## Release notes\s*$/mu)[1]?.split(/^## /mu)[0] ?? '';
  requireText('README.md#release-notes', section, [`](${notesPath})`]);
  requireText(notesPath, notes, [...artifacts, 'latest-winui.json', '## Known limitations',
    `](${published}README.md#switching-from-1x)`, `](${published}docs/VALIDATION.md)`]);

  const changelog = read('docs/CHANGELOG.md');
  const current = changelog.split(/^## \[Unreleased\]/mu)[1]?.split(/^## \[/mu)[1] ?? '';
  if (!current.startsWith(`${version.display}]`) || !current.includes(`](RELEASE_${version.display}.md)`)) {
    errors.push(`docs/CHANGELOG.md must link ${notesPath} in the newest release entry`);
  }

  for (const file of ['README.md', ...guides.map(name => `docs/${name}.md`), notesPath]) {
    const source = file === notesPath ? notes : file === 'README.md' ? readme : read(file);
    for (const [, target] of source.matchAll(/\]\(([^)\s]+)\)/gu)) {
      const linked = /(?:^|\/)RELEASE_([^/]+?)\.md(?:[?#]|$)/u.exec(target)?.[1];
      if (linked && linked !== version.display) errors.push(`${file} links to outdated notes: ${target}`);
      if (file === notesPath && target.includes('github.com/conniecombs/SumaFile/blob/') && !target.startsWith(published)) {
        errors.push(`${file} must link to documentation at ${version.tag}: ${target}`);
      }
    }
    for (const [name] of source.matchAll(/SumaFile_\d[\w.-]*_x64-winui(?:-setup\.exe|\.msi|-portable\.zip)\b/gu)) {
      if (!artifacts.includes(name)) errors.push(`${file} refers to an outdated package: ${name}`);
    }
  }
  if (errors.length) throw new Error(errors.join('\n'));
  return notesPath;
}
