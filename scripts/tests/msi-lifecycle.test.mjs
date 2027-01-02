// Exercise the installer guards without launching Windows Installer or using HKCU.
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { mkdirSync, realpathSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

function check(t, body) {
  // Node can inherit an 8.3 alias. Give the fixture and .NET's GetTempPath the same parent.
  const temp = realpathSync.native(tmpdir());
  const folder = join(temp, 'sumafile-msi-lifecycle-' + randomUUID().replaceAll('-', ''));
  mkdirSync(folder);
  t.after(() => rmSync(folder, { recursive: true, force: true }));
  const run = spawnSync('pwsh', ['-NoProfile', '-NonInteractive', '-Command', `
    $ErrorActionPreference = 'Stop'
    Set-StrictMode -Version 3
    . ./scripts/lib/plugin-staging.ps1
    . ./scripts/lib/msi-feature-state.ps1
    . ./scripts/lib/msi-lifecycle.ps1
    $work = $env:SF_LIFECYCLE_TEST
    function Expect-Rejection([scriptblock]$Action, [string]$Reason) {
      try { & $Action } catch {
        if ($_.Exception.Message -like "*$Reason*") { return }
        throw
      }
      throw "Missing refusal for $Reason"
    }
    ${body}
  `], {
    cwd: fileURLToPath(new URL('../..', import.meta.url)),
    env: { ...process.env, TEMP: temp, TMP: temp, SF_LIFECYCLE_TEST: folder },
    encoding: 'utf8', windowsHide: true, timeout: 20000,
  });
  assert.ifError(run.error);
  assert.equal(run.status, 0, run.stdout + run.stderr);
}

const windows = { skip: process.platform !== 'win32' && 'Windows Installer guards' };

test('MSI maintenance needs one matching product, remembered folder and test root', windows, t => {
  check(t, String.raw`
    $folder = (New-Item -ItemType Directory -Path "$work\SumaFile Custom").FullName
    $remembered = "$folder\"
    $owners = @('one')
    function Get-ItemProperty { [pscustomobject]@{InstallDir=$remembered} }
    function Get-MsiRelatedProductCodes { $owners }
    function Test-MsiProductRegistered { $true }
    Assert-LifecycleOwner $work 'one'
    Expect-Rejection { Assert-LifecycleOwner $folder 'one' } 'Unexpected MSI test root'
    Expect-Rejection { Assert-LifecycleOwner $work 'two' } 'disposable MSI owner'
    $owners = @('one','two')
    Expect-Rejection { Assert-LifecycleOwner $work 'one' } 'disposable MSI owner'
    $owners = @('one')
    $remembered = "$work\other\"
    Expect-Rejection { Assert-LifecycleOwner $work 'one' } 'disposable MSI owner'
    $foreign = @([pscustomobject]@{KeyName='Other'})
    Expect-Rejection { Get-LifecycleNeighbor $foreign -InstallerOnly } 'existing per-user'
  `);
});

test('MSI inventory accepts five historical features without weakening current feature checks', windows, t => {
  check(t, String.raw`
    $legacy = @('SevenZip','Remote','Git','TextInspector','FileMix')
    $registered = @{
      MainFeature = 3; SevenZip = 3; Remote = 2; Git = 2
      TextInspector = 2; FileMix = 2; IntelligentAutoTagger = -1
    }
    function Get-MsiFeatureStates($ProductCode, $Features) { $registered }
    foreach ($root in 'payload','installed') {
      $plugins = "$work\$root\plugins"
      New-Item -ItemType Directory -Path "$plugins\.sumafile-setup", "$plugins\com.sumafile.sevenzip" -Force | Out-Null
      Set-Content -LiteralPath "$plugins\bundled.json", "$plugins\.sumafile-setup\bundled.json" -Value '[]'
      Set-Content -LiteralPath "$plugins\com.sumafile.sevenzip\plugin.json" -Value '{}'
    }
    $case = @{
      ProductCode = 'old'; InstallDir = "$work\installed"; PayloadDir = "$work\payload"
      SetupPluginsDir = "$work\payload\plugins\.sumafile-setup"; SelectedFeatures = @('SevenZip')
    }
    Assert-MsiFeatureSelection @case -AvailableFeatures $legacy
    Expect-Rejection { Assert-MsiFeatureSelection @case } 'IntelligentAutoTagger has state -1'
    Expect-Rejection { Assert-MsiFeatureSelection @case -AvailableFeatures ($legacy + 'Other') } 'Invalid MSI feature inventory'
    Expect-Rejection { Assert-MsiFeatureSelection @case -AvailableFeatures ($legacy + 'Git') } 'Invalid MSI feature inventory'
    $case.SelectedFeatures = @('IntelligentAutoTagger')
    Expect-Rejection { Assert-MsiFeatureSelection @case -AvailableFeatures $legacy } 'Unknown optional MSI feature'
    $case.SelectedFeatures = @('SevenZip','FileMix')
    Expect-Rejection { Assert-MsiFeatureSelection @case -AvailableFeatures $legacy } 'FileMix has state 2'
  `);
});

test('MSI test harvest isolates both inputs and rejects shared component identities', windows, t => {
  check(t, String.raw`
    New-Item -ItemType Directory -Path "$work\setup-plugins" | Out-Null
    $files = 'harvested.wxs','setup-plugins.wxs'
    $source = @{}
    foreach ($file in $files) {
      $id = [guid]::NewGuid().ToString('B')
      $source[$file] = '<Wix xmlns="http://schemas.microsoft.com/wix/2006/wi"><Component Guid="' + $id + '"/></Wix>'
      [IO.File]::WriteAllText("$work\$file", $source[$file])
    }
    New-LifecycleHarvest $work "$work\fresh"
    foreach ($file in $files) {
      if ([IO.File]::ReadAllText("$work\$file") -cne $source[$file]) { throw 'Changed release harvest' }
      $id = ([xml](Get-Content -LiteralPath "$work\fresh\$file" -Raw)).Wix.Component.Guid
      if (![guid]::Parse($id) -or $source[$file].Contains($id)) { throw 'Shared component identity' }
    }
    [IO.File]::WriteAllText("$work\setup-plugins.wxs", $source['harvested.wxs'])
    Expect-Rejection { New-LifecycleHarvest $work "$work\duplicate" } 'Invalid component GUID'
  `);
});
