// Both installers always ship the host, the marketplace archives and both
// bundled.json files. Only the plugin directories depend on feature selection.
export function installerLists() {
  return new Map([['plugins/bundled.json', null], ['plugins/.sumafile-setup/bundled.json', null]]);
}

export function installerComponents(files, lists, expected, { requireAll = false } = {}) {
  const hashes = new Map(files.map(file => [file.path, file.sha256]));
  if (!hashes.has('SumaFile.exe')) throw new Error('Missing installer file: SumaFile.exe');

  // Older releases can offer fewer choices. An incomplete extraction must
  // never be mistaken for an older release that did not offer a plugin.
  const folders = new Map();
  for (const [name, list] of lists) {
    if (!hashes.has(name)) throw new Error('Missing installer file: ' + name);
    if (!Array.isArray(list?.plugins)) throw new Error('Invalid installer list: ' + name);
    for (const { id, manifestSha256 } of list.plugins) {
      if (!expected.includes(id)) throw new Error('Unknown plugin: ' + id);
      if (folders.has(id)) throw new Error('Duplicate plugin: ' + id);
      const folder = name.slice(0, name.lastIndexOf('/') + 1) + id;
      const actual = hashes.get(folder + '/plugin.json');
      if (!actual) throw new Error('Missing plugin manifest: ' + folder);
      if (manifestSha256 !== actual) throw new Error('Plugin manifest mismatch: ' + folder);
      folders.set(id, folder);
    }
  }
  const owners = new Map();
  for (const file of files) {
    const name = file.path;
    if (!/^plugins\//iu.test(name) || lists.has(name)) continue;
    const match = /^(plugins\/(?:\.sumafile-setup\/)?([^/]+))\//u.exec(name);
    if (!match || folders.get(match[2]) !== match[1]) throw new Error('Unknown installer component: ' + name);
    owners.set(name, match[2]);
  }
  if (requireAll) {
    for (const id of expected) {
      if (!folders.has(id)) throw new Error('Missing candidate plugin: ' + id);
    }
  }
  return {
    ids: new Set(folders.keys()),
    // Retain the original inventory order so a separate scan of this selection
    // has the same digest, including when some directories disappear.
    filesFor: selected => files.filter(file => !owners.has(file.path) || selected.includes(owners.get(file.path))),
  };
}
