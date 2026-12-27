#requires -Version 7.6
# Checks against the packaged reader, with no access to a live profile.
function Assert-HistoricalCopy($Ticket, $Saved, [string[]]$Sources, [string]$Destination, [string]$Expected) {
    $id = [guid]::ParseExact($Saved.Id, 'N')
    $header = $Ticket.Header
    if ($header.State.ToString() -cne $Expected -or $header.Id -ne $id -or
        $header.Created.ToUnixTimeMilliseconds() -ne $Saved.Created -or $header.Count -ne $Sources.Count -or
        $header.FirstSource -cne $Sources[0] -or $header.Destination -cne $Destination -or
        $header.Move -or $header.Exact -or $null -ne $header.Policy) { throw 'Changed pending job.' }
    $items = $Ticket.ReadItems(0, $null, [Threading.CancellationToken]::None)
    if ($items.Length -ne $Sources.Count) { throw 'Incomplete pending copy.' }
    for ($i = 0; $i -lt $Sources.Length; $i++) {
        $target = Join-Path $Destination ([IO.Path]::GetFileName($Sources[$i]))
        if ($items[$i].Source -cne $Sources[$i] -or $items[$i].Destination -cne $target -or
            $items[$i].Action -cne 'error') { throw "Changed pending item $i." }
    }
}

# Only 0.8.0 in this matrix persisted destination review holds. A move
# in that state might already have removed a source. Never replay it.
function New-HistoricalMoveHold([string]$Folder, [string[]]$Sources, [string]$Destination) {
    $store = [SimpleFile.Core.TransferQueueStore]::new($Folder)
    $ticket = $store.Reserve($Sources, $Destination, $true, $null)
    try {
        $ticket.Mark([SimpleFile.Core.SavedTransferState]::Review, $null)
        $id = $ticket.Header.Id.ToString('N')
        [ordered]@{ Id = $id; Sha256 = Get-HistoricalDigest "$Folder\transfer-queue\$id.queue" }
    } finally { $ticket.Dispose() }
}

function Assert-HistoricalMoveHold([string]$Folder, $Saved) {
    $store = [SimpleFile.Core.TransferQueueStore]::new($Folder)
    $rows = $store.Available()
    $id = [guid]::ParseExact($Saved.Id, 'N')
    if ($rows.Count -ne 1 -or $rows[0].Id -ne $id -or !$rows[0].Move -or
        $rows[0].State.ToString() -cne 'Review' -or $rows[0].CanResume) {
        throw 'The candidate did not preserve the legacy move hold.'
    }
    $ticket = $store.Claim($id, $rows[0])
    try {
        try {
            $ticket.Mark([SimpleFile.Core.SavedTransferState]::Running, $null)
            throw 'The candidate accepted replay of a legacy move.'
        } catch {
            $cause = $_.Exception.GetBaseException()
            if ($cause -isnot [IO.IOException] -or $cause.Message -notlike '*cannot be replayed*') { throw }
        }
    } finally { $ticket.Dispose() }
    Assert-HistoricalDigest "$Folder\transfer-queue\$($id.ToString('N')).queue" $Saved.Sha256
}
