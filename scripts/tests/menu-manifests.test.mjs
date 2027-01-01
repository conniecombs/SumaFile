import assert from 'node:assert/strict';
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { missing, pwsh } from './powershell-fixture.mjs';

test('menu staging copies only manifests and binds visits to actual command declarations', {
  skip: missing || (process.platform !== 'win32' && 'Requires a fixed Windows drive'),
}, t => {
  const root = mkdtempSync(join(tmpdir(), 'menu-inputs-'));
  t.after(() => rmSync(root, { recursive: true, force: true }));
  const check = pwsh(['-Command', String.raw`
    $ErrorActionPreference = 'Stop'
    Set-StrictMode -Version 3
    . ./scripts/lib/pilot-menu-manifests.ps1
    function Reject([scriptblock] $Action) {
        try { & $Action } catch { return }
        throw 'Accepted inconsistent menu input.'
    }
    $source = Join-Path $env:MENU_TEST 'plugins'
    $stage = Join-Path $env:MENU_TEST 'stage'
    $versions = (Get-Content ./plugins.lock.json -Raw | ConvertFrom-Json).versions
    $rows = @(foreach ($id in $script:BundledPluginIds) {
        $folder = New-Item -ItemType Directory -Path "$source\$id" -Force
        $commands = @{}
        if ($id -ne 'com.sumafile.sevenzip') { $commands.commands = @(@{ id='sample' }) }
        $manifest = "$folder\plugin.json"
        @{id=$id; version=$versions.$id; contributions=$commands} | ConvertTo-Json -Depth 6 |
            Set-Content -LiteralPath $manifest
        Set-Content -LiteralPath "$folder\backend.exe" -Value 'never copy'
        @{ Id=$id; Version=$versions.$id; Sha256=Get-PluginStagingSha256 $manifest; Commands=$commands.Count }
    })
    $items = @($rows | ForEach-Object { @{ id=$_.Id; manifestSha256=$_.Sha256 } })
    @{plugins=$items} | ConvertTo-Json -Depth 4 | Set-Content "$source\bundled.json"
    $report = @{ Manifests=$rows; RetiredCommand='plugin:com.sumafile.git:sample' }
    Copy-PilotMenuManifests $source $stage
    if (@(Get-ChildItem $stage -File -Recurse).Count -ne 4) { throw 'Unexpected executable input' }
    Assert-PilotMenuManifests $stage $report
    $report.RetiredCommand='plugin:com.sumafile.git:missing'
    Reject { Assert-PilotMenuManifests $stage $report }
    $report.RetiredCommand='plugin:com.sumafile.git:sample'
    $rows[0].Commands++
    Reject { Assert-PilotMenuManifests $stage $report }
    $rows[0].Commands--
    Add-Content "$source\com.sumafile.git\plugin.json" ' '
    Reject { Copy-PilotMenuManifests $source (Join-Path $env:MENU_TEST 'changed') }
    Reject { Copy-PilotMenuManifests 'relative' $stage }
    Reject { Copy-PilotMenuManifests $source $stage }
    Assert-PilotMenuManifests $stage $report
  `], { env: { ...process.env, MENU_TEST: root } });
  assert.equal(check.status, 0, check.stdout + check.stderr);
});
