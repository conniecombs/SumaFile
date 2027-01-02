// Exercise the host and guest boundary with inert fixtures. Do not open .wsb
// files, register products or run installers from the maintenance suite.
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { tables } from './msi-feature-fixture.mjs';

const windows = { skip: process.platform !== 'win32' && 'Windows Sandbox contracts' };

function check(t, body, setup) {
  const work = mkdtempSync(join(realpathSync.native(tmpdir()), 'historical & local-'));
  t.after(() => rmSync(work, { recursive: true, force: true }));
  setup?.(work);
  const run = spawnSync('pwsh', ['-NoProfile', '-NonInteractive', '-Command', String.raw`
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

test('PowerShell 7 refuses the guest entry point and both helpers on the host', windows, t => {
  check(t, String.raw`
    Refuses { & ./scripts/lib/historical-guest.ps1 -Case Custom -PlanSha256 ('0' * 64) } 'offline Windows Sandbox'
    . ./scripts/lib/historical-msi.ps1
    . ./scripts/lib/historical-setup.ps1
    $p = @{
      Previous='old'; Candidate='new'
      WorkRoot=$work; EvidenceDir=$work; Location='Custom'
    }
    function Assert-HistoricalGuest { throw 'guest only' }
    function Start-Process { throw 'unexpected process' }
    Refuses { Invoke-HistoricalMsi @p -Plan @{} } 'guest only'
    Refuses { Invoke-HistoricalSetup @p -Route Registry -FromVersion '0.8.0' -ToVersion '0.8.6' } 'guest only'
    if (Get-ChildItem -LiteralPath $work -Force) { throw 'Host guard wrote files.' }
  `);
});

test('MSI receipts cover the selected files and reject stale, substituted and altered bytes', windows, t => {
  check(t, String.raw`
    . ./scripts/lib/msi-lifecycle.ps1
    . ./scripts/lib/msi-feature-state.ps1
    . ./scripts/lib/historical-msi-payload.ps1
    $map = [ordered]@{
      'SumaFile.exe' = 'MainFeature'; 'resources/runtime.dll' = 'MainFeature'
      'plugins/git.dll' = 'Git'; 'plugins/filemix.dll' = 'FileMix'
    }
    $sets = Get-HistoricalMsiSelections $map
    if ($sets.Image.FileCount -ne 4 -or $sets.Default.FileCount -ne 3 -or
        $sets.Default.PathsSha256 -ceq $sets.Custom.PathsSha256) { throw 'Incorrect feature selection.' }
    $source = "$work\source"
    $target = "$work\target"
    foreach ($root in $source,$target) {
      New-Item -ItemType Directory -Path "$root\resources","$root\plugins" | Out-Null
      foreach ($path in $map.Keys) {
        if ($root -eq $target -and $map[$path] -eq 'FileMix') { continue }
        Set-Content -LiteralPath (Join-Path $root $path) -Value $path
      }
    }
    $image = Get-HistoricalMsiFiles $source $sets.Image
    Refuses { Get-HistoricalMsiFiles $target $sets.Image } 'membership'
    Refuses { Get-HistoricalMsiFiles $target $sets.Custom } 'membership'
    Set-Content -LiteralPath "$target\plugins\seed.txt" -Value 'private'
    $seed = @{ 'plugins\seed.txt' = Get-HistoricalDigest "$target\plugins\seed.txt" }
    $read = { Get-HistoricalMsiReceipt (Get-HistoricalMsiFiles $target $sets.Default $seed) $image }
    $receipt = & $read
    if ($receipt.FileCount -ne 3 -or $receipt.PathsSha256 -cne $sets.Default.PathsSha256 -or
        $receipt.DesktopSha256 -ine (Get-HistoricalDigest "$target\SumaFile.exe")) { throw 'Bad MSI receipt.' }
    Set-Content -LiteralPath "$target\resources\runtime.dll" -Value 'changed'
    Refuses $read 'differs from the administrative image'
    Set-Content -LiteralPath "$target\plugins\stale.dll" -Value 'old release'
    Refuses $read 'membership'
  `);
});

test('portable rehearsal refuses a wrong digest and duplicate library before launching workers', windows, t => {
  const version = spawnSync('pwsh', ['-NoProfile', '-NonInteractive', '-Command',
    '[int]($PSVersionTable.PSVersion -ge [version]"7.6")'], { encoding: 'utf8', windowsHide: true });
  assert.equal(version.status, 0);
  if (version.stdout.trim() === '0') return t.skip('Portable readers require .NET 10 or later');
  check(t, String.raw`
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

test('the offline guest runtime starts with its own modules and no host profile', windows, t => {
  check(t, String.raw`
    . ./scripts/lib/historical-host.ps1
    $runtime = "$work\pwsh"
    & ./scripts/lib/copy-powershell-runtime.ps1 -Destination $runtime
    $null = Get-HistoricalPowerShellDigest $runtime
    $env:PSModulePath = "$runtime\Modules"
    & "$runtime\pwsh.exe" -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command {
      $ErrorActionPreference = 'Stop'
      if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'Wrong PowerShell version.' }
      $env:PSModulePath = "$PSHOME\Modules"
      Get-Command Get-CimInstance,Get-FileHash,Start-Transcript,Get-AuthenticodeSignature,Start-Process | Out-Null
    }
    if ($LASTEXITCODE) { throw "Sandbox PowerShell exited with $LASTEXITCODE." }
  `);
});

test('each Setup and MSI case has isolated output, offline XML and a pinned logon command', windows, t => {
  check(t, String.raw`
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
      if (!$command.StartsWith('C:\SumaIn\pwsh\pwsh.exe -NoProfile -NonInteractive ')) { throw 'Missing offline pwsh.' }
      if (!$command.Contains("-Case $case -PlanSha256 $pin") -or !$command.Contains((Get-HistoricalDigest $entry))) {
        throw 'Unpinned guest command.'
      }
      [void][scriptblock]::Create(($command -split ' -Command ')[1].Trim('"'))
    }
  `);
});

// Exercise the real pair validator with inert guest logs and a complete manifest.
const guestEvidence = String.raw`
  # Only the separate runtime test needs a full PowerShell distribution.
  function Add-RuntimeFixture {
    Set-Content -LiteralPath "$work\lib\copy-powershell-runtime.ps1" -Value @'
param($Destination)
$null = New-Item -ItemType Directory -Path $Destination
Set-Content -LiteralPath "$Destination\pwsh.exe" -Value 'fixture'
'@
  }
  . ./scripts/lib/msi-feature-state.ps1
  . ./scripts/lib/plugin-staging.ps1
  function Add-TableFixture {
    Copy-Item ./scripts/lib/msi-feature-map.ps1 -Destination "$work\lib"
    Set-Content -LiteralPath "$work\lib\msi-feature-tables.ps1" -Value @'
function Read-MsiFeatureTables($path) {
    $version = (Get-HistoricalIdentity $path).Version
    Get-Content -LiteralPath "$env:SF_HISTORY_TEST\$version.json" -Raw | ConvertFrom-Json
}
'@
  }
  function Write-GuestEvidence($job, $case, [scriptblock]$change) {
    $root = $job.CheckRun
    $plan = Get-Content -LiteralPath "$root\inputs\plan.json" -Raw | ConvertFrom-Json
    $dir = "$root\results\$case"
    $status = @{
      RunId=$plan.Id; Guest='Fixture'; Status='Passed'; Case=$case; PlanSha256=$job.PlanSha256; Evidence=@{}
    }
    $location, $route = $case.Split('-')
    $detail = @{
      FromVersion=$plan.Previous.Version; ToVersion=$plan.Candidate.Version; Location=$location; Status='Passed'
      PreviousSha256=$plan.Previous.Sha256; CandidateSha256=$plan.Candidate.Sha256
      Uninstalled=$true; CleanupVerified=$true
    }
    # Snapshot the same seeded files as the guest in a disposable fixture.
    $seed = Join-Path $work ([guid]::NewGuid().ToString('N'))
    New-UserPluginSeed -InstallDir $seed
    $detail.InstallDir = 'C:\Users\Fixture\AppData\Local\Programs\SumaFile-WinUI'
    if ($plan.Kind -eq 'MSI') {
      if ($location -eq 'Custom') { $detail.InstallDir = 'C:\SumaTest\work\Historical MSI' }
      Set-Content -LiteralPath "$seed\plugins.log" -Value 'Disposable plugin log'
      $detail.UpgradeCode = $script:HistoricalUpgradeCode
      $detail.PreviousProductCode = $plan.Previous.ProductCode
      $detail.CandidateProductCode = $plan.Candidate.ProductCode
      $detail.SelectedFeatures = @(Get-LifecycleFeatures $location)
      $detail.Payload = @{}
      foreach ($step in 'Install','Repair','Upgrade','DowngradeRefused') {
        $record = if ($step -in 'Install','Repair') { $plan.Previous } else { $plan.Candidate }
        $membership = $record.Payload.$location
        $detail.Payload[$step] = @{
          FileCount=$membership.FileCount; PathsSha256=$membership.PathsSha256
          ContentSha256=$record.Sha256; DesktopSha256=$record.Sha256
        }
      }
    } else {
      if ($location -eq 'Custom') { $detail.InstallDir = 'C:\SumaTest\work\Historical SumaFile' }
      $detail.Route = $route
      $detail.RegistryKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\SumaFile-WinUI'
      $detail.SettingsSha256 = 'a' * 64
      $detail.Before = @{ 'SumaFile.exe'='b'*64; 'simplefile-service.exe'='c'*64; 'uninstall.exe'='d'*64 }
      $detail.After = $detail.Before.Clone()
      $detail.After['SumaFile.exe'] = 'e' * 64
    }
    $detail.PreservedPluginState = Get-AppOwnedPluginState -InstallDir $seed
    if ($change) { & $change $detail }
    foreach ($file in Get-HistoricalEvidence $plan.Kind $case) {
      $detail | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath "$dir\$file"
      $status.Evidence[$file] = Get-HistoricalDigest "$dir\$file"
    }
    $status | ConvertTo-Json | Set-Content -LiteralPath "$dir\result.json"
    return $dir, $status, $detail
  }
`;

function checkWithTables(t, body) {
  check(t, guestEvidence + body, dir => {
    for (const version of ['0.8.0', '0.8.5', '0.8.6'])
      writeFileSync(join(dir, version + '.json'), JSON.stringify(tables(version)));
  });
}

test('the matrix requires four consistent pinned pairs and separates preparation from twelve results', windows, t => {
  checkWithTables(t, String.raw`
    Copy-Item ./scripts/test-historical-upgrade.ps1,./scripts/test-historical-matrix.ps1 -Destination $work
    New-Item -ItemType Directory -Path "$work\lib" | Out-Null
    foreach ($name in @(Get-HistoricalHelpers MSI) + 'historical-setup.ps1' + 'historical-host.ps1') {
      Copy-Item -LiteralPath "./scripts/lib/$name" -Destination "$work\lib"
    }
    Add-TableFixture
    Add-RuntimeFixture
    # Synthetic packages store their version as plain text.
    Add-Content -LiteralPath "$work\lib\historical-common.ps1" -Value @'

function Get-HistoricalIdentity($path) {
    $version = Get-Content -LiteralPath $path -TotalCount 1
    $code = if ($path.EndsWith('.msi')) { '{11111111-1111-1111-1111-11111111111' + $version[-1] + '}' }
    [pscustomobject]@{ Version=$version; ProductCode=$code }
}
'@
    function New-Pair($from, $ext, $source='Rebuilt', $label='candidate') {
      $old = "$work\previous.$ext"
      $new = "$work\candidate.$ext"
      Set-Content -LiteralPath $old -Value $from
      Set-Content -LiteralPath $new -Value '0.8.6',$ext,$label
      $argsForPair = @{
        WorkRoot=$work; PreviousInstaller=$old; CandidateInstaller=$new; Source=$source
        PreviousSha256=Get-HistoricalDigest $old; CandidateSha256=Get-HistoricalDigest $new
      }
      & "$work\test-historical-upgrade.ps1" @argsForPair
    }
    $jobs = @(foreach ($from in '0.8.0','0.8.5') { New-Pair $from exe; New-Pair $from msi })
    $matrix = "$work\matrix.json"
    $entry = "$work\test-historical-matrix.ps1"
    function Preflight($pairs) {
      $pairs | Select-Object CheckRun,PlanSha256 | ConvertTo-Json | Set-Content -LiteralPath $matrix
      & $entry -Matrix $matrix -MatrixSha256 (Get-HistoricalDigest $matrix) -VerifyInputsOnly
    }
    $first = $jobs[0..2]
    Refuses { Preflight $first } 'four installer pairs'
    Refuses { Preflight ($first + (New-Pair '0.8.0' msi)) } 'Duplicate historical pair'
    Refuses { Preflight ($first + (New-Pair '0.8.5' msi Published)) } 'Mixed historical sources'
    Refuses { Preflight ($first + (New-Pair '0.8.5' msi Rebuilt other)) } 'Different candidate'
    $bad = New-Pair '0.8.5' msi
    $planFile = "$($bad.CheckRun)\inputs\plan.json"
    $plan = Get-Content -LiteralPath $planFile -Raw | ConvertFrom-Json
    $plan.Previous.Version = @('0.8.5')
    $plan | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $planFile
    $bad.PlanSha256 = Get-HistoricalDigest $planFile
    Refuses { Preflight ($first + $bad) } 'string for evidence field Version'
    # A different checkout must not validate older guest scripts as its own.
    $helper = "$work\lib\historical-setup.ps1"
    $original = [IO.File]::ReadAllBytes($helper)
    Add-Content -LiteralPath $helper -Value '# revised helper'
    Refuses { Preflight $jobs } 'SHA-256 mismatch'
    [IO.File]::WriteAllBytes($helper, $original)
    $prepared = @(Preflight $jobs)
    if ($prepared.Count -ne 12) { throw 'Missing prepared cases.' }
    foreach ($job in $jobs) {
      foreach ($case in $job.Cases) {
        $config = "$($job.CheckRun)\$case.wsb"
        $match = @($prepared | Where-Object {
          $_.From -ceq $job.From -and $_.Kind -ceq $job.Kind -and $_.Case -ceq $case
        })
        if ($match.Count -ne 1 -or $match[0].Status -cne 'Prepared' -or $match[0].Configuration -cne $config) {
          throw "Incorrect prepared case for $config."
        }
      }
    }
    Refuses { & $entry -Matrix $matrix -MatrixSha256 ('0' * 64) -VerifyInputsOnly } 'SHA-256 mismatch'
    $pin = Get-HistoricalDigest $matrix
    $verify = { & $entry -Matrix $matrix -MatrixSha256 $pin }
    Refuses $verify 'Missing sandbox result'
    foreach ($job in $jobs) {
      foreach ($case in $job.Cases) { $null = Write-GuestEvidence $job $case }
    }
    Refuses { & $entry -Matrix $matrix -MatrixSha256 $pin -VerifyInputsOnly } 'Expected empty output'
    $results = @(& $verify)
    if ($results.Count -ne 12 -or ($results | Where-Object Result -cne 'Passed')) { throw 'Missing verified results.' }
    # Re-hash each incomplete receipt. Its digest alone cannot prove a successful upgrade.
    function Reject-SetupReceipt($change, $reason) {
      $null = Write-GuestEvidence $jobs[0] 'Custom-Registry' $change
      Refuses $verify $reason
    }
    Reject-SetupReceipt { $args[0].InstallDir = 'C:\SumaTest\work\Historical MSI' } 'installation path'
    Reject-SetupReceipt { $args[0].RegistryKey = 'other' } 'Setup owner'
    Reject-SetupReceipt { $args[0].SettingsSha256 = 'changed' } 'digest for SettingsSha256'
    Reject-SetupReceipt { $args[0].Before.Remove('uninstall.exe') } 'string for evidence field uninstall.exe'
    Reject-SetupReceipt { $args[0].After = $args[0].Before } 'unchanged application'
    Reject-SetupReceipt { $args[0].PreservedPluginState = @{} } 'string for evidence field plugin-approvals.json'
    Reject-SetupReceipt { $args[0].PreservedPluginState['plugins-data'] = 'file' } 'Missing preserved directory'
    $null = Write-GuestEvidence $jobs[0] 'Custom-Registry'
    $null = Write-GuestEvidence $jobs[1] 'Default' { $args[0].InstallDir = 'C:\SumaTest\work\Historical MSI' }
    Refuses $verify 'default installation path'
    $null = Write-GuestEvidence $jobs[1] 'Default' { $args[0].Payload.Upgrade.PathsSha256 = '0' * 64 }
    Refuses $verify 'membership for Upgrade'
    $null = Write-GuestEvidence $jobs[1] 'Default' { $args[0].Payload.Install.FileCount = $true }
    Refuses $verify 'membership for Install'
    $null = Write-GuestEvidence $jobs[1] 'Default' { $args[0].Payload.Repair.ContentSha256 = '1' * 64 }
    Refuses $verify 'inconsistent MSI repair'
    $null = Write-GuestEvidence $jobs[1] 'Default' { $args[0].Payload.DowngradeRefused.DesktopSha256 = '2' * 64 }
    Refuses $verify 'inconsistent MSI repair'
    $null = Write-GuestEvidence $jobs[1] 'Default'
    Add-Content -LiteralPath "$($jobs[-1].CheckRun)\results\Custom\repair.log" -Value 'changed'
    $published = [Collections.Generic.List[object]]::new()
    Refuses { & $verify | ForEach-Object { $published.Add($_) } } 'SHA-256 mismatch'
    if ($published.Count) { throw 'The failed matrix returned a partial result.' }
  `);
});

test('preparation and result checks reject mismatched, incomplete, stale and modified inputs', windows, t => {
  checkWithTables(t, String.raw`
    # Fake only MSI metadata, in the test copy. No package or guest code runs.
    Copy-Item ./scripts/test-historical-upgrade.ps1 -Destination $work
    New-Item -ItemType Directory -Path "$work\lib" | Out-Null
    foreach ($name in @(Get-HistoricalHelpers MSI) + 'historical-host.ps1') {
      Copy-Item -LiteralPath "./scripts/lib/$name" -Destination "$work\lib"
    }
    Add-TableFixture
    Add-RuntimeFixture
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
    foreach ($version in '0.8.5','0.8.6') {
      $table = "$work\$version.json"
      $original = Get-Content -LiteralPath $table -Raw
      $original.Replace('"InstallLevel":"1"', '"InstallLevel":"2"') | Set-Content -LiteralPath $table
      Refuses { & $entry @params } 'install level'
      $original | Set-Content -LiteralPath $table
    }
    $job = & $entry @params
    if ($job.Status -cne 'Prepared' -or $job.Source -cne 'Rebuilt') { throw 'False qualification.' }
    $root = $job.CheckRun
    $pin = $job.PlanSha256
    $plan = Get-Content -LiteralPath "$root\inputs\plan.json" -Raw | ConvertFrom-Json
    $verify = { & $entry -CheckRun $root -PlanSha256 $pin }
    $preflight = { & $entry -CheckRun $root -PlanSha256 $pin -VerifyInputsOnly }
    if ((& $preflight).Status -cne 'Prepared') { throw 'Missing preparation status.' }
    $runtime = "$root\inputs\pwsh\pwsh.exe"
    Set-Content -LiteralPath $runtime -Value 'changed'
    Refuses $preflight 'Changed guest PowerShell runtime'
    Set-Content -LiteralPath $runtime -Value 'fixture'
    # A single pair must enforce the same host and checkout as the full matrix.
    . "$work\lib\historical-host.ps1"
    $foreign = & $entry @params
    $other = $foreign.CheckRun
    $foreignPlan = Get-Content -LiteralPath "$other\inputs\plan.json" -Raw | ConvertFrom-Json
    $foreignPlan.HostName = 'other-' + [Environment]::MachineName
    $foreignPlan | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath "$other\inputs\plan.json"
    $otherPin = Get-HistoricalDigest "$other\inputs\plan.json"
    foreach ($case in $foreign.Cases) {
      New-HistoricalSandboxXml $other $case $otherPin | Set-Content -LiteralPath "$other\$case.wsb"
    }
    Refuses { & $entry -CheckRun $other -PlanSha256 $otherPin -VerifyInputsOnly } 'different host'
    $helper = "$work\lib\historical-msi.ps1"
    $bytes = [IO.File]::ReadAllBytes($helper)
    Add-Content -LiteralPath $helper -Value '# revised helper'
    Refuses $preflight 'SHA-256 mismatch'
    [IO.File]::WriteAllBytes($helper, $bytes)
    $config = "$root\Custom.wsb"
    $xml = Get-Content -LiteralPath $config -Raw
    $xml.Replace('<Networking>Disable','<Networking>Enable') | Set-Content -LiteralPath $config
    Refuses $preflight 'Changed Sandbox configuration'
    $xml | Set-Content -LiteralPath $config -NoNewline
    Refuses $verify 'Missing sandbox result'
    foreach ($case in $job.Cases) { $dir, $status, $detail = Write-GuestEvidence $job $case }
    Refuses $preflight 'Expected empty output'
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
    foreach ($field in 'Location','InstallDir','FromVersion','CandidateSha256','PreviousProductCode') {
      $bad = $detail.Clone()
      $bad[$field] = @()
      Write-Detail $bad
      Refuses $verify "string for evidence field $field"
    }
    $bad = $detail.Clone()
    $bad.SelectedFeatures = @($true,'TextInspector','FileMix')
    Write-Detail $bad
    Refuses $verify 'Incorrect MSI products or features'
    $bad = $detail.Clone()
    $bad.PreservedPluginState = $detail.PreservedPluginState + @{}
    $bad.PreservedPluginState.Remove('plugins.log')
    Write-Detail $bad
    Refuses $verify 'string for evidence field plugins.log'
    $detail.CleanupVerified = 'false'
    Write-Detail $detail
    Refuses $verify 'Incomplete upgrade'
    Add-Content -LiteralPath "$dir\repair.log" -Value 'changed'
    Refuses $verify 'SHA-256 mismatch'
    Add-Content -LiteralPath "$root\inputs\lib\historical-guest.ps1" -Value '# changed'
    Refuses $verify 'SHA-256 mismatch'
  `);
});
