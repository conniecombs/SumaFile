import assert from 'node:assert/strict';
import test from 'node:test';
import { missing, pwsh } from './powershell-fixture.mjs';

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
