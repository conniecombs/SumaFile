// Project the pilot's savings policy onto an independently verified
// distribution rehearsal. The distribution format is never installable.
import assert from 'node:assert/strict';
import { selectionCosts } from './updater-measurement-costs.mjs';

// Mirror PilotInventory.ChooseBundles. Metadata is read once even when a
// payload fails and a larger representation must also be requested.
export function planRequests(metadata, bodyBytes, hasDecoder) {
  const { full, whole, delta } = bodyBytes;
  const saves = (a, b) => (metadata + a) * 100 <= (metadata + b) * 95;
  const order = ['full'];
  if (whole === 0 || saves(whole, full)) order.unshift('whole');
  if (hasDecoder && saves(delta, bodyBytes[order[0]])) {
    // Keep a smaller direct repair available after a failed delta even
    // when the repair alone would not justify the initial request.
    if (order[0] === 'full' && whole < full) order.unshift('whole');
    order.unshift('delta');
  }
  return {
    order, estimatedBytes: metadata + bodyBytes[order[0]],
    maxRequestedBytes: order.reduce((total, kind) => total + bodyBytes[kind], metadata),
  };
}

export function setupSelectionCosts({ measurements, report, plans }) {
  const price = selectionCosts(measurements);
  // check-updater-reconstruction already checked the order of the seven
  // plans, the individual body lengths, digests and exact source trees.
  const lengths = plans.map(plan => new Map(plan.Entries.map(entry => [entry.Path, entry.Length])));
  function bytes(plan, paths) {
    let total = 0;
    for (const path of paths) {
      assert.ok(lengths[plan].has(path), 'Missing delivery entry: ' + path);
      total += lengths[plan].get(path);
    }
    return total;
  }
  return {
    fullCost: price.fullCost,
    direct(index, diff, { base, next }) {
      const costs = price.direct(index, diff);
      const needed = [...diff.added, ...diff.changed];
      const bodyBytes = {
        full: bytes(0, next.files.map(file => file.path)),
        whole: bytes(1 + index * 2, needed),
        delta: bytes(2 + index * 2, needed),
      };
      return {
        ...costs, bodyBytes,
        retainedAndStagedBytes: base.bytes + next.bytes,
        noBaseRequestBytes: report.metadata + bodyBytes.full,
        withDecoder: planRequests(report.metadata, bodyBytes, true),
        withoutDecoder: planRequests(report.metadata, bodyBytes, false),
      };
    },
  };
}
