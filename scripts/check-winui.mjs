// Share the release and standalone checks without invoking npm or cmd.exe again.
import { execFileSync } from 'node:child_process';
import { resolve } from 'node:path';

const options = { cwd: resolve(import.meta.dirname, '..'), stdio: 'inherit' };
const args = process.argv.slice(2);
const architectureOnly = args[0] === '--architecture-only';
const project = ['--project', 'tools/WindowArchitecture'];

// The checkout command prints the verified source directory. Actions keeps
// it outside the host's target tree, so pass that exact path to the tests.
const pluginSource = architectureOnly ? null : execFileSync(
  process.execPath, ['scripts/prepare-plugins.mjs', '--checkout-only'],
  { ...options, stdio: ['ignore', 'pipe', 'inherit'], encoding: 'utf8' },
).trim();
execFileSync('dotnet', ['run', ...project, '--', '--self-test'], options);
execFileSync('dotnet', ['run', '--no-build', ...project, ...(architectureOnly ? args.slice(1) : [])], options);
if (!architectureOnly) {
  execFileSync('dotnet', ['test', 'src-winui/SimpleFile.Tests/SimpleFile.Tests.csproj', '-c', 'Debug', '--nologo', ...args], {
    ...options, env: { ...process.env, SUMAFILE_TEST_PLUGIN_SOURCE: pluginSource },
  });
}
