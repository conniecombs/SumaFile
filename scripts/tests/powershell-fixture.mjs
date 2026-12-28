import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

// The repository's PowerShell scripts, run by PowerShell 7 (`pwsh`), which is what CI uses and what runs on
// Linux and macOS too. Without it these tests are skipped: Windows PowerShell 5.1 is another program.
export const root = fileURLToPath(new URL('../..', import.meta.url));
export const pwsh = (args, options = {}) => spawnSync('pwsh', ['-NoLogo', '-NoProfile', ...args], { cwd: root, encoding: 'utf8', ...options });
const version = pwsh(['-Command', '$PSVersionTable.PSVersion.Major']);
export const missing = version.error || version.status !== 0 || Number(version.stdout.trim()) < 7
  ? 'PowerShell 7 (pwsh) is not installed'
  : false;
