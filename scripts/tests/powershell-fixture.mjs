import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

// Keep the same PowerShell 7 host and flags on Windows, Linux and macOS.
export const root = fileURLToPath(new URL('../..', import.meta.url));
export const pwsh = (args, options = {}) => spawnSync('pwsh', ['-NoLogo', '-NoProfile', ...args], { cwd: root, encoding: 'utf8', ...options });
const version = pwsh(['-Command', '$PSVersionTable.PSVersion.Major']);
export const missing = version.error || version.status !== 0 || Number(version.stdout.trim()) < 7
  ? 'PowerShell 7 (pwsh) is not installed'
  : false;
