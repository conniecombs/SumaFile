import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

// The repository's PowerShell scripts, run by PowerShell 7 (`pwsh`), which is what CI uses and what runs on
// Linux and macOS too. Without it these tests are skipped: Windows PowerShell 5.1 is another program.
const root = fileURLToPath(new URL('../..', import.meta.url));
const pwsh = (args, options = {}) => spawnSync('pwsh', ['-NoLogo', '-NoProfile', ...args], { cwd: root, encoding: 'utf8', ...options });
const version = pwsh(['-Command', '$PSVersionTable.PSVersion.Major']);
const missing = version.error || version.status !== 0 || Number(version.stdout.trim()) < 7
  ? 'PowerShell 7 (pwsh) is not installed'
  : false;

test('every PowerShell script parses', { skip: missing }, () => {
  const parsed = pwsh(['-Command', `
    $files = @(git ls-files '*.ps1')
    $found = @()
    foreach ($file in $files) {
      $tokens = $null; $errors = $null
      [void][System.Management.Automation.Language.Parser]::ParseFile((Resolve-Path -LiteralPath $file).ProviderPath, [ref]$tokens, [ref]$errors)
      foreach ($e in $errors) { $found += "$($file):$($e.Extent.StartLineNumber): $($e.Message)" }
    }
    "files $($files.Count)"
    $found
  `]);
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

    const text = readFileSync(report, 'utf8');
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
