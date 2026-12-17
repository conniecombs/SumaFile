import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import test from 'node:test';
import { auditArgs, ignoredAdvisories, lockedCrates, staleAdvisories } from '../lib/audit-policy.mjs';

const lock = readFileSync(resolve(import.meta.dirname, '../../Cargo.lock'), 'utf8');

test('every ignored advisory names a crate that is still in Cargo.lock, and why it is ignored', () => {
  // An ignore for a crate that left the lock file would let its advisory pass unseen if the crate came back.
  assert.deepEqual(staleAdvisories(ignoredAdvisories, lock), []);
  for (const advisory of ignoredAdvisories) {
    assert.match(advisory.id, /^RUSTSEC-\d{4}-\d{4}$/);
    assert.ok(advisory.reason.length > 20, `${advisory.id} says why it is ignored`);
  }
  assert.equal(new Set(ignoredAdvisories.map(advisory => advisory.id)).size, ignoredAdvisories.length);
});

test('an advisory whose crate left Cargo.lock is reported as stale', () => {
  const advisories = [{ id: 'RUSTSEC-2024-0436', crate: 'paste', reason: '' }, { id: 'RUSTSEC-2024-0420', crate: 'gtk-sys', reason: '' }];
  assert.deepEqual(staleAdvisories(advisories, lock), ['RUSTSEC-2024-0420 (gtk-sys)']);
  // The crate name is matched whole: "paste" does not stand for "pastel".
  assert.ok(lockedCrates('[[package]]\r\nname = "pastel"\r\nversion = "1.0.0"\r\n').has('pastel'));
  assert.ok(!lockedCrates('[[package]]\nname = "pastel"\nversion = "1.0.0"\n').has('paste'));
});

test('cargo audit is told to ignore exactly the listed advisories', () => {
  assert.deepEqual(auditArgs.slice(0, 3), ['audit', '--deny', 'warnings']);
  const ignored = auditArgs.slice(3).filter((_, index) => index % 2 === 1);
  assert.deepEqual(ignored, ignoredAdvisories.map(advisory => advisory.id));
  assert.ok(auditArgs.slice(3).every((arg, index) => index % 2 === 1 || arg === '--ignore'));
});
