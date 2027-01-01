# Reconcile the local suites. Test fixtures and package binaries have
# different purposes. Only the production runtime must match the payload.
. (Join-Path $PSScriptRoot 'pilot-evidence.ps1')
. (Join-Path $PSScriptRoot 'plugin-staging.ps1')

# Rebuild the reference stages from both pinned ZIPs. A previous PASS or
# a copy of the bundled menu manifests cannot qualify the plugin binaries.
function Read-CandidatePlugins([string] $Payload) {
    $data = & node "$PSScriptRoot/../check-plugin-archives.mjs" --payload $Payload
    if ($LASTEXITCODE) { throw "Offline plugin verification failed. $($data -join ' ')" }
    $proof = $data | ConvertFrom-Json
    if ($proof.status -cne 'PASS' -or $proof.archivesOnly -or !$proof.payloadRequested -or
        $proof.results.Count -ne 2 -or $proof.results[0].configuration -cne 'Debug' -or
        $proof.results[1].configuration -cne 'Release') { throw 'Incomplete plugin qualification.' }
    foreach ($row in $proof.results) {
        if ($row.status -cne 'PASS' -or !$row.stageVerified -or
            $row.payloadVerified -ne ($row.configuration -ceq 'Release') -or
            $row.receiptSha256 -cnotmatch '^[a-f0-9]{64}$') {
            throw "Incomplete plugin evidence for $($row.configuration)."
        }
    }
    $proof
}

function Assert-CandidatePlugins([string] $Payload, $Previous) {
    $current = Read-CandidatePlugins $Payload
    if (($current | ConvertTo-Json -Depth 4 -Compress) -cne ($Previous | ConvertTo-Json -Depth 4 -Compress)) {
        throw 'Plugin evidence changed during package verification.'
    }
}

function Assert-CandidateTransferFiles([string] $Results, $Proof) {
    if ((Get-QualificationHash (Join-Path $Results 'Report.json')) -cne $Proof.sha256.ToUpperInvariant() -or
        (Get-QualificationHash (Join-Path $Results 'transfers.trx')) -cne $Proof.ipc.trxSha256.ToUpperInvariant()) {
        throw 'The transfer validation files changed during verification.'
    }
}

function Read-CandidateTransfer([string] $Results) {
    $data = & node "$PSScriptRoot/../transfer-validation/candidate.mjs" $Results
    if ($LASTEXITCODE) { throw 'Expected core and IPC evidence from the current checkout.' }
    $proof = $data | ConvertFrom-Json
    Assert-CandidateTransferFiles $Results $proof
    $proof
}

# The pilot can run with manifests alone. If it did, match all four input
# files to the production payload, including the host's bundled approval list.
# Never open a path taken from a test report.
function Get-CandidateMenuInputs($Files, $Report, $Payload) {
    $inputs = @($Files | Where-Object { $_.path -match '^menu-manifests[\\/]' })
    if ($null -eq $Report) {
        if ($inputs.Count) { throw 'Unexpected staged menu manifests.' }
        return
    }
    if ($inputs.Count -ne ($script:BundledPluginIds.Count + 1) -or
        $Report.Manifests.Count -ne $script:BundledPluginIds.Count -or $null -eq $Payload) {
        throw 'Incomplete menu manifest comparison.'
    }
    $matched = [ordered]@{}
    foreach ($id in @('') + $script:BundledPluginIds) {
        $name = if ($id) { "$id\plugin.json" } else { $script:BundledListFileName }
        $staged = @($inputs | Where-Object path -CEQ "menu-manifests\$name")
        $key = "plugins\$name"
        if ($staged.Count -ne 1 -or !$Payload.ContainsKey($key) -or
            !(Test-PilotDigest $Payload[$key]) -or $staged[0].sha256 -isnot [string] -or
            $staged[0].sha256 -cne $Payload[$key].ToUpperInvariant()) {
            throw "Pilot and packaged menu inputs differ for $name."
        }
        if ($id) {
            $rows = @($Report.Manifests | Where-Object Id -CEQ $id)
            if ($rows.Count -ne 1 -or $rows[0].Sha256 -cne $Payload[$key]) {
                throw "The desktop did not report the packaged manifest for $id."
            }
        }
        $matched[$key] = $Payload[$key]
    }
    $matched
}

function Read-CandidatePilot([string] $Results, $Source, $Payload) {
    $path = Join-Path $Results 'pilot-evidence.json'
    $digest = Get-QualificationHash $path
    $proof = Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($proof -isnot [pscustomobject] -or $proof.schema -isnot [long] -or $proof.schema -ne 1 -or
        $proof.scope -isnot [string] -or $proof.scope -cne 'Local test fixtures only' -or
        $proof.releaseQualified -isnot [bool] -or $proof.releaseQualified -or
        $proof.modes -isnot [pscustomobject] -or $proof.reports -isnot [pscustomobject]) {
        throw 'Expected a local pilot evidence report.'
    }
    Assert-QualificationSource $Source $proof.source
    if ($proof.testHost -isnot [pscustomobject] -or $proof.files -isnot [array]) {
        throw 'Missing pilot test host or staged inventory.'
    }
    foreach ($name in 'SimpleFile.Tests.dll','SimpleFile.Core.dll','SimpleFile.Ipc.dll') {
        $hash = $proof.testHost.$name
        if ($hash -isnot [string] -or $hash -cnotmatch '\A[0-9A-F]{64}\z') {
            throw "Invalid pilot test host hash for $name."
        }
        if ($name -eq 'SimpleFile.Tests.dll') { continue }
        $copies = @($proof.files | Where-Object path -ieq $name)
        if ($copies.Count -ne 1 -or $copies[0].path -cne $name -or
            $copies[0].sha256 -isnot [string] -or $copies[0].sha256 -cne $hash) {
            throw "Pilot test host and launcher disagree for $name."
        }
    }
    $modes = $proof.modes
    foreach ($name in 'bridge','delta','desktopSmoke','msi','soak') {
        if ($modes.$name -isnot [bool] -or !$modes.$name) { throw "Missing required pilot option $name." }
    }
    if ($modes.maintenanceOnly -isnot [bool] -or $modes.maintenanceOnly -or
        $modes.soakRounds -isnot [long] -or $modes.soakRounds -lt 20 -or $modes.soakRounds -gt 120 -or
        $modes.soakRounds % 4 -or
        $modes.bridgePackages -isnot [bool] -or $modes.menuLoad -isnot [bool] -or
        $modes.menuManifests -isnot [bool] -or ($modes.menuManifests -and !$modes.menuLoad)) {
        throw 'Incompatible pilot options for the local candidate.'
    }

    # Derive every required file name from the runner contract. Never
    # interpret a path or command supplied by a saved report.
    $names = @(Get-PilotReportNames $Results $modes)
    $hashes = Get-PilotReportHashes $Results $names
    if (@($proof.reports.PSObject.Properties).Count -ne $hashes.Count) {
        throw 'Mismatched list of pilot reports.'
    }
    foreach ($name in $hashes.Keys) {
        if ($proof.reports.$name -isnot [string] -or $proof.reports.$name -cne $hashes[$name]) {
            throw "Changed pilot evidence: $name"
        }
    }
    if ($modes.bridgePackages) {
        $replayed = node "$PSScriptRoot/../inspect-bridge-package.mjs" --recheck $Results
        if ($LASTEXITCODE -or $replayed -cne 'true') { throw 'Invalid archived installer selections.' }
    } elseif ($null -ne $proof.bridgeSources -or ($proof.files.path -match '^bridge-sources[\\/]')) {
        throw 'Unexpected historical installer evidence.'
    }
    $trx = [xml](Get-Content -LiteralPath (Join-Path $Results 'pilot.trx') -Encoding UTF8 -Raw)
    $tests = Get-PilotTestSummary $trx $modes
    $computed = Read-PilotMeasurements $Results $modes $names
    foreach ($key in $computed.Keys) {
        if ((ConvertTo-Json -InputObject $computed[$key] -Depth 12 -Compress) -cne
            (ConvertTo-Json -InputObject $proof.$key -Depth 12 -Compress)) {
            throw "The pilot measurements differ for $key."
        }
    }
    if (($tests.counts | ConvertTo-Json -Compress) -cne ($proof.pilotTests | ConvertTo-Json -Compress) -or
        ($tests.scenarios | ConvertTo-Json -Compress) -cne ($proof.scenarios | ConvertTo-Json -Compress) -or
        (Get-QualificationHash $path) -cne $digest) {
        throw 'The saved pilot results disagree with the test run.'
    }
    $manifests = if ($modes.menuManifests) { $computed.menuLoad.manifests }
    $inputs = Get-CandidateMenuInputs $proof.files $manifests $Payload
    foreach ($name in $hashes.Keys) {
        if ((Get-QualificationHash (Join-Path $Results $name)) -cne $hashes[$name]) {
            throw "Pilot report changed during verification: $name"
        }
    }
    [ordered]@{ sha256=$digest; modes=$modes; tests=$tests.counts; scenarios=$tests.scenarios; menuInputs=$inputs
        loadImpact=$computed.loadImpact; loadSummary=$computed.combinedLoad.summary }
}

function Read-CandidateDelivery($Pilot, [string]$Results, [string]$Version,
    [string]$Portable, [string]$Plugins, [string]$Setup, [string]$Reconstruction) {
    if (!$Pilot.modes.bridgePackages) {
        if ($Reconstruction) { throw 'Reconstruction requires three verified bridge packages.' }
        return $null
    }
    $path = Join-Path $Results 'pilot-evidence.json'
    if ($Pilot.sha256 -cne (Get-QualificationHash $path)) { throw 'Changed predecessor evidence.' }
    $options = @()
    if ($Reconstruction) { $options = @('--reconstruction', $Reconstruction) }
    $raw = node "$PSScriptRoot/../compare-setup-delivery.mjs" $Version $Portable $Plugins $Setup $Results @options
    if ($LASTEXITCODE -or $Pilot.sha256 -cne (Get-QualificationHash $path)) { throw 'Could not reconcile Setup with its predecessors.' }
    $delivery = $raw | ConvertFrom-Json
    if ($Reconstruction -and ($delivery.format -ne 2 -or $delivery.releaseQualified -isnot [bool] -or
        $delivery.releaseQualified -or $delivery.reconstruction.candidate -cnotmatch '^[0-9a-f]{64}$' -or
        $delivery.reconstruction.index -cnotmatch '^[0-9a-f]{64}$' -or $delivery.reconstruction.key -cnotmatch '^[0-9a-f]{64}$')) {
        throw 'Missing or invalid Setup reconstruction evidence.'
    }
    if ($delivery.version -cne $Version -or $delivery.inventorySha256 -cne (Get-QualificationHash "$Setup\SumaFile.Setup.inventory.json").ToLowerInvariant() -or
        $delivery.selections.Count -ne 64 -or $delivery.predecessors.Count -ne 3) {
        throw 'Incomplete Setup delivery comparison.'
    }
    Write-Host 'Compared the signed Setup inventory with three predecessors across 64 component choices.'
    $delivery
}

function Read-CandidateRuns([string] $Background, [string] $Pilot, $Source, $Payload) {
    $file = Join-Path $Background 'background-evidence.json'
    $digest = Get-QualificationHash $file
    $production = Assert-BackgroundPackageResults $Background $Payload -PassThru
    Assert-QualificationSource $Source $production.source
    $pilotRun = Read-CandidatePilot $Pilot $Source $Payload
    if ($digest -cne (Get-QualificationHash $file)) { throw 'The background report changed during verification.' }
    [ordered]@{
        production=[ordered]@{ sha256=$digest; modes=$production.modes; tests=$production.tests; warnings=$production.warnings }
        pilot=$pilotRun
    }
}

# Extraction and startup checks can outlive the reports they started with.
# Replay the same readers to cover every input (including optional reports),
# then reject a different, internally consistent run with the same test counts.
function Assert-CandidateRunsUnchanged([string] $Background, [string] $Pilot, $Source, $Payload, $Runs) {
    $current = Read-CandidateRuns $Background $Pilot $Source $Payload
    foreach ($suite in 'production', 'pilot') {
        if ($current[$suite].sha256 -cne $Runs[$suite].sha256) {
            throw "The $suite evidence changed during package verification."
        }
    }
}
