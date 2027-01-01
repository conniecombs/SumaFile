import assert from 'node:assert/strict';
import { existsSync } from 'node:fs';
import { join } from 'node:path';
import { randomUUID } from 'node:crypto';
import { windows } from './engine.mjs';
import { virtualFilesystems } from './options.mjs';

// Keep running the complete groups. A passing sibling cannot stand in for
// any of these filesystem checks, even if their names share a prefix.
const verifiedTransfer = 'progress::fidelity::on_the_test_drive::verified_copy_replace_and_move_keep_bytes_and_attributes';
const roundTrip = 'progress::fidelity::on_the_test_drive::verified_moves_round_trip_across_volumes';
const fatDownload = 'progress::fidelity::a_download_needs_consent_on_a_drive_without_streams_or_eas';
const volumeCases = [
  'journal::tests::renumbered_recovery::replacement_records_use_the_test_volumes_native_layout',
  'progress::crash::a_replace_without_a_record_leaves_no_backup_name_at_any_point',
  'interrupted::tests::an_unresolved_replacement_blocks_replay_of_the_crashed_move',
  'open_list::tests::the_first_line_names_the_task_and_is_on_disk_at_once',
  'progress::fidelity::on_the_test_drive::a_folder_with_a_stream_goes_whole_to_the_drive',
  'progress::fidelity::on_the_test_drive::encrypted_files_go_encrypted_or_fail_one_by_one',
  verifiedTransfer,
  roundTrip,
];
// Only FAT-family destinations must exercise the no-streams/no-EAs paths.
const fatCases = [
  ...volumeCases,
  'file_ops::metadata_preserve::tests::fat_metadata::an_ea_and_a_stream_copied_to_a_drive_without_streams_or_eas',
  fatDownload,
];
export const filesystemCases = {
  ntfs: [
    verifiedTransfer,
    'progress::fidelity::a_copied_or_moved_download_keeps_its_mark_and_its_other_streams',
    'progress::fidelity::a_new_copy_inherits_destination_permissions_and_a_rename_keeps_explicit_permissions',
    'progress::fidelity::links::a_copied_folder_keeps_its_junction_as_a_junction',
    'progress::fidelity::efs::an_encrypted_file_copied_into_a_plain_folder_is_encrypted_there',
  ],
  fat32: fatCases,
  exfat: fatCases,
  refs: volumeCases,
};
export const crashCoverageCases = [
  'operation_helpers_need_an_actual_boundary_in_the_mutating_function',
  'every_change_to_the_file_system_has_a_crash_point_before_it',
  'discovery_catches_a_new_nested_write_without_a_marker',
  'the_check_sees_a_call_without_a_crash_point_and_one_with',
  'every_file_that_has_crash_points_is_scanned',
];
const exactCases = new Set([...Object.values(filesystemCases).flat(), ...crashCoverageCases]);

export function rustResults(text, filters = []) {
  const runs = [...text.matchAll(/test result: ok\. (\d+) passed; (\d+) failed; (\d+) ignored/g)];
  const sum = i => runs.reduce((total, r) => total + Number(r[i]), 0);
  assert(sum(1) > 0 && sum(2) === 0 && !/test result: FAILED/.test(text), 'missing or failed Rust tests');
  const names = [...text.matchAll(/^test (.+) \.\.\. ok\s*$/gm)].map(m => m[1]);
  checkRustFilters(names, filters);
  if (filters.some(filter => exactCases.has(filter)))
    assert.equal(names.length, sum(1), 'filesystem test names and Rust pass counts disagree');
  return { passed: sum(1), ignored: sum(3), ...(filters.length ? { names } : {}) };
}

export function checkRustFilters(names, filters) {
  for (const filter of filters)
    assert(
      exactCases.has(filter) ? names.includes(filter) : names.some(n => n.includes(filter)),
      'no passing Rust test matched ' + filter,
    );
}

export function share(c) {
  return c.test('Windows loopback SMB and server-side copy', () => {
    assert(windows, 'SMB validation requires Windows');
    const name = 'sf-' + randomUUID();
    const log = c.powershell('../test-on-smb-share.ps1', ['-Name', name], { TMP: c.dir, TEMP: c.dir });
    assert(!existsSync(join(c.dir, name)), 'test share was not cleaned up');
    assert.doesNotMatch(log, /share could not be taken away/i);
    assert.match(log, /on_a_real_share|a_real_server/);
    return rustResults(log);
  });
}

// Enumerate the assigned letters without opening other volumes or network mappings.
function assignedDrives(c) {
  return c.command('pwsh', ['-NoProfile', '-Command', '[Environment]::GetLogicalDrives()'])
    .trim().toUpperCase().split(/\r?\n/);
}

// Accept only one completion record, after the script's ownership and cleanup checks.
function completion(log) {
  const lines = log.trimEnd().split(/\r?\n/);
  const markers = lines.filter(line => /^SUMAFILE_(?:FILESYSTEM|PHYSICAL)_VERIFIED /u.test(line));
  assert.equal(markers.length, 1, 'expected completion exactly once');
  assert.equal(lines.at(-1), markers[0], 'expected completion after cleanup');
  return markers[0];
}

export function virtualDiskResults(log, fs, devDrive = false) {
  assert(virtualFilesystems.includes(fs), 'unknown virtual filesystem');
  assert(!devDrive || fs === 'refs', 'Dev Drive requires ReFS');
  assert.doesNotMatch(log, /test disk could not be detached/i);
  const mode = devDrive ? 'refs-dev-drive' : fs;
  assert.equal(completion(log), 'SUMAFILE_FILESYSTEM_VERIFIED ' + mode, 'expected completion for ' + mode);
  return { filesystem: fs, devDrive, ...rustResults(log, filesystemCases[fs]) };
}

export function physicalMediaResults(log, fs, { letter, ordinaryRefs }) {
  const prefix = 'SUMAFILE_PHYSICAL_VERIFIED ';
  const marker = completion(log);
  assert(marker.startsWith(prefix), 'missing physical media evidence');
  const disk = JSON.parse(marker.slice(prefix.length));
  assert.equal(disk.Letter, letter);
  assert.equal(disk.FileSystem, fs);
  assert.equal(disk.OrdinaryRefs, ordinaryRefs);
  assert(Number.isSafeInteger(disk.DiskNumber) && disk.DiskNumber >= 0);
  assert(Number.isSafeInteger(disk.PartitionNumber) && disk.PartitionNumber > 0);
  if (ordinaryRefs) {
    assert.equal(fs, 'refs');
    assert.equal(disk.DriveType, 'Fixed');
    assert(['SATA', 'ATA', 'SAS', 'NVMe', 'USB'].includes(disk.BusType));
  } else {
    assert(['Removable', 'Fixed'].includes(disk.DriveType));
    assert(['USB', 'SD', 'MMC'].includes(disk.BusType));
  }
  // The primary NTFS suite exercises TEMP. A physical NTFS target runs
  // the cross-volume and recovery filters used on external volumes.
  assert(Object.hasOwn(filesystemCases, fs), 'unknown physical filesystem');
  const cases = fs === 'ntfs' ? volumeCases : filesystemCases[fs];
  return { filesystem: fs, disk, ...rustResults(log, cases) };
}

export async function filesystem(c) {
  assert(windows, 'filesystem validation requires Windows');
  const selected = c.options.filesystem;
  const physical = c.options.physical;
  const suiteEnv = {
    SUMAFILE_CRASH_SWEEPS: String(c.options.sweeps),
    SUMAFILE_SMB_SHARE: undefined,
    SIMPLEFILE_APP_DATA_DIR: c.dir,
    SIMPLEFILE_METADATA_DB: join(c.dir, 'backend.db'),
  };
  if (physical) {
    return c.test(selected + ' physical media recovery and fidelity', () => {
      const args = ['-FileSystem', selected, '-Letter', physical.letter];
      if (physical.ordinaryRefs) args.push('-OrdinaryRefs');
      const log = c.powershell('../test-on-physical-media.ps1', args, suiteEnv);
      return physicalMediaResults(log, selected, physical);
    });
  }
  if (selected === 'smb') return share(c);
  if (selected === 'ntfs' || selected === 'all') {
    await c.test('confirm NTFS test volume', () => {
      const fs = c
        .command('pwsh', [
          '-NoProfile',
          '-Command',
          '[IO.DriveInfo]::new([IO.Path]::GetPathRoot([IO.Path]::GetTempPath())).DriveFormat',
        ])
        .trim();
      assert.equal(fs, 'NTFS');
      return { filesystem: fs };
    });
    await c.service(
      'NTFS fidelity, junctions, permissions, EFS and streams',
      ['progress::fidelity::', ...filesystemCases.ntfs],
      { SUMAFILE_EFS: 'required' },
      [roundTrip, fatDownload, 'progress::fidelity::links::on_a_real_share_a_junction_fails_its_item_and_the_rest_is_copied'],
    );
  }
  for (const fs of virtualFilesystems)
    if (selected === 'all' || selected === fs) {
      await c.test(fs + ' VHD recovery and fidelity', () => {
        const occupied = assignedDrives(c);
        const letter = [...'TSRQPONMLKJIHGFED'].find(l => !occupied.includes(l + ':\\'));
        assert(letter, 'no unused drive letter for the validation VHD');
        const args = ['-FileSystem', fs, '-Letter', letter];
        const devDrive = fs === 'refs' && c.options['refs-dev-drive'] === true;
        if (devDrive) args.push('-DevDrive');
        const log = c.powershell('../test-on-filesystem.ps1', args, suiteEnv);
        assert(!assignedDrives(c).includes(letter + ':\\'), 'test volume is still attached');
        return virtualDiskResults(log, fs, devDrive);
      });
    }
}
