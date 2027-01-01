import assert from 'node:assert/strict';
import test from 'node:test';
import { missing, pwsh } from './powershell-fixture.mjs';

test('candidate delivery requires verified predecessors and binds optional reconstruction', { skip: missing }, () => {
  const run = pwsh(['-Command', String.raw`
    Set-StrictMode -Version 3
    $ErrorActionPreference = 'Stop'
    . ./scripts/lib/candidate-evidence.ps1
    function Get-QualificationHash($path) { return 'a'*64 }
    $pilot = @{ modes=@{ bridgePackages=$false }; sha256='a'*64 }
    $inputs = @($pilot,'pilot results','1.2.3','payload','plugins','setup')
    if ($null -ne (Read-CandidateDelivery @inputs)) { throw 'Expected no bridge comparison.' }
    try { Read-CandidateDelivery @inputs 'measured trees'; throw 'Accepted missing predecessors.' }
    catch { if (!$_.Exception.Message.StartsWith('Reconstruction requires')) { throw } }
    $pilot.modes.bridgePackages = $true
    $report = @{ version='1.2.3'; inventorySha256='a'*64; selections=@(1..64); predecessors=@(1..3); format=1 }
    function node {
      if ($args[0] -notlike '*compare-setup-delivery.mjs' -or $args[5] -cne 'pilot results' -or
          ($args.Count -ne 6 -and ($args.Count -ne 8 -or $args[6] -cne '--reconstruction' -or
            $args[7] -cne 'measured trees'))) { throw 'Incorrect comparison arguments.' }
      $script:LASTEXITCODE = 0
      $report | ConvertTo-Json -Depth 4 -Compress
    }
    if ((Read-CandidateDelivery @inputs).format -ne 1) { throw 'Expected the whole-file comparison.' }
    try { Read-CandidateDelivery @inputs 'measured trees'; throw 'Accepted a downgrade.' }
    catch { if (!$_.Exception.Message.StartsWith('Missing or invalid')) { throw } }
    $report.format=2
    $report.releaseQualified=$false
    $report.reconstruction=@{ candidate='b'*64; index='c'*64; key='d'*64 }
    $comparison = Read-CandidateDelivery @inputs 'measured trees'
    if ($comparison.reconstruction.index -cne 'c'*64) { throw 'Missing reconstruction result.' }
    $report.releaseQualified=$true
    try { Read-CandidateDelivery @inputs 'measured trees'; throw 'Accepted a promoted rehearsal.' }
    catch { if (!$_.Exception.Message.StartsWith('Missing or invalid')) { throw } }
    Write-Output 'rehearsal limits verified'
  `]);
  assert.equal(run.status, 0, run.stderr);
  assert.match(run.stdout.trim(), /rehearsal limits verified$/u);
});

test('candidate requires both staged archives and a stable packaged Release comparison', { skip: missing }, () => {
  const run = pwsh(['-Command', String.raw`
    Set-StrictMode -Version 3
    $ErrorActionPreference = 'Stop'
    . ./scripts/lib/candidate-evidence.ps1
    $code = 0
    $debug = @{ configuration='Debug'; status='PASS'; receiptSha256='b'*64; stageVerified=$true; payloadVerified=$false }
    $release = @{ configuration='Release'; status='PASS'; receiptSha256='a'*64; stageVerified=$true; payloadVerified=$true }
    $report = @{ status='PASS'; archivesOnly=$false; payloadRequested=$true; results=@($debug,$release) }
    function node {
        if ($args.Count -ne 3 -or $args[0] -notlike '*check-plugin-archives.mjs' -or
            $args[1] -cne '--payload' -or $args[2] -cne 'test payload') { throw 'Expected live package check.' }
        $script:LASTEXITCODE = $code
        $report | ConvertTo-Json -Depth 4
    }
    $original = Read-CandidatePlugins 'test payload'
    Assert-CandidatePlugins 'test payload' $original
    function Assert-RejectedEvidence([string] $message) {
        try { Assert-CandidatePlugins 'test payload' $original }
        catch { if ($_.Exception.Message.StartsWith($message)) { return }; throw }
        throw "Accepted unexpected evidence for $message"
    }
    $code = 1
    Assert-RejectedEvidence 'Offline plugin verification failed'
    $code = 0
    $report.results = @($release)
    Assert-RejectedEvidence 'Incomplete plugin qualification'
    $report.results = @($debug,$release)
    $debug.stageVerified = $false
    Assert-RejectedEvidence 'Incomplete plugin evidence for Debug'
    $debug.stageVerified = $true
    $release.payloadVerified = $false
    Assert-RejectedEvidence 'Incomplete plugin evidence for Release'
    $release.payloadVerified = $true
    $release.receiptSha256 = 'c'*64
    Assert-RejectedEvidence 'Plugin evidence changed'
  `]);
  assert.equal(run.status, 0, run.stderr);
});
