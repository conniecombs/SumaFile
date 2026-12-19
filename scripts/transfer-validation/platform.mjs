import assert from 'node:assert/strict';
import { cpSync, existsSync, mkdirSync, readFileSync, statSync } from 'node:fs';
import { join } from 'node:path';
import { randomUUID } from 'node:crypto';
import { root, windows } from './engine.mjs';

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
      names.some(n => n.includes(filter)),
      'no passing Rust test matched ' + filter,
    );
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
    await c.service('NTFS fidelity, junctions, permissions, EFS and streams', ['progress::fidelity::'], {
      SUMAFILE_EFS: 'required',
    });
  }
  for (const fs of ['fat32', 'exfat'])
    if (selected === 'all' || selected === fs) {
      await c.test(fs + ' VHD recovery and fidelity', () => {
        const letter = [...'TSRQPONMLKJIHGFED'].find(l => !existsSync(l + ':\\'));
        assert(letter, 'no unused drive letter for the validation VHD');
        const log = c.powershell('../test-on-filesystem.ps1', ['-FileSystem', fs, '-Letter', letter], {
          SUMAFILE_CRASH_SWEEPS: String(c.options.sweeps),
          TMP: c.dir,
          TEMP: c.dir,
        });
        assert(!existsSync(letter + ':\\'), 'test volume is still attached');
        assert.doesNotMatch(log, /test disk could not be detached/i);
        assert.match(log, /on_the_test_drive::/);
        assert.match(log, /drive_without_streams_or_eas/);
        return rustResults(log);
      });
    }
}

export async function network(c) {
  await c.service('offload short replies, limits, refusal and fallback', ['progress::on_server::']);
  await c.cargo('loopback FTP and SFTP, interruptions and provider contracts', [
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

export function checkUi(report, mode) {
  assert.equal(report.passed, true);
  const row = key => {
    const value = report.results.find(x => x.scenario === key);
    assert(value, 'missing UI scenario ' + key);
    assert.notEqual(value.passed, false, key);
    return value;
  };
  const expect = (key, props) => {
    const value = row(key);
    for (const [name, v] of Object.entries(props)) assert.deepEqual(value[name], v, key + ' ' + name);
  };
  expect('transfer-policy-controls', { fields: 25, optionHelp: true, passed: true });
  // The no-plugin run uses an empty plugin root. The separate safe-start flag can remain false.
  expect('plugins', { mode });
  checkSettingsPages(row('settings-pages'));
  expect('adaptive-bulk-copy', { files: 10000, contentsMatch: true });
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
  for (const key of ['transfer-preflight', 'interrupted-transfer'])
    expect(key, { passed: true });
  for (const key of ['remote', 'sevenzip']) expect(key, { mode, passed: true });
  if (mode === 'with')
    for (const key of ['service-reconnect', 'sevenzip-backend-loss', 'remote-backend-loss'])
      expect(key, { passed: true });
  assert(report.uiHeartbeat?.samples > 0 && Number.isFinite(report.uiHeartbeat.p95GapMs));
  return {
    mode,
    heartbeat: report.uiHeartbeat,
    bulk: row('adaptive-bulk-copy'),
    controls: row('transfer-policy-controls'),
  };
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
      assert(statSync(path).mtimeMs >= start - 2000, 'stale WinUI report');
      mkdirSync(dest);
      cpSync(path, join(dest, 'report.json'));
      cpSync(join(src, 'last-passed'), join(dest, 'screenshots'), { recursive: true });
      for (const name of settingsScreenshots) {
        const capture = statSync(join(src, 'last-passed', name));
        assert(capture.isFile() && capture.size > 0 && capture.mtimeMs >= start - 2000, 'missing or stale ' + name);
      }
      const result = checkUi(JSON.parse(readFileSync(path, 'utf8').replace(/^\uFEFF/, '')), mode);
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
