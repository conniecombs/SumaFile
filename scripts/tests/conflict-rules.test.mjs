import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';

// Rust exercises parsing and the final destination guard, and the WinUI
// smoke runs a real conditional copy. Keep the public spelling stable.
test('the IPC schema exposes both conditional conflict choices', () => {
  const types = JSON.parse(readFileSync(new URL('../../ipc/schema/v1/types.json', import.meta.url), 'utf8'));
  for (const name of ['replace-older', 'replace-different']) {
    assert.ok(types.enums.ConflictAction.includes(name), name);
  }
});
