// Exercise the host and guest boundary with inert fixtures. Do not open .wsb
// files, register products or run installers from the maintenance suite.
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const windows = { skip: process.platform !== 'win32' && 'Windows Sandbox contracts' };

function check(t, shell, body) {
  const work = mkdtempSync(join(tmpdir(), 'historical & local-'));
  t.after(() => rmSync(work, { recursive: true, force: true }));
  const run = spawnSync(shell, ['-NoProfile', '-NonInteractive', '-Command', String.raw`
    $ErrorActionPreference = 'Stop'
    Set-StrictMode -Version 3
    $work = $env:SF_HISTORY_TEST
    . ./scripts/lib/historical-common.ps1
    function Refuses([scriptblock]$action, [string]$message) {
      try { & $action } catch {
        if ($_.Exception.Message -like "*$message*") { return }
        throw
      }
      throw "Missing refusal for $message"
    }
  ` + body], {
    cwd: fileURLToPath(new URL('../..', import.meta.url)),
    env: { ...process.env, SF_HISTORY_TEST: work },
    encoding: 'utf8', windowsHide: true, timeout: 30000,
  });
  assert.ifError(run.error);
  assert.equal(run.status, 0, run.stdout + run.stderr);
}

test('Windows PowerShell refuses the guest entry point and both helpers on the host', windows, t => {
  check(t, 'powershell.exe', String.raw`
    Refuses { & ./scripts/lib/historical-guest.ps1 -Case Custom -PlanSha256 ('0' * 64) } 'offline Windows Sandbox'
    . ./scripts/lib/historical-msi.ps1
    . ./scripts/lib/historical-setup.ps1
    $p = @{
      Previous='old'; Candidate='new'; FromVersion='0.8.0'; ToVersion='0.8.6'
      WorkRoot=$work; EvidenceDir=$work; Location='Custom'
    }
    function Assert-HistoricalGuest { throw 'guest only' }
    function Start-Process { throw 'unexpected process' }
    Refuses { Invoke-HistoricalMsi @p } 'guest only'
    Refuses { Invoke-HistoricalSetup @p -Route Registry } 'guest only'
    if (Get-ChildItem -LiteralPath $work -Force) { throw 'Host guard wrote files.' }
  `);
});

test('portable rehearsal refuses a wrong digest and duplicate library before launching workers', windows, t => {
  const version = spawnSync('pwsh.exe', ['-NoProfile', '-NonInteractive', '-Command',
    '[int]($PSVersionTable.PSVersion -ge [version]"7.6")'], { encoding: 'utf8', windowsHide: true });
  assert.equal(version.status, 0);
  if (version.stdout.trim() === '0') return t.skip('Portable readers require .NET 10 or later');
  check(t, 'pwsh.exe', String.raw`
    $path = "$work\sample.zip"
    $zip = [IO.Compression.ZipFile]::Open($path, 'Create')
    try {
      foreach ($name in 'SimpleFile.Ipc.dll','simplefile.ipc.dll') {
        $stream = $zip.CreateEntry($name).Open()
        try { $stream.WriteByte(42) } finally { $stream.Dispose() }
      }
    } finally { $zip.Dispose() }
    $argsForTest = @{
      WorkRoot=$work; PreviousZip=$path; CandidateZip=$path
      PreviousSha256=('0' * 64); CandidateSha256=Get-HistoricalDigest $path
    }
    $run = { & ./scripts/test-historical-profile.ps1 @argsForTest }
    Refuses $run 'SHA-256 mismatch'
    $argsForTest.PreviousSha256 = $argsForTest.CandidateSha256
    Refuses $run 'Expected one ordinary library'
    if (Get-ChildItem -LiteralPath $work -File -Recurse -Filter '*.dll') { throw 'Unexpected extraction.' }
  `);
});

test('each Setup and MSI case has isolated output, offline XML and a pinned logon command', windows, t => {
  check(t, 'pwsh.exe', String.raw`
    . ./scripts/lib/historical-host.ps1
    Refuses { Assert-HistoricalDirectory '\\invalid\share' } 'absolute local'
    Refuses { Assert-HistoricalDirectory "$work\..\other" } 'absolute local'
    New-Item -ItemType Directory -Path "$work\inputs\lib" | Out-Null
    $entry = "$work\inputs\lib\historical-guest.ps1"
    Set-Content -LiteralPath $entry -Value 'inert'
    $pin = '1' * 64
    $cases = @(Get-HistoricalCases Setup) + @(Get-HistoricalCases MSI)
    if (($cases -join ',') -cne 'Default-Registry,Custom-Registry,Default-Explicit,Custom-Explicit,Default,Custom') {
      throw 'Changed upgrade matrix.'
    }
    foreach ($case in $cases) {
      $xml = [xml](New-HistoricalSandboxXml $work $case $pin)
      $config = $xml.Configuration
      foreach ($control in 'Networking','ClipboardRedirection','PrinterRedirection','AudioInput','VideoInput','vGPU') {
        if ($config.$control -cne 'Disable') { throw $control }
      }
      $map = $config.MappedFolders.MappedFolder
      if ($map.Count -ne 2 -or $map[0].ReadOnly -cne 'true' -or $map[1].ReadOnly -cne 'false' -or
          $map[0].HostFolder -cne "$work\inputs" -or $map[1].HostFolder -cne "$work\results\$case" -or
          $map[0].SandboxFolder -cne 'C:\SumaIn' -or $map[1].SandboxFolder -cne 'C:\SumaOut') { throw 'Unsafe mapping.' }
      $command = $config.LogonCommand.Command
      if (!$command.Contains("-Case $case -PlanSha256 $pin") -or !$command.Contains((Get-HistoricalDigest $entry))) {
        throw 'Unpinned guest command.'
      }
      [void][scriptblock]::Create(($command -split ' -Command ')[1].Trim('"'))
    }
  `);
});

test('preparation and result checks reject mismatched, incomplete, stale and modified inputs', windows, t => {
  check(t, 'pwsh.exe', String.raw`
    . ./scripts/lib/msi-feature-state.ps1
    # Fake only MSI metadata, in the test copy. No package or guest code runs.
    Copy-Item ./scripts/test-historical-upgrade.ps1 -Destination $work
    New-Item -ItemType Directory -Path "$work\lib" | Out-Null
    foreach ($name in @(Get-HistoricalHelpers MSI) + 'historical-host.ps1') {
      Copy-Item -LiteralPath "./scripts/lib/$name" -Destination "$work\lib"
    }
    Set-Content -LiteralPath "$work\lib\wix-msi.ps1" -Value @'
function Get-MsiPropertyValue($path, $name) {
    $old = $path.EndsWith('old.msi')
    switch ($name) {
        ProductName { 'SumaFile' }
        Manufacturer { 'SumaFile Team' }
        ProductVersion { if ($old) { '0.8.5' } else { '0.8.6' } }
        ProductCode { if ($old) { '{11111111-1111-1111-1111-111111111111}' } else { '{22222222-2222-2222-2222-222222222222}' } }
        UpgradeCode { $script:HistoricalUpgradeCode }
    }
}
'@
    $entry = "$work\test-historical-upgrade.ps1"
    Set-Content -LiteralPath "$work\old.msi" -Value 'mock old'
    Set-Content -LiteralPath "$work\new.msi" -Value 'mock new'
    $params = @{
      WorkRoot=$work; PreviousInstaller="$work\old.msi"; CandidateInstaller="$work\new.msi"
      PreviousSha256=('0' * 64); CandidateSha256=Get-HistoricalDigest "$work\new.msi"
    }
    Refuses { & $entry @params } 'SHA-256 mismatch'
    $params.PreviousSha256 = Get-HistoricalDigest "$work\old.msi"
    $job = & $entry @params
    if ($job.Status -cne 'Prepared' -or $job.Source -cne 'Rebuilt') { throw 'False qualification.' }
    $root = $job.CheckRun
    $pin = $job.PlanSha256
    $plan = Get-Content -LiteralPath "$root\inputs\plan.json" -Raw | ConvertFrom-Json
    $verify = { & $entry -CheckRun $root -PlanSha256 $pin }
    $preflight = { & $entry -CheckRun $root -PlanSha256 $pin -VerifyInputsOnly }
    if ((& $preflight).Status -cne 'Prepared') { throw 'Missing preparation status.' }
    $config = "$root\Custom.wsb"
    $xml = Get-Content -LiteralPath $config -Raw
    $xml.Replace('<Networking>Disable','<Networking>Enable') | Set-Content -LiteralPath $config
    Refuses $preflight 'Changed Sandbox configuration'
    $xml | Set-Content -LiteralPath $config -NoNewline
    Refuses $verify 'Missing sandbox result'
    foreach ($case in $job.Cases) {
      $dir = "$root\results\$case"
      $status = @{
        RunId=$plan.Id; Guest='Fixture'; Status='Passed'; Case=$case; PlanSha256=$pin; Evidence=@{}
      }
      $detail = @{
        FromVersion='0.8.5'; ToVersion='0.8.6'; Location=$case; Status='Passed'
        PreviousSha256=$params.PreviousSha256; CandidateSha256=$params.CandidateSha256
        UpgradeCode=$script:HistoricalUpgradeCode
        PreviousProductCode=$plan.Previous.ProductCode; CandidateProductCode=$plan.Candidate.ProductCode
        Uninstalled=$true; CleanupVerified=$true; SelectedFeatures=@(Get-LifecycleFeatures $case)
      }
      foreach ($file in Get-HistoricalEvidence MSI $case) {
        $detail | ConvertTo-Json | Set-Content -LiteralPath "$dir\$file"
        $status.Evidence[$file] = Get-HistoricalDigest "$dir\$file"
      }
      $status | ConvertTo-Json | Set-Content -LiteralPath "$dir\result.json"
    }
    if (@(& $verify).Count -ne 2) { throw 'Missing case.' }
    $proof = "$dir\result.json"
    ConvertTo-Json -InputObject @($status) -Depth 4 | Set-Content -LiteralPath $proof
    Refuses $verify 'Expected a JSON object'
    foreach ($field in 'Status','RunId','Case','PlanSha256','Guest') {
      $bad = $status.Clone()
      $bad[$field] = $true
      $bad | ConvertTo-Json | Set-Content -LiteralPath $proof
      Refuses $verify "string for evidence field $field"
    }
    $bad = $status.Clone()
    $bad.Evidence = $status.Evidence.Clone()
    $bad.Evidence['repair.log'] = @($status.Evidence['repair.log'])
    $bad | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $proof
    Refuses $verify 'string for evidence field repair.log'
    $status.RunId = 'stale'
    $status | ConvertTo-Json | Set-Content -LiteralPath $proof
    Refuses $verify 'mismatched sandbox result'
    $status.RunId = $plan.Id
    function Write-Detail($value) {
      $value | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath "$dir\msi-Custom.json"
      $status.Evidence['msi-Custom.json'] = Get-HistoricalDigest "$dir\msi-Custom.json"
      $status | ConvertTo-Json | Set-Content -LiteralPath $proof
    }
    foreach ($field in 'Location','FromVersion','CandidateSha256','PreviousProductCode') {
      $bad = $detail.Clone()
      $bad[$field] = @()
      Write-Detail $bad
      Refuses $verify "string for evidence field $field"
    }
    $bad = $detail.Clone()
    $bad.SelectedFeatures = @($true,'TextInspector','FileMix')
    Write-Detail $bad
    Refuses $verify 'Incorrect MSI products or features'
    $detail.CleanupVerified = 'false'
    Write-Detail $detail
    Refuses $verify 'Incomplete upgrade'
    Add-Content -LiteralPath "$dir\repair.log" -Value 'changed'
    Refuses $verify 'SHA-256 mismatch'
    Add-Content -LiteralPath "$root\inputs\lib\historical-guest.ps1" -Value '# changed'
    Refuses $verify 'SHA-256 mismatch'
  `);
});
