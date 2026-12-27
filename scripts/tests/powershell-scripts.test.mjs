import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { identityInputs } from '../lib/identity-inputs.mjs';

// On Windows the repository's text files are checked out with CRLF line endings, and PowerShell writes its files
// with them too. The patterns below are written with \n.
const readText = file => readFileSync(file, 'utf8').replace(/\r\n/gu, '\n');

// The repository's PowerShell scripts, run by PowerShell 7 (`pwsh`), which is what CI uses and what runs on
// Linux and macOS too. Without it these tests are skipped: Windows PowerShell 5.1 is another program.
const root = fileURLToPath(new URL('../..', import.meta.url));
const pwsh = (args, options = {}) => spawnSync('pwsh', ['-NoLogo', '-NoProfile', ...args], { cwd: root, encoding: 'utf8', ...options });
const version = pwsh(['-Command', '$PSVersionTable.PSVersion.Major']);
const missing = version.error || version.status !== 0 || Number(version.stdout.trim()) < 7
  ? 'PowerShell 7 (pwsh) is not installed'
  : false;

// Each process supplies only the native query result. An invalid package path
// ensures a missing preflight fails the test without starting a build.
for (const [scenario, ok, elevated, size, message] of [
  ['elevated', true, 1, 4, /cannot run as Administrator.*Win\+R/u],
  ['unreadable', false, 0, 4, /could not verify the current process token/u],
  ['short response', true, 0, 0, /could not verify the current process token/u],
]) {
  test(`pilot token preflight rejects ${scenario} before checking build inputs`, {
    skip: missing || (process.platform !== 'win32' && 'Windows token checks require Windows'),
  }, () => {
    const run = pwsh(['-Command', `
      $ErrorActionPreference = 'Stop'
      Add-Type -Namespace SumaFile -Name PilotToken -MemberDefinition @'
public static bool GetTokenInformation(Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token,
    int tokenClass, out uint value, uint length, out uint returned) {
    if (token.IsInvalid || tokenClass != 20 || length != 4) throw new System.ArgumentException();
    value = ${elevated}; returned = ${size}; return ${ok};
}
'@
      try {
        & ./scripts/test-engine-pilot.ps1 -WorkRoot $env:TEMP -MaintenanceOnly -OfflinePackages 'relative'
      } catch {
        [Console]::Error.WriteLine($_.Exception.Message)
        exit 17
      }
    `]);
    assert.equal(run.status, 17, run.stderr);
    assert.match(run.stderr, message);
    assert.match(run.stderr, /No pilot tests were started/u);
  });
}

test('pilot evidence separates reports and detects a same-size build change', { skip: missing }, t => {
  const dir = mkdtempSync(path.join(tmpdir(), 'pilot-evidence-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const result = pwsh(['-Command', `
    $ErrorActionPreference = 'Stop'
    . ./scripts/lib/pilot-evidence.ps1
    function Get-PilotInputs { @{head='fixture'} }
    function dotnet { 'fixture' }
    function rustc { 'fixture' }
    $stage = Join-Path $env:TEST_ROOT stage
    New-Item -ItemType Directory -Path $stage | Out-Null
    $binary = Join-Path $stage test.exe
    Set-Content $binary old
    $before = @(Get-PilotBinaries $stage)
    $samples = foreach ($busy in $false,$true) {
        foreach ($kind in 'full','whole','delta') { @{copying=$busy; delivery=@{Kind=$kind}} }
    }
    foreach ($change in $true,$false) {
        $results = Join-Path $env:TEST_ROOT $(if ($change) { 'refused' } else { 'results' })
        New-Item -ItemType Directory -Path $results | Out-Null
        Set-Content (Join-Path $results pilot.trx) '<TestRun><ResultSummary><Counters total="1" passed="1" failed="0" notExecuted="0"/></ResultSummary></TestRun>'
        Set-Content $binary $(if ($change) { 'new' } else { 'old' })
        foreach ($file in 'delta-measurements.json','delta-apphost.json','menu-0123456789abcdef0123456789abcdef.json') {
            @{samples=$samples} | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $stage $file)
        }
        try {
            Write-PilotEvidence $stage $results (Get-PilotInputs) $before @{desktopSmoke=$true}
            if ($change) { throw 'Accepted changed build' }
        } catch {
            if (!$change -or $_.Exception.Message -notlike 'The tested build changed*') { throw }
        }
    }
  `], { env: { ...process.env, TEST_ROOT: dir } });
  assert.equal(result.status, 0, result.stderr);
  const record = JSON.parse(readFileSync(path.join(dir, 'results', 'pilot-evidence.json'), 'utf8'));
  assert.equal(record.releaseQualified, false);
  assert.deepEqual(record.files.map(f => f.path), ['test.exe']);
  assert.equal(record.comparisons.length, 2);
});

test('pilot feed evidence requires all direct pairs and consistent totals', { skip: missing }, t => {
  const dir = mkdtempSync(path.join(tmpdir(), 'pilot-feed-evidence-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const result = pwsh(['-Command', `
    $ErrorActionPreference = 'Stop'
    . ./scripts/lib/pilot-evidence.ps1
    $file = Join-Path $env:TEST_ROOT 'feed-measurements.json'
    $samples = foreach ($base in 1..3) {
        foreach ($component in $true,$false) {
            @{baseline=$base; includeData=$component; target=('a'*64); selected=100; metadata=20;
              fullBytes=120; directBytes=30; reused=90}
        }
    }
    $report = @{version=1; unit='fixture response body bytes'; samples=$samples}
    $refused = 0
    foreach ($fault in 'none','bytes','missing') {
        if ($fault -eq 'bytes') { $samples[0].directBytes++ }
        if ($fault -eq 'missing') { $report.samples=$samples[1..5] }
        $report | ConvertTo-Json -Depth 4 | Set-Content $file
        try {
            $null = Read-PilotFeedComparison $env:TEST_ROOT
            if ($fault -ne 'none') { throw 'Invalid comparison accepted' }
        } catch {
            if ($fault -eq 'none' -or $_.Exception.Message -notmatch '^In(complete|consistent) direct feed') { throw }
            $refused++
        }
    }
    if ($refused -ne 2) { throw 'Missing feed comparison refusals' }
    exit 0
  `], { env: { ...process.env, TEST_ROOT: dir } });
  assert.equal(result.status, 0, result.stderr);
});

test('every PowerShell script parses', { skip: missing }, () => {
  // Git still lists a removed script until its deletion is staged.
  const files = [...identityInputs(root)].filter(file => file.toLowerCase().endsWith('.ps1') && existsSync(path.join(root, file)));
  const parsed = pwsh(['-Command', `
    $files = @([Console]::In.ReadToEnd() | ConvertFrom-Json)
    $found = @()
    foreach ($file in $files) {
      $tokens = $null; $errors = $null
      [void][System.Management.Automation.Language.Parser]::ParseFile((Resolve-Path -LiteralPath $file).ProviderPath, [ref]$tokens, [ref]$errors)
      foreach ($e in $errors) { $found += "$($file):$($e.Extent.StartLineNumber): $($e.Message)" }
    }
    "files $($files.Count)"
    $found
  `], { input: JSON.stringify(files) });
  assert.equal(parsed.status, 0, parsed.stderr);
  const lines = parsed.stdout.trim().split(/\r?\n/u);
  assert.match(lines[0], /^files \d+$/u);
  assert.ok(Number(lines[0].slice(6)) >= 20, 'the scripts were found');
  assert.deepEqual(lines.slice(1), [], 'no script has a syntax error');
});

// One line of the benchmark for each of the cases the script puts beside robocopy, as the program prints them.
const benchmarkLines = [
  'SumaFile transfer benchmark: here to there, 1 runs per case, mode automatic',
  'small-one-folder         flush on     100 files       0.4 MiB  median    0.067 s (of 0.067)      1493 files/s      5.8 MiB/s  per file: Open 2.00 = 15.0 Windows calls',
  'small-one-folder         flush off    100 files       0.4 MiB  median    0.036 s (of 0.036)      2778 files/s     10.9 MiB/s  per file: Open 2.00 = 14.0 Windows calls',
  'one-large-file           flush on       1 files      16.0 MiB  median    0.188 s (of 0.188)         5 files/s     85.1 MiB/s  per file: Open 3.00 = 60.0 Windows calls',
  'one-large-file           flush off      1 files      16.0 MiB  median    0.058 s (of 0.058)        17 files/s    275.9 MiB/s  per file: Open 3.00 = 59.0 Windows calls',
  'one-large-file-no-cache  flush on       1 files      16.0 MiB  median    0.112 s (of 0.112)         9 files/s    142.9 MiB/s  per file: Open 3.00 = 60.0 Windows calls',
  'one-large-file-no-cache  flush off      1 files      16.0 MiB  median    0.028 s (of 0.028)        36 files/s    571.4 MiB/s  per file: Open 3.00 = 59.0 Windows calls',
  'one-large-file-checkpoints flush on       1 files      16.0 MiB  median    0.201 s (of 0.201)         5 files/s     79.6 MiB/s  per file: Open 4.00 = 66.0 Windows calls',
  'one-large-file-checkpoints flush off      1 files      16.0 MiB  median    0.090 s (of 0.090)        11 files/s    177.8 MiB/s  per file: Open 4.00 = 65.0 Windows calls',
];

test('the measuring script runs from its first line to its report', { skip: missing }, () => {
  const work = mkdtempSync(path.join(tmpdir(), 'sumafile-measure-test-'));
  try {
    const [source, destination] = [path.join(work, 'from'), path.join(work, 'to')];
    mkdirSync(source);
    mkdirSync(destination);
    const report = path.join(work, 'report.md');
    // The benchmark is a program; a script that prints its lines and ends with its exit code stands in for it.
    const benchmark = path.join(work, 'benchmark.ps1');
    writeFileSync(benchmark, `${benchmarkLines.map(line => `'${line}'`).join('\n')}\n$env:SUMAFILE_BENCH_MEDIUM_FILES | Set-Content -LiteralPath '${path.join(work, 'medium.txt')}'\nexit 0\n`);
    // Robocopy and the Windows inventory exist only on Windows: stand-ins of the same names, so that the script
    // runs the same lines everywhere.
    const driver = path.join(work, 'run.ps1');
    writeFileSync(driver, `
      $ErrorActionPreference = 'Stop'
      function global:robocopy { param($From, $To) Copy-Item -LiteralPath $From -Destination $To -Recurse -Force; $global:LASTEXITCODE = 1 }
      function global:Get-CimInstance { [pscustomobject]@{ Caption = 'a test system'; Name = 'a test processor' } }
      & '${path.join(root, 'scripts', 'measure-transfers.ps1')}' -Source '${source}' -Destination '${destination}' -Benchmark '${benchmark}' -Runs 1 -SmallFiles 100 -MediumFiles 2 -LargeMiB 16 -Report '${report}'
    `);
    const run = pwsh(['-File', driver]);
    assert.equal(run.status, 0, `${run.stdout}\n${run.stderr}`);

    const text = readText(report);
    const section = name => {
      const from = text.indexOf(`## ${name}\n`);
      assert.ok(from >= 0, `the report has a section for ${name}`);
      const to = text.indexOf('\n## ', from + 1);
      return text.slice(from, to < 0 ? undefined : to);
    };
    assert.match(text, /Each case was copied once; /u);
    // SumaFile with the cache bypass is a row of the large file's table, beside robocopy /J: not a case of its own.
    const large = section('one-large-file');
    assert.match(large, /\n1 file, 16\.0 MiB\.\n/u);
    for (const row of [
      'SumaFile, flush on', 'SumaFile, flush off', 'SumaFile, flush on, no Windows cache',
      'SumaFile, flush off, no Windows cache', 'robocopy /MT:8', 'robocopy /MT:8 /J (no Windows cache)',
      'Copy-Item (the copy function of Windows)',
    ]) {
      assert.ok(large.includes(`| ${row} |`), `a row for ${row}`);
    }
    assert.doesNotMatch(text, /## one-large-file-no-cache/u);
    // So are the rows with a checkpoint for every 64 MiB.
    assert.doesNotMatch(text, /## one-large-file-checkpoints/u);
    assert.match(large, /\| SumaFile, flush on, a checkpoint every 64 MiB \| 0\.201 \| 5 \| 79\.6 \| 0\.201 \|/u);
    assert.match(large, /\| SumaFile, flush off, a checkpoint every 64 MiB \| 0\.090 \| 11 \| 177\.8 \| 0\.090 \|/u);
    assert.match(large, /\| SumaFile, flush on, no Windows cache \| 0\.112 \| 9 \| 142\.9 \| 0\.112 \|/u);
    // The trees the script builds for robocopy have the sizes it was asked for, and the benchmark is told the same.
    assert.match(section('small-one-folder'), /\n100 files, 0\.4 MiB\.\n/u);
    assert.match(section('medium-files'), /\n2 files, 6\.0 MiB\.\n/u);
    assert.equal(readFileSync(path.join(work, 'medium.txt'), 'utf8').trim(), '2');
    // What it made beside the two folders is gone.
    assert.deepEqual(readdirSync(source), []);
    assert.deepEqual(readdirSync(destination), []);
  } finally {
    rmSync(work, { recursive: true, force: true });
  }
});

// The script that shares a folder of the machine with itself and runs the server-side copy tests on it. A share
// needs Windows and an administrator; here the commands that make and remove it, and cargo, are stand-ins of the
// same names, so that the script's own lines run: what it tells the tests, what it cleans up, how it fails.
function runShareScript(work, stubs) {
  const driver = path.join(work, 'run.ps1');
  writeFileSync(driver, `
    $ErrorActionPreference = 'Stop'
    $env:TEMP = '${work}'; $env:TMPDIR = '${work}'
    $global:calls = @()
    function global:Remove-SmbShare { $global:calls += 'unshare ' + ($args -join ' ') }
    function global:Test-Path {
      if ("$args" -match 'localhost') { return ${stubs.answers ? '$true' : '$false'} }
      Microsoft.PowerShell.Management\\Test-Path @args
    }
    function global:New-SmbShare { ${stubs.share ? "$global:calls += 'share ' + ($args -join ' ')" : "throw 'the Server service is not running'"} }
    function global:cargo {
      $global:calls += "cargo $($args -join ' ') with $env:SUMAFILE_SMB_SHARE"
      $global:LASTEXITCODE = ${stubs.cargo}
    }
    try {
      & '${path.join(root, 'scripts', 'test-on-smb-share.ps1')}' -Name 'sumafile-test-1'
      'ended well'
    } catch {
      "failed: $_"
    } finally {
      $global:calls
      "env after: [$env:SUMAFILE_SMB_SHARE]"
    }
  `);
  const run = pwsh(['-File', driver]);
  assert.equal(run.status, 0, `${run.stdout}\n${run.stderr}`);
  return run.stdout.replaceAll('\r', '').replaceAll('\\', '/');
}

test('the share script tells the tests where the share is and takes it away again', { skip: missing }, () => {
  const work = mkdtempSync(path.join(tmpdir(), 'sumafile-share-test-'));
  try {
    const out = runShareScript(work, { share: true, answers: true, cargo: 0 });
    assert.match(out, /^share -Name sumafile-test-1 -Path \S*sumafile-test-1 -FullAccess /mu);
    // PowerShell takes "--" away from a function's arguments; the real cargo, a program, is handed it.
    assert.match(
      out,
      /^cargo test --locked --all-features --no-fail-fast (-- )?--nocapture on_a_real_share a_real_server with \/\/localhost\/sumafile-test-1$/mu,
    );
    assert.match(readText(path.join(root, 'scripts', 'test-on-smb-share.ps1')),
      /& cargo test --locked --all-features --no-fail-fast -- --nocapture on_a_real_share a_real_server\n/u);
    assert.match(out, /^unshare -Name sumafile-test-1 -Force$/mu);
    assert.match(out, /^ended well$/mu);
    assert.match(out, /^env after: \[\]$/mu, 'the variable does not outlive the script');
    assert.deepEqual(readdirSync(work).filter(name => name.startsWith('sumafile-test-')), [], 'the shared folder is gone');
  } finally {
    rmSync(work, { recursive: true, force: true });
  }
});

test('the share script fails when no share can be made, and when a test fails', { skip: missing }, () => {
  const work = mkdtempSync(path.join(tmpdir(), 'sumafile-share-test-'));
  try {
    const none = runShareScript(work, { share: false, answers: true, cargo: 0 });
    assert.match(none, /^failed: A share for the tests could not be made on this machine: the Server service is not running$/mu);
    assert.doesNotMatch(none, /^cargo /mu, 'no test is run without a share');
    assert.doesNotMatch(none, /^unshare /mu, 'and nothing is there to take away');

    const silent = runShareScript(work, { share: true, answers: false, cargo: 0 });
    assert.match(silent, /^failed: A share for the tests could not be made on this machine: \S*localhost\S* does not answer$/mu);
    assert.match(silent, /^unshare -Name sumafile-test-1 -Force$/mu, 'a share that was made is taken away');

    const failing = runShareScript(work, { share: true, answers: true, cargo: 101 });
    assert.match(failing, /^failed: The tests of the copy a file server makes fail on \S+ \(exit code 101\)/mu);
    assert.match(failing, /^unshare -Name sumafile-test-1 -Force$/mu);
    assert.deepEqual(readdirSync(work).filter(name => name.startsWith('sumafile-test-')), []);
  } finally {
    rmSync(work, { recursive: true, force: true });
  }
});

test('CI runs the server-side copy tests on a share of the runner', () => {
  const workflow = readText(path.join(root, '.github', 'workflows', 'ci.yml'));
  assert.match(workflow, /- name: Server-side copy on a share of the runner\n\s+if: [^\n]+\n\s+timeout-minutes: 20\n\s+run: \.\/scripts\/test-on-smb-share\.ps1\n/u);
  // The two tests it names are there, and ask for the share by the variable the script sets.
  const engine = readText(path.join(root, 'crates', 'simplefile-service', 'src', 'progress', 'on_server.rs'));
  assert.match(engine, /fn on_a_real_share_the_server_copies_the_file\(\)/u);
  // The step runs every test with that in its name: also the one that has another handle hold a finished large
  // file, so that the server refuses its rename, and finds the file kept and named by the next pass.
  const kept = readText(path.join(root, 'crates', 'simplefile-service', 'src', 'progress', 'kept.rs'));
  assert.match(kept, /fn on_a_real_share_a_held_file_is_kept_and_named_later\(\)/u);
  assert.match(kept, /server_copy::seam::share\(\)/u);
  const wire = readText(path.join(root, 'crates', 'sumafile-transfer', 'src', 'server_copy.rs'));
  assert.match(wire, /fn a_real_server_copies_ranges_between_two_of_its_files\(\)/u);
  assert.match(wire, /var_os\("SUMAFILE_SMB_SHARE"\)/u);
});

test("the paired script's disk helper compiles and leaves file times alone", { skip: missing }, () => {
  // The flushes outside the timer go through C# the script compiles with Add-Type. Windows PowerShell 5.1 compiles
  // it as C# 5, so it is kept to that; here pwsh compiles it and runs it on a small tree.
  const text = readFileSync(path.join(root, 'scripts', 'measure-paired-transfers.ps1'), 'utf8');
  const from = text.indexOf("Add-Type -TypeDefinition @'");
  const source = text.slice(text.indexOf('\n', from) + 1, text.indexOf("\n'@", from));
  assert.match(source, /public static class SumaFileBenchmarkDisk/u);
  // The allocation helper calls into kernel32, which exists only on Windows: only the disk helper is compiled here.
  const disk = source.slice(source.indexOf('public static class SumaFileBenchmarkDisk'));
  const work = mkdtempSync(path.join(tmpdir(), 'sumafile-flushtree-'));
  try {
    const folder = path.join(work, 'tree', 'inner');
    mkdirSync(folder, { recursive: true });
    writeFileSync(path.join(work, 'tree', 'a.bin'), 'first');
    writeFileSync(path.join(folder, 'b.bin'), 'second file');
    const typeFile = path.join(work, 'disk.cs');
    writeFileSync(typeFile, disk);
    const run = pwsh(['-Command', `
      $ErrorActionPreference = 'Stop'
      Add-Type -TypeDefinition (Get-Content -Raw -LiteralPath '${typeFile}')
      $when = [datetime]::new(2020, 1, 2, 3, 4, 5, [DateTimeKind]::Utc)
      $files = @('${path.join(work, 'tree', 'a.bin')}', '${path.join(folder, 'b.bin')}')
      foreach ($file in $files) { [IO.File]::SetLastWriteTimeUtc($file, $when) }
      [SumaFileBenchmarkDisk]::FlushTree('${path.join(work, 'tree')}')
      foreach ($file in $files) { "$((Get-Item -LiteralPath $file).Length) $([IO.File]::GetLastWriteTimeUtc($file).ToString('o'))" }
    `]);
    assert.equal(run.status, 0, `${run.stdout}\n${run.stderr}`);
    const lines = run.stdout.trim().split(/\r?\n/u);
    assert.deepEqual(lines, ['5 2020-01-02T03:04:05.0000000Z', '11 2020-01-02T03:04:05.0000000Z']);
  } finally {
    rmSync(work, { recursive: true, force: true });
  }
});
