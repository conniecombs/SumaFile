// Preloaded only in the workflow subprocess. Run the fixture explicitly with
// Node so it never needs a shell, executable bit or platform-specific shim.
import childProcess from 'node:child_process';
import { syncBuiltinESMExports } from 'node:module';
import { join } from 'node:path';

const { TEST_GIT_PATH, HOME } = process.env;
if (!TEST_GIT_PATH || !HOME) throw new Error('Missing offline GitHub fixture');
delete process.env.TEST_GIT_PATH;

// PATH in the child points only at the fixture. Only Git gets the real PATH
// and it may fetch only from the test's local file repository.
function offline(command) {
  return (file, args, options) => {
    if (options?.shell) throw new Error('Unexpected shell in offline test');
    if (file === 'gh') return command(process.execPath, [join(HOME, 'gh.cjs'), ...args], options);
    if (file === 'git') return command(file, args, {
      ...options, env: { ...process.env, PATH: TEST_GIT_PATH, GIT_ALLOW_PROTOCOL: 'file' },
    });
    throw new Error('Unexpected command in offline test: ' + file);
  };
}
childProcess.spawnSync = offline(childProcess.spawnSync);
childProcess.execFileSync = offline(childProcess.execFileSync);
syncBuiltinESMExports();
globalThis.fetch = () => { throw new Error('Unexpected network request in offline test'); };
