# Compare signed Setup deliveries

Use this offline check to compare a signed Setup target with all three
[archived bridge inputs](MANAGED_UPDATE_PILOT.md#historical-setup-inputs).
It checks all 64 component choices directly against each predecessor.
No installer runs and the check cannot authorize activation.

## Required inputs

Use a single release build and a trusted publisher public key in
`SIMPLEFILE_UPDATER_PUBLIC_KEY`. From PowerShell 7 at the repository root,
supply the following local paths.

- `$version` is the signed target version.
- `$portable` is the extracted portable payload.
- `$extraPlugins` is the Setup-only plugin directory containing the second
  `bundled.json` and the three plugin subdirectories.
- `$setup` contains the extracted `SumaFile.Setup.inventory.json` and its
  detached signature.
- `$bridgeResults` contains `pilot-evidence.json` and the three matching
  bridge reports. Keep the original package verification evidence too.

```powershell
$inputs = @($version, $portable, $extraPlugins, $setup, $bridgeResults)
node scripts/compare-setup-delivery.mjs @inputs
```

The format 1 report gives uncompressed bytes for full fallback (`full`),
unchanged files (`identical`) and changed or new files (`wholeFile`).
It needs no delta worker or reconstruction run.

## Add measured whole and delta costs

For the [seven-tree reconstruction](MANAGED_UPDATE_PILOT.md#reconstruct-the-extracted-distributions),
use copies of the complete application payloads in order, oldest first
(0.8.0, 0.8.2, 0.8.5, then the candidate). Include every available plugin.
The measurement trees must contain just the archived application files
or the exact files listed in the signed target. Keep extractor helpers,
the generated uninstaller, the inventory and its signature outside these
trees. Preserve all original installer artifacts.

With all seven output trees and their bodies still present, use the
measurement directory containing `measurements.json`.

```powershell
node scripts/compare-setup-delivery.mjs @inputs --reconstruction $measurementDirectory
```

To include the result in the [candidate report](UPDATE_CANDIDATE_CHECKLIST.md#cross-check-the-local-runs),
add `-ReconstructionResults $measurementDirectory` to the package check.
The verifier requires the three verified bridge inputs and the signed
Setup inventory. Missing measurements, an older whole-file-only report
or a mismatched inventory stop the check.

Format 2 verifies the rehearsal signature, all bodies and restored trees,
then checks exact paths, lengths and hashes against the signed target and
ordered source catalogs. Each selection gains `fullCost` for full fallback.
Compare `wholeCost` with `selectedCost` in each direct result to see the
modeled savings from accepted patches. `attempted` and `chosen` count
patches tried and selected for that subset.

These are projections from four complete file sets. They exclude shared
delivery overhead and network traffic. The rehearsal key authenticates
no publisher. Only the Setup inventory uses the publisher public key.
The check does not test 192 individual installs or ship a decoder.
The report keeps `releaseQualified` false.
