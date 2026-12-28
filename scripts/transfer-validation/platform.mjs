import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { cpSync, mkdirSync, readFileSync, statSync } from 'node:fs';
import { join } from 'node:path';
import { checkoutPlugins } from '../lib/plugin-inputs.mjs';
import { root, windows } from './engine.mjs';
import { share } from './filesystem.mjs';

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

function checkClassicMenu(results) {
  // Only the intermediate width can switch presentations with font metrics.
  // Reject partial runs, including ones that never restored the full strip.
  const sizes = [['wide', 1280], ['medium', 680], ['narrow', 520], ['restored', 1280]];
  const menus = results.filter(row => row.scenario === 'classic-menu');
  assert.equal(menus.length, sizes.length, 'expected four classic-menu rows');
  for (const [i, [name, width]] of sizes.entries()) {
    const row = menus[i];
    const { collapsed, labeled, widths } = row;
    const label = 'classic-menu ' + name;
    assert(row.name === name && row.width === width, label + ' transition');
    assert(typeof collapsed === 'boolean' && typeof labeled === 'boolean', label + ' visibility');
    assert(!collapsed || !labeled, label + ' compact caption');
    if (width === 1280) assert(!collapsed && labeled, label + ' full headings and Commands caption');
    if (width === 520) assert(collapsed, label + ' compact heading');
    assert(Array.isArray(widths) && widths.length === (collapsed ? 1 : 8), label + ' heading count');
    assert(widths.every(w => Number.isFinite(w) && w > 0) && widths.reduce((a, b) => a + b, 0) < width,
      label + ' visible heading widths');
  }
}

function checkUiLayouts(results) {
  checkClassicMenu(results);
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
      expect('plugins', { pluginPinMenus: ['wide', 'compact'] });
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
    'quick-look', 'live-folder-changes', 'thumbnails', 'video-thumbnails',
    'pane-filter-search-controls', 'preview-collapse-expand-pin',
    'rename-before-after-preview', 'transfer-guide', 'duplicate-checker', 'duplicate-streams', 'duplicate-stop',
    'cleanup-recheck',
  ]) expect(key, { passed: true });
  expect('typing-and-columns', { renameCancellation: true, passed: true });
  expect('row-snapshots', { folderRefresh: true });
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
  expect('transfer-kept-files', {
    retryOffered: true, clearCompletedLeftIt: true, removed: true, driveCounts: '0 active · 0 paused · 0 queued',
  });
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

// The transfer filter includes two real legacy-frame refusal tests. Keep
// their feature-gated service out of both the ordinary host and release
// targets. Only this dotnet process should see the disposable executable.
function buildIpcService(c) {
  const messages = c.command('cargo', [
    'build', '--locked', '-p', 'simplefile-service', '--bin', 'simplefile-service',
    '--features', 'local-copy-pilot', '--target-dir', join(c.dir, 'ipc'),
    '--message-format=json-render-diagnostics',
  ]);
  const binary = messages.trim().split(/\r?\n/).map(line => JSON.parse(line))
    .find(row => row.target?.name === 'simplefile-service' && row.executable);
  assert(binary && statSync(binary.executable).isFile(), 'missing local copy IPC service');
  return binary.executable;
}

// Staged production tests have their own app, supervisor and complete
// evidence roster. Method names such as SavedTransfers... also match the
// IPC filter but cannot run against this private pilot service.
const productionSuite = 'SimpleFile.Tests.BackgroundEngineTests.';
const ipcNames = ['Transfer', 'NamedPipeJsonClientTests', 'FrameCodecTests', 'IpcTests', 'IpcExceptionTests'];
export const ipcTestFilter = '(' + ipcNames.map(s => 'FullyQualifiedName~' + s).join('|')
  + ')&FullyQualifiedName!~' + productionSuite;

export function checkIpcResults(trx) {
  const counts = trx.match(/<Counters [^>]+/)?.[0] ?? '';
  const count = key => Number(counts.match(new RegExp(' ' + key + '="(\\d+)"'))?.[1]);
  assert(count('total') > 0 && count('total') === count('passed'), 'incomplete or failed .NET transfer tests');
  const rows = trx.match(/<UnitTestResult\b[^>]+>/g) ?? [];
  assert(rows.length === count('passed') && rows.every(row => row.includes('outcome="Passed"')),
    'incomplete or failed .NET result rows');
  assert(!rows.some(row => row.includes(productionSuite)), 'staged production result in IPC evidence');
  for (const name of [
    'InterleavedTransfersDoNotConsumeEachOthersReplies',
    'LateDuplicateAndOutOfOrderUpdatesCannotInflateRetryTotals',
    'NamedPipeJsonClientTests',
    'FrameCodecTests',
  ])
    assert(rows.some(row => row.includes(name)), 'missing .NET tests ' + name);
  const refusals = rows.filter(row => row.includes('SharedPilotRejectsLegacyTransferFramesBeforeDispatch('));
  const methods = refusals.map(row => {
    const matches = row.match(/\b(?:copy|move)_with_progress\b/g) ?? [];
    assert.equal(matches.length, 1, 'ambiguous legacy frame method');
    return matches[0];
  });
  assert.deepEqual(methods.sort(), ['copy_with_progress', 'move_with_progress'], 'missing or duplicate legacy frame test');
  return { passed: count('passed') };
}

export function ipcEvidence(bytes) {
  return { ...checkIpcResults(bytes.toString('utf8')), trxSha256: createHash('sha256').update(bytes).digest('hex') };
}

export async function ipc(c) {
  await c.test('framing, named pipes, transfer events, disconnects, policy and retries', () => {
    const service = buildIpcService(c);
    c.track('ipc', service);
    c.command('dotnet', [
      'test',
      'src-winui/SimpleFile.Tests/SimpleFile.Tests.csproj',
      '-c',
      'Debug',
      '--nologo',
      '--filter',
      ipcTestFilter,
      '--results-directory',
      c.out,
      '--logger',
      'trx;LogFileName=transfers.trx',
    ], { SUMAFILE_COPY_TEST_SERVICE: service });
    return ipcEvidence(readFileSync(join(c.out, 'transfers.trx')));
  });
}
