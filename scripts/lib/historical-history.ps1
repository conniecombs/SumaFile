#requires -Version 7.6
# The worker loads one packaged Core and IPC pair and supplies a disposable profile.
function New-HistoricalHistory {
    param([Parameter(Mandatory)][ValidatePattern('^[A-Za-z]:\\[^:]+$')][string]$Profile)
    $ErrorActionPreference = 'Stop'
    $path = Join-Path $Profile 'operations.jsonl'
    $root = Join-Path $Profile 'completed'
    foreach ($item in $path, "$path.1", $root) {
        if (Test-Path -LiteralPath $item) { throw "Expected a fresh history fixture at $item." }
    }
    $source = "$root\source\example.txt"
    $destination = "$root\destination"
    New-Item -ItemType Directory -Path "$root\source", $destination | Out-Null
    $id = [guid]::NewGuid().ToString('N')
    [IO.File]::WriteAllBytes($source, [Text.Encoding]::UTF8.GetBytes("Completed copy $id"))
    $journal = [SimpleFile.Core.OperationJournal]::new($path, [SimpleFile.Core.OperationJournal]::DefaultMaxBytes)
    $journal.Started('copy', $id, [string[]]@($source), $destination, $null)
    [IO.File]::Copy($source, "$destination\example.txt", $false)
    $journal.Completed('copy', $id, $null)
    Assert-HistoricalHistory -Profile $Profile -Id $id
    $id
}

function Assert-HistoricalHistory {
    param(
        [Parameter(Mandatory)][ValidatePattern('^[A-Za-z]:\\[^:]+$')][string]$Profile,
        [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{32}$')][string]$Id
    )
    $ErrorActionPreference = 'Stop'
    $path = Join-Path $Profile 'operations.jsonl'
    $source = Join-Path $Profile 'completed\source\example.txt'
    $destination = Join-Path $Profile 'completed\destination'
    $expected = [Convert]::ToHexString([Text.Encoding]::UTF8.GetBytes("Completed copy $Id"))
    foreach ($file in $source, "$destination\example.txt") {
        if ([Convert]::ToHexString([IO.File]::ReadAllBytes($file)) -cne $expected) { throw "Changed copy bytes at $file." }
    }
    # The journal tolerates malformed lines. Require both original records and a single merged history row.
    $journal = [SimpleFile.Core.OperationJournal]::new($path, [SimpleFile.Core.OperationJournal]::DefaultMaxBytes)
    $entries = $journal.ReadEntries()
    if ((Test-Path -LiteralPath "$path.1") -or [IO.File]::ReadAllLines($path).Length -ne 2 -or $entries.Count -ne 2 -or
        $entries[0].State -cne 'started' -or $entries[1].State -cne 'completed' -or
        $entries[0].OperationId -cne $Id -or $entries[1].OperationId -cne $Id -or
        $entries[0].OperationType -cne 'copy' -or $entries[1].OperationType -cne 'copy') {
        throw "Expected one start and one completion for $Id."
    }
    $rows = [SimpleFile.Core.OperationHistory]::Load($journal, [SimpleFile.Core.OperationRecord[]]@())
    if ($rows.Count -ne 1 -or $rows[0].Session -or $rows[0].Detail.State -cne 'completed') { throw 'Invalid saved history.' }
    $record = $rows[0].Record
    if ($record.Id -cne $Id -or $record.Kind -cne 'copy' -or $record.Status -cne 'completed' -or
        $record.Sources.Length -ne 1 -or $record.Sources[0] -cne $source -or $record.Destination -cne $destination) {
        throw "Changed completed copy in history for $Id."
    }
}
