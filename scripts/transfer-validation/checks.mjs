// Register each suite once. The candidate verifier enumerates the same
// callbacks with a recorder that never runs a test or a shell command.
import { integrity, operations, regressions } from './integrity.mjs';
import { faults, concurrency, crash, randomized } from './stress.mjs';
import { policy } from './policy.mjs';
import { benchmark, performanceRegression, resources, endurance } from './performance.mjs';
import { network, ui, ipc } from './platform.mjs';
import { filesystem } from './filesystem.mjs';

export const checks = {
  integrity,
  operations,
  regressions,
  faults,
  concurrency,
  randomized,
  policy,
  resources,
  crash,
  filesystem,
  network,
  ipc,
  ui,
  benchmark,
  'performance-regression': performanceRegression,
  endurance,
};
