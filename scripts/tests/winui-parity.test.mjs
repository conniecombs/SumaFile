import assert from 'node:assert/strict';
import test from 'node:test';
import { parityRows } from '../lib/winui-parity.mjs';

const legend = '| Status | Meaning |\n| --- | --- |\n' + ['PASS', 'MANUAL', 'OPEN', 'WAIVED'].map(name => `| \`${name}\` | Meaning |`).join('\n');
const features = '\n\n| ID | Feature | WinUI verification | Automated | Manual | Status |\n| --- | --- | --- | --- | --- | --- |\n';
const row = '| `open` `open-all` | Open files | Menu | `close` | Try it | `PASS` |';

test('only the id column establishes coverage, including rows with multiple ids', () => {
  const rows = parityRows([legend + features + row, '', '| Command | Purpose |', '| `close` | Example |'].join('\r\n'));
  assert.deepEqual([...rows], [['open', 'PASS'], ['open-all', 'PASS']]);
  assert.equal(rows.has('close'), false);
});

test('a required open item, ambiguous id or unknown status blocks the gate', () => {
  const check = changed => () => parityRows(legend + features + changed);
  assert.throws(check(row.replace('PASS', 'OPEN')), /Unresolved/);
  assert.throws(check('  ' + row.replace('PASS', 'OPEN')), /Unresolved/);
  assert.throws(check('\n' + row.replace('PASS', 'OPEN')), /outside the coverage table/);
  assert.throws(check(row.replace('PASS', 'PENDING')), /Unknown status/);
  assert.throws(check(row + '\n' + row), /Duplicate feature id/);
  assert.throws(check(row.replace(' | Menu', '')), /Malformed/);
  assert.throws(() => parityRows(legend), /Missing feature rows/);
  assert.throws(() => parityRows(features + row), /Missing status/);
});
