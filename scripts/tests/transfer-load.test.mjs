import assert from 'node:assert/strict';
import { test } from 'node:test';
import { summarizeTransferLoad } from '../summarize-transfer-load.mjs';
import { transferFixture as fixture } from './transfer-fixture.mjs';

test('production load pairs by round and separates publication from queue work', () => {
  const input = fixture();
  input.rows.reverse();
  const result = summarizeTransferLoad(input);
  assert.equal(result.releaseQualified, false);
  assert.equal(result.workloads.length, 2);
  const large = result.workloads[1];
  assert.equal(large.routes.background.medianPublishMiBps, 1600);
  assert.equal(large.routes.background.medianTotalMs, 51);
  assert.equal(large.routes.stalled.minUnreadBytes, 8192);
  assert.equal(large.backgroundVsOrdinary.publication.warn, false);
  assert.equal(large.verifiedVsOrdinary.publication.warn, false);
  assert.equal(large.backgroundVsVerified.publication.warn, false);
  assert.equal(large.stalledVsBackground.publication.medianLossPercent, 50);
  assert.equal(large.stalledVsBackground.publication.severe, true);
  assert.ok(large.stalledVsBackground.total.medianLossPercent < 50);
});

test('production load refuses missing pairs, repeated identities and changed content', () => {
  for (const damage of [
    data => data.rows.pop(),
    data => { data.rows[0].Round = 2; },
    data => { data.rows[0].Operation = data.rows[1].Operation; },
    data => { data.rows[0].Sha256 = 'E'.repeat(64); },
    data => { data.service = data.engine; },
    data => { data.engine = ''; },
    data => { data.rows[0].Route = 'stalled'; },
    data => { data.rows.find(r => r.Route === 'verified').VerifyContents = false; },
    data => { data.rows.find(r => r.Route === 'verified').FlushOnClose = false; },
  ]) {
    const data = fixture();
    damage(data);
    assert.throws(() => summarizeTransferLoad(data));
  }
});

test('production load requires real unread replies and measured resource samples', () => {
  for (const change of [
    { UnreadBytes: 0 }, { PublishMs: 0 }, { PrepareMs: Infinity }, { WorkerCpuMs: -1 },
    { HandlesBefore: 0 }, { WorkingSetBytes: 1.25 }, { Bytes: 1024 }, { FinishMs: null },
  ]) {
    const data = fixture();
    Object.assign(data.rows.find(row => row.Route === 'stalled'), change);
    assert.throws(() => summarizeTransferLoad(data));
  }
});
