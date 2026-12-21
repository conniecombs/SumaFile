import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { existsSync } from 'node:fs';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

// `.gitignore` ignores every `bin/` folder, because that is where .NET puts build output. Cargo's standard place for
// a crate's extra programs is `src/bin/`, so a Rust program written there was ignored and never committed: it built
// and passed on the machine that wrote it and failed on CI with "can't find bin". These tests keep that from
// happening again.
const root = fileURLToPath(new URL('../..', import.meta.url));
const git = (...args) => spawnSync('git', args, { cwd: root, encoding: 'utf8' });
const inWorkTree = existsSync(new URL('../../.git', import.meta.url));

// Whether the ignore rules cover `path`, whether or not the file exists or is tracked.
const ignored = path => git('check-ignore', '--no-index', '-q', path).status === 0;

test('a Rust program in src/bin is not ignored by git', { skip: !inWorkTree }, () => {
  for (const path of [
    'crates/any-crate/src/bin/any-program.rs',
    'crates/any-crate/src/bin/any-program/main.rs',
    'plugins/any/backend/src/bin/any-program.rs',
  ]) {
    assert.equal(ignored(path), false, `${path} would be ignored: .gitignore must not cover src/bin/`);
  }
});

test('.NET build output is still ignored', { skip: !inWorkTree }, () => {
  for (const path of [
    'src-winui/SimpleFile.Core/bin/Debug/net10.0/SimpleFile.Core.dll',
    'plugins/git/ui/SumaFile.Git/bin/Release/SumaFile.Git.dll',
    'plugins/file-mix/ui/SumaFile.FileMix/bin/x64/Debug/net10.0-windows/SumaFile.FileMix.deps.json',
    'plugins/intelligent-auto-tagger/ui/SumaFile.IntelligentAutoTagger/bin/Release/SumaFile.IntelligentAutoTagger.dll',
    '.sumafile-local/profile/transfer-queue/job.json',
    'src-winui/SimpleFile.App/obj/project.assets.json',
  ]) {
    assert.equal(ignored(path), true, `${path} must stay ignored`);
  }
});

// Building the WinUI app for an explicit platform puts referenced plugin
// projects under bin/x64/Debug. Cargo's src/bin is never a managed output dir.
const isManagedOutput = path => /\/bin\/(?:x64\/)?(?:Debug|Release)\//.test(path)
  && !path.includes('/src/bin/');

test('an explicit x64 plugin build only exempts managed outputs', () => {
  assert.equal(isManagedOutput('plugins/test/ui/Example/bin/x64/Debug/net10.0-windows/Example.deps.json'), true);
  assert.equal(isManagedOutput('plugins/test/ui/Example/bin/Release/net10.0/Example.runtimeconfig.json'), true);
  assert.equal(isManagedOutput('plugins/test/backend/src/bin/x64/Debug/main.rs'), false);
  assert.equal(isManagedOutput('plugins/test/ui/Example/bin/x64/Support/Important.cs'), false);
});

test('no source file in the working tree is hidden by an ignore rule', { skip: !inWorkTree }, () => {
  // Files that exist, are not tracked and are ignored. On a fresh checkout there are none; on a developer's machine
  // this is the list a commit silently leaves out.
  const listed = git('ls-files', '--others', '--ignored', '--exclude-standard', '--', 'crates', 'plugins', 'ipc');
  assert.equal(listed.status, 0, listed.stderr);
  const hidden = listed.stdout
    .split('\n')
    .filter(Boolean)
    .filter(path => /\.(rs|toml|json|cs|csproj|xaml|mjs)$/.test(path))
    .filter(path => !/(^|\/)(target|obj|node_modules)\//.test(path))
    .filter(path => !isManagedOutput(path));
  assert.deepEqual(hidden, [], 'these source files exist but git ignores them, so they would never be committed');
});
