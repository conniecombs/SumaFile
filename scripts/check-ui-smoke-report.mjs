import { parseArgs } from 'node:util';
import { checkUiReport } from './transfer-validation/platform.mjs';

const { values } = parseArgs({
  options: {
    report: { type: 'string' },
    started: { type: 'string' },
    mode: { type: 'string' },
    counts: { type: 'string' },
    baseline: { type: 'boolean' },
    pointer: { type: 'boolean' },
  },
});

checkUiReport(values.report, Number(values.started), values.mode, {
  counts: values.counts.split(',').map(Number),
  baseline: values.baseline,
  pointer: values.pointer,
  extended: process.env.SUMAFILE_VALIDATE_OPTIONS === '1',
});
