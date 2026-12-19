import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';

// A Windows checkout can use CRLF. Generate LF with one final newline and
// report every stale output in check mode without creating any files.
export function writeOrCheck({ repoRoot, check, command }, outputs) {
  for (const [relativePath, content] of Object.entries(outputs)) {
    const file = join(repoRoot, relativePath);
    const normalized = content.replaceAll('\r\n', '\n').trimEnd() + '\n';
    if (check) {
      const current = existsSync(file) ? readFileSync(file, 'utf8').replaceAll('\r\n', '\n') : '';
      if (current !== normalized) {
        console.error(`${relativePath} is out of date. Run npm run ${command}.`);
        process.exitCode = 1;
      }
    } else {
      mkdirSync(dirname(file), { recursive: true });
      writeFileSync(file, normalized);
    }
  }
}
