import assert from 'node:assert/strict';
import { cpSync, existsSync, mkdirSync, readFileSync, statSync } from 'node:fs';
import { join } from 'node:path';
import { randomUUID } from 'node:crypto';
import { checkoutPlugins } from '../lib/plugin-inputs.mjs';
import { root, windows } from './engine.mjs';
import { virtualFilesystems } from './options.mjs';

// Keep running the complete groups. A passing sibling cannot stand in for
// any of these filesystem checks, even if their names share a prefix.
const verifiedTransfer = 'progress::fidelity::on_the_test_drive::verified_copy_replace_and_move_keep_bytes_and_attributes';
const fatDownload = 'progress::fidelity::a_download_needs_consent_on_a_drive_without_streams_or_eas';
const virtualCases = [
  'journal::tests::renumbered_recovery::replacement_records_use_the_test_volumes_native_layout',
  'progress::crash::a_replace_without_a_record_leaves_no_backup_name_at_any_point',
  'interrupted::tests::an_unresolved_replacement_blocks_replay_of_the_crashed_move',
  'open_list::tests::the_first_line_names_the_task_and_is_on_disk_at_once',
  'progress::fidelity::on_the_test_drive::a_folder_with_a_stream_goes_whole_to_the_drive',
  'progress::fidelity::on_the_test_drive::encrypted_files_go_encrypted_or_fail_one_by_one',
  verifiedTransfer,
];
// Only FAT-family destinations must exercise the no-streams/no-EAs paths.
const fatCases = [
  ...virtualCases,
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
  refs: virtualCases,
};
const exactCases = new Set(Object.values(filesystemCases).flat());

// Hardware runners can substitute a measurement adapter without controlling
// expected hashes, cleanup, trial order or regression thresholds.
export function measureWindows(c, { side, source, destination, existing, db }) {
  assert(windows, 'paired measurements require Windows');
  const env = {
    SUMAFILE_PAIR_SOURCE: source,
    SUMAFILE_PAIR_DESTINATION: destination,
    SUMAFILE_PAIR_WRITER: 'SumaFile',
    SUMAFILE_PAIR_OPERATION: 'copy',
    SUMAFILE_PAIR_FLUSH: 'off',
    SIMPLEFILE_METADATA_DB: db,
    SIMPLEFILE_APP_DATA_DIR: c.dir,
    SUMAFILE_PAIR_SEED: existing,
    SUMAFILE_PAIR_BUFFER_KIB: undefined,
    SUMAFILE_PAIR_CONCURRENCY: undefined,
  };
  return JSON.parse(c.powershell('measure.ps1', ['-Program', c[side]], env));
}

export function rustResults(text, filters = []) {
  const runs = [...text.matchAll(/test result: ok\. (\d+) passed; (\d+) failed; (\d+) ignored/g)];
  const sum = i => runs.reduce((total, r) => total + Number(r[i]), 0);
  assert(sum(1) > 0 && sum(2) === 0 && !/test result: FAILED/.test(text), 'missing or failed Rust tests');
  const names = [...text.matchAll(/^test (.+) \.\.\. ok\s*$/gm)].map(m => m[1]);
  for (const filter of filters)
    assert(
      exactCases.has(filter) ? names.includes(filter) : names.some(n => n.includes(filter)),
      'no passing Rust test matched ' + filter,
    );
  if (filters.some(filter => exactCases.has(filter)))
    assert.equal(names.length, sum(1), 'filesystem test names and Rust pass counts disagree');
  return { passed: sum(1), ignored: sum(3), ...(filters.length ? { names } : {}) };
}

function share(c) {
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

export function virtualDiskResults(log, fs) {
  assert(virtualFilesystems.includes(fs), 'unknown virtual filesystem');
  assert.doesNotMatch(log, /test disk could not be detached/i);
  // The script prints this only after verifying the mounted filesystem, running
  // the tests and detaching the owned disk. FAT32 and exFAT share test names.
  const lines = log.trimEnd().split(/\r?\n/);
  const markers = lines.filter(line => line.startsWith('SUMAFILE_FILESYSTEM_VERIFIED '));
  assert.deepEqual(markers, ['SUMAFILE_FILESYSTEM_VERIFIED ' + fs], 'expected completion for ' + fs);
  assert.equal(lines.at(-1), markers[0], 'expected completion after cleanup');
  return { filesystem: fs, ...rustResults(log, filesystemCases[fs]) };
}

export async function filesystem(c) {
  assert(windows, 'filesystem validation requires Windows');
  const selected = c.options.filesystem;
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
      [fatDownload, 'progress::fidelity::links::on_a_real_share_a_junction_fails_its_item_and_the_rest_is_copied'],
    );
  }
  for (const fs of virtualFilesystems)
    if (selected === 'all' || selected === fs) {
      await c.test(fs + ' VHD recovery and fidelity', () => {
        const occupied = assignedDrives(c);
        const letter = [...'TSRQPONMLKJIHGFED'].find(l => !occupied.includes(l + ':\\'));
        assert(letter, 'no unused drive letter for the validation VHD');
        const args = ['-FileSystem', fs, '-Letter', letter];
        if (fs === 'refs' && c.options['refs-dev-drive']) args.push('-DevDrive');
        const log = c.powershell('../test-on-filesystem.ps1', args, {
          SUMAFILE_CRASH_SWEEPS: String(c.options.sweeps),
          SUMAFILE_SMB_SHARE: undefined,
          SIMPLEFILE_APP_DATA_DIR: c.dir,
          SIMPLEFILE_METADATA_DB: join(c.dir, 'backend.db'),
        });
        assert(!assignedDrives(c).includes(letter + ':\\'), 'test volume is still attached');
        return virtualDiskResults(log, fs);
      });
    }
}

export async function network(c) {
  await c.service('offload short replies, limits, refusal and fallback', ['progress::on_server::']);
  const plugins = checkoutPlugins();
  await c.cargo('loopback FTP and SFTP, interruptions and provider contracts', [
    '--manifest-path',
    join(plugins, 'Cargo.toml'),
    '--target-dir',
    join(plugins, 'target'),
    '-p',
    'sumafile-remote-backend',
    '--lib',
    '--test',
    'ftp_validation',
    '--test',
    'transfers',
    '--test',
    'sftp_test_server',
  ]);
  if (!(c.options.filesystem === 'smb' && c.options.modules.includes('filesystem'))) await share(c);
}

const settingsPages = ['Transfers', 'Behavior', 'Appearance', 'Backup', 'Diagnostics'];
export const settingsScreenshots = [...settingsPages, 'transfers-advanced', 'no-matches']
  .map(page => `settings-${page.toLowerCase()}-polish.png`);

export function checkSettingsPages(result) {
  assert.equal(result.searchRecovery, true, 'settings-pages searchRecovery');
  assert.equal(result.actionsWrapped, true, 'settings-pages actionsWrapped');
  assert(Array.isArray(result.pages), 'expected Settings pages');
  for (const page of settingsPages) assert(result.pages?.includes(page), 'missing Settings page ' + page);
  const { settingsFile, numberedNames } = result;
  assert(settingsFile?.exportedLength > 0 && settingsFile.applied > 0 && settingsFile.undone === true,
    'Settings export, import and Undo must complete');
  assert.equal(numberedNames?.serviceSorted, true, 'expected a service-backed listing');
  const { byValue, byCharacter } = numberedNames;
  assert(Array.isArray(byValue) && Array.isArray(byCharacter), 'missing file orderings');
  assert.deepEqual([...byValue].sort(), [...byCharacter].sort(), 'sorting changed the file list');
  assert.notDeepEqual(byValue, byCharacter, 'numeric sorting had no effect');
  const numeric = new Intl.Collator('en', { numeric: true });
  assert.deepEqual(byValue, [...byCharacter].sort(numeric.compare), 'unexpected numeric sorting order');
}

function checkUiFolders(results, counts) {
  assert(counts.length && counts.every(n => Number.isInteger(n) && n >= 1000 && n <= 100000), 'invalid folder sizes');
  // Repeated sizes share one fixture directory. The driver lists every
  // directory in numeric order, then copies from the smallest.
  const sizes = [...new Set(counts)].sort((a, b) => a - b);
  for (const key of ['large-folder', 'navigate-during-loading']) {
    const entries = results.filter(x => x.scenario === key).map(x => x.entries);
    assert.deepEqual(entries.sort((a, b) => a - b), sizes, key + ' folder sizes');
  }
  // The unfiltered listing uses ListingWindow.Threshold, including in
  // baseline runs. Each paged fixture exercises both List and Details.
  const paged = results.filter(x => x.scenario === 'paged-list-and-details');
  assert.deepEqual(paged.map(x => x.total).sort((a, b) => a - b), sizes.filter(n => n >= 16_384),
    'paged-list-and-details folder sizes');
  for (const { total, resident } of paged)
    assert(Number.isInteger(resident) && resident >= 0 && resident <= 2048, 'paged-list-and-details resident rows for ' + total);
  return sizes[0];
}

function checkUiLayouts(results) {
  // -MaxWindowWidth can cap all three sizes at the same appliedWidth. The
  // driver keeps the requested width and repeats List after Details.
  const views = ['list', 'tiles', 'details', 'list'];
  const dual = results.filter(row => row.scenario === 'dual-pane-layout');
  let index = 0;
  for (const width of [1000, 1280, 1920]) {
    for (const view of views) {
      const row = dual[index++];
      assert(row?.width === width && row.requestedView === view && row.passed === true,
        `missing or out-of-order dual-pane-layout row ${index} (width ${width}, ${view})`);
    }
  }
  assert.equal(dual.length, index, 'unexpected extra dual-pane-layout row');
  const single = results.filter(row => row.scenario === 'single-pane-layout');
  for (const [i, view] of views.entries()) {
    assert(single[i]?.requestedView === view && single[i].passed === true,
      `missing or out-of-order single-pane-layout row ${i + 1} (${view})`);
  }
  assert.equal(single.length, views.length, 'unexpected extra single-pane-layout row');
}

// The transfer runner always asks for one 10k fixture and the extra policy
// checks. The normal smoke passes its own folder sizes and switches.
export function checkUi(report, mode, { counts = [10000], extended = true, baseline = false, pointer = false } = {}) {
  assert.equal(report.passed, true);
  assert(report.failure == null && Array.isArray(report.results), 'invalid WinUI report');
  assert(['with', 'none', 'plain'].includes(mode), 'unknown plugin mode');
  for (const result of report.results) {
    // The driver always appends dialog statistics, even when -Baseline
    // stops before the dialog scenarios and cannot meet their minimums.
    if (baseline && result.scenario === 'dialog-visibility') {
      assert.deepEqual(result.findings, [], 'dialog-visibility findings');
      assert.equal(result.failedLooks, 0, 'dialog-visibility failedLooks');
      continue;
    }
    assert.notEqual(result.passed, false, 'failed UI scenario ' + result.scenario);
  }
  const row = key => {
    const value = report.results.find(x => x.scenario === key);
    assert(value, 'missing UI scenario ' + key);
    return value;
  };
  const expect = (key, props) => {
    const value = row(key);
    for (const [name, v] of Object.entries(props)) assert.deepEqual(value[name], v, key + ' ' + name);
    return value;
  };
  const controls = extended && !baseline
    ? expect('transfer-policy-controls', { fields: 25, optionHelp: true, passed: true })
    : undefined;
  // Plain runs do not request plugin scenarios. -NoPlugins tests an empty
  // discovery root, independently of the separate safe-start flag.
  const pluginRows = ['plugins', 'remote', 'sevenzip', 'git'];
  if (mode === 'plain') {
    assert(!report.results.some(x => pluginRows.includes(x.scenario)), 'unexpected plugins mode for plain smoke');
  } else {
    for (const key of pluginRows) expect(key, { mode, passed: true });
    if (mode === 'with') {
      for (const key of ['sevenzip-backend-loss', 'remote-backend-loss']) expect(key, { passed: true });
      if (!baseline) {
        expect('service-reconnect', { passed: true });
        expect('settings-reconnect', { passed: true });
      }
    }
  }
  const copySize = checkUiFolders(report.results, counts);
  if (baseline) return { mode, heartbeat: report.uiHeartbeat };

  checkUiLayouts(report.results);
  for (const key of [
    'interrupted-transfer', 'unpack-folders', 'transfer-preflight', 'comparison-report', 'compare-to-pane', 'links',
    'typing-and-columns', 'quick-look', 'live-folder-changes', 'thumbnails', 'video-thumbnails',
    'pane-filter-search-controls', 'preview-collapse-expand-pin',
    'rename-before-after-preview', 'transfer-guide', 'duplicate-checker', 'duplicate-streams', 'duplicate-stop',
    'cleanup-recheck',
  ]) expect(key, { passed: true });
  if (pointer)
    for (const key of ['marquee-scroll', 'pane-pointer-gestures']) expect(key, { passed: true });
  expect('preview-exact-name', { hiddenReads: 0, names: 2 });
  expect('watch-partial-download', { published: 1, selectionPreserved: true });
  checkSettingsPages(row('settings-pages'));
  const bulk = expect('adaptive-bulk-copy', { files: copySize, contentsMatch: true });
  expect('adaptive-transfer-ui', {
    hashesMatch: true,
    optionsPersisted: true,
    liveOverride: true,
    activeRowsRendered: true,
    completedRowsRemoved: true,
    groupedByFolder: true,
    longTextShortened: true,
  });
  expect('transfer-pause', { resumed: true, contentsMatch: true });
  expect('transfer-drive-wait', { waitingRendered: true, resumedRendered: true, passed: true });
  expect('storage-pressure-recovery', { waitingRendered: true, originalProtected: true });
  expect('transfer-cancellation', { status: 'Cancelled' });
  expect('transfer-kept-files', { retryOffered: true, clearCompletedLeftIt: true });
  expect('dialog-visibility', { failedLooks: 0, findings: [], passed: true });
  expect('conflict-comparison-dialog', { rules: true, choicesInViewInAShortWindow: true, passed: true });
  assert(report.uiHeartbeat?.samples > 0 && Number.isFinite(report.uiHeartbeat.p95GapMs));
  return { mode, heartbeat: report.uiHeartbeat, bulk, controls };
}

export function checkUiReport(path, started, mode, options) {
  const file = statSync(path);
  assert(Number.isSafeInteger(started) && started > 0 && file.isFile() && file.mtimeMs >= started, 'missing or stale WinUI report');
  return checkUi(JSON.parse(readFileSync(path, 'utf8').replace(/^\uFEFF/, '')), mode, options);
}

export async function ui(c) {
  assert(windows, 'WinUI requires a Windows desktop');
  for (const mode of ['with', 'none'])
    await c.test('WinUI ' + (mode === 'none' ? 'without' : 'with') + ' plugins', () => {
      const args =
        mode === 'none'
          ? ['-SkipBuild', '-NoPlugins']
          : ['-PluginsDir', 'target\\fixture-plugins\\com.sumafile.hello'];
      const start = Date.now();
      c.command(
        'powershell.exe',
        [
          '-NoProfile',
          '-ExecutionPolicy',
          'Bypass',
          '-File',
          'scripts/smoke-winui-ui.ps1',
          '-Counts',
          '10000',
          '-TimeoutSeconds',
          '1200',
          ...args,
        ],
        { SUMAFILE_VALIDATE_OPTIONS: '1' },
      );
      const src = join(root, 'test-results/ui-smoke'),
        dest = join(c.out, 'ui-' + mode);
      const path = join(src, 'last-passed-report.json');
      const result = checkUiReport(path, start, mode);
      mkdirSync(dest);
      cpSync(path, join(dest, 'report.json'));
      cpSync(join(src, 'last-passed'), join(dest, 'screenshots'), { recursive: true });
      for (const name of settingsScreenshots) {
        const capture = statSync(join(src, 'last-passed', name));
        assert(capture.isFile() && capture.size > 0 && capture.mtimeMs >= start - 2000, 'missing or stale ' + name);
      }
      if (result.heartbeat.p95GapMs > 120 || result.heartbeat.maxGapMs > 1000)
        c.warn('WinUI heartbeat gap, see ui-' + mode);
      return result;
    });
}

export async function ipc(c) {
  await c.test('framing, named pipes, transfer events, disconnects, policy and retries', () => {
    const filter = ['Transfer', 'NamedPipeJsonClientTests', 'FrameCodecTests', 'IpcTests', 'IpcExceptionTests']
      .map(s => 'FullyQualifiedName~' + s)
      .join('|');
    c.command('dotnet', [
      'test',
      'src-winui/SimpleFile.Tests/SimpleFile.Tests.csproj',
      '-c',
      'Debug',
      '--nologo',
      '--filter',
      filter,
      '--results-directory',
      c.out,
      '--logger',
      'trx;LogFileName=transfers.trx',
    ]);
    const trx = readFileSync(join(c.out, 'transfers.trx'), 'utf8');
    const counts = trx.match(/<Counters [^>]+/)?.[0] ?? '';
    const count = key => Number(counts.match(new RegExp(' ' + key + '="(\\d+)"'))?.[1]);
    assert(count('total') > 0 && count('total') === count('passed'), 'incomplete or failed .NET transfer tests');
    for (const name of [
      'InterleavedTransfersDoNotConsumeEachOthersReplies',
      'LateDuplicateAndOutOfOrderUpdatesCannotInflateRetryTotals',
      'NamedPipeJsonClientTests',
      'FrameCodecTests',
    ])
      assert(trx.includes(name), 'missing .NET tests ' + name);
    return { passed: count('passed') };
  });
}
