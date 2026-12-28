import assert from 'node:assert/strict';
import { createReportDirectory, hashFile } from '../lib/qualification-source.mjs';

export const serviceModules = [
  'integrity', 'operations', 'regressions', 'faults', 'concurrency',
  'randomized', 'policy', 'resources', 'endurance',
];

// External volume fixtures run their own build. The in-process NTFS checks
// use the same service test binary as the integrity and stress modules.
export function driverRoles({ modules, filesystem, physical }) {
  const has = id => modules.includes(id);
  const ntfs = has('filesystem') && !physical && ['ntfs', 'all'].includes(filesystem);
  const roles = [];
  if (serviceModules.some(has) || has('crash') || has('network') || ntfs) roles.push('service');
  if (has('benchmark')) roles.push('candidate');
  if (has('performance-regression')) roles.push('baseline');
  if (has('ipc')) roles.push('ipc');
  return roles;
}

const digest = value => typeof value === 'string' && /^[a-f0-9]{64}$/.test(value);

export function validSource(source, head) {
  return source?.head === head && typeof head === 'string' && /^[a-f0-9]{40}$/.test(head)
    && Number.isSafeInteger(source.files) && source.files > 0 && digest(source.sha256);
}

export function validDrivers({ options, drivers, provider, workingTree }) {
  const roles = driverRoles(options);
  return drivers && typeof drivers === 'object' && !Array.isArray(drivers)
    && Object.keys(drivers).length === roles.length
    && roles.every(role => digest(drivers[role]?.sha256)
      && (drivers[role].origin === 'cargo'
        || (role === 'service' && provider === 'local' && drivers[role].origin === 'provided')))
    && (!workingTree || drivers.candidate?.sha256 === workingTree.binarySha256);
}

// Keep private paths out of the persisted report. A user-supplied libtest
// executable is identifiable even if it lives outside the measured checkout.
export function startInputs(root, out) {
  const readSource = createReportDirectory(root, out);
  const source = readSource();
  const paths = new Map();
  const drivers = {};
  return {
    source, drivers,
    track(role, path, origin = 'cargo') {
      assert(!paths.has(role), 'duplicate driver ' + role);
      drivers[role] = { origin, sha256: hashFile(path) };
      paths.set(role, path);
    },
    verify() {
      assert.deepEqual(readSource(), source, 'Checkout changed during transfer validation');
      for (const [role, path] of paths)
        assert.equal(hashFile(path), drivers[role].sha256, role + ' driver changed during transfer validation');
    },
  };
}
