#requires -Version 7.6
# A fresh process for each reader. The owner waits for its competing reader
# while holding the real ticket lease, so contention never depends on timing.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Run,
    [Parameter(Mandatory)][string]$PlanSha256,
    [Parameter(Mandatory)][ValidateSet('Seed','CandidateBlocked','Handoff','PreviousBlocked','PreviousRead','Restart1','Restart2')]
    [string]$Phase
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3
. "$PSScriptRoot\historical-common.ps1"
. "$PSScriptRoot\historical-host.ps1"
. "$PSScriptRoot\historical-history.ps1"
. "$PSScriptRoot\historical-queue.ps1"

if ([IO.Path]::GetFileName($Run) -cnotmatch '^profile-[a-f0-9]{32}$') { throw 'Unexpected profile test directory.' }
$data = Join-Path $Run 'data'
$role = if ($Phase -in 'Seed','PreviousBlocked','PreviousRead') { 'Previous' } else { 'Candidate' }
foreach ($dir in $data, "$Run\tmp", "$Run\$role") { Assert-HistoricalDirectory $dir }
$env:TEMP = $env:TMP = "$Run\tmp"
$env:SIMPLEFILE_APP_DATA_DIR = $data
$env:SIMPLEFILE_METADATA_DB = "$data\metadata.db"
Assert-HistoricalDigest "$Run\plan.json" $PlanSha256
$plan = Get-Content -LiteralPath "$Run\plan.json" -Raw | ConvertFrom-Json
$package = $plan.$role
foreach ($name in 'SimpleFile.Ipc.dll','SimpleFile.Core.dll') {
    $path = Join-Path "$Run\$role" $name
    Assert-HistoricalDigest $path $package.Files.$name
    $assembly = [Reflection.Assembly]::LoadFrom($path)
    if ($assembly.Location -ine $path -or $assembly.GetName().Version.ToString(3) -cne $package.Version) {
        throw "Loaded unexpected library $name."
    }
}

$store = [SimpleFile.Core.TransferQueueStore]::new($data)
$sources = [string[]]@("$data\source\one.txt", "$data\source\two files.txt")
$destination = "$data\pending"
$ticket = $null
try {
    if ($Phase -eq 'Seed') {
        if (Get-ChildItem -LiteralPath $data -Force) { throw 'Expected an empty profile.' }
        $historyId = New-HistoricalHistory -Profile $data
        New-Item -ItemType Directory -Path "$data\source",$destination | Out-Null
        foreach ($source in $sources) { [IO.File]::WriteAllText($source, $source) }
        $ticket = $store.Reserve($sources, $destination, $false, $null)
        $ticket.Mark([SimpleFile.Core.SavedTransferState]::Paused, $null)
        [ordered]@{
            Id = $ticket.Header.Id.ToString('N'); Created = $ticket.Header.Created.ToUnixTimeMilliseconds()
            History = $historyId
            MoveHold = if ($package.Version -eq '0.8.0') {
                New-HistoricalMoveHold "$data\review" $sources $destination
            }
        } | ConvertTo-Json | Set-Content -LiteralPath "$Run\ticket.json"
    }
    $saved = Get-Content -LiteralPath "$Run\ticket.json" -Raw | ConvertFrom-Json
    $id = [guid]::ParseExact($saved.Id, 'N')
    $queueFile = "$data\transfer-queue\$($id.ToString('N')).queue"
    $busy = $Phase -in 'CandidateBlocked','PreviousBlocked'
    $updater = 'Not tested'
    if ($role -eq 'Candidate' -and $plan.CheckUpdater) {
        $before = Get-HistoricalDigest $queueFile
        try {
            $check = [SimpleFile.Core.UpdateInstallGuard]::VerifySavedTransfersAsync([Threading.CancellationToken]::None)
            $check.GetAwaiter().GetResult() | Out-Null
            if ($busy) { throw 'Setup accepted a live job.' }
            $updater = 'Readable'
        } catch {
            $cause = $_.Exception.GetBaseException()
            if (!$busy -or $cause -isnot [ComponentModel.Win32Exception] -or $cause.NativeErrorCode -notin 32,5) { throw }
            $updater = 'Blocked'
        }
        Assert-HistoricalDigest $queueFile $before
    }
    if ($busy) {
        if ($store.Available().Count) { throw 'A competing reader offered a live job.' }
        try {
            $ticket = $store.Claim($id, $null)
            throw 'A competing reader acquired the live lease.'
        } catch {
            $cause = $_.Exception.GetBaseException()
            if (($cause.HResult -band 0xffff) -notin 32,5 -or
                ($cause -isnot [IO.IOException] -and $cause -isnot [UnauthorizedAccessException])) { throw }
        }
        $observed = 'Blocked'
    } else {
        if (!$ticket) {
            $jobs = $store.Available()
            if ($jobs.Count -ne 1 -or $jobs[0].Id -ne $id) { throw 'Missing or duplicate pending job.' }
            $ticket = $store.Claim($id, $jobs[0])
        }
        $expected = if ($Phase -in 'Seed','Handoff') { 'Paused' } else { 'Interrupted' }
        Assert-HistoricalCopy $ticket $saved $sources $destination $expected
        if ($Phase -eq 'Handoff') {
            $ticket.Mark([SimpleFile.Core.SavedTransferState]::Interrupted, $null)
        }
        $observed = $ticket.Header.State.ToString()
        if ($Phase -in 'Seed','Handoff') {
            $probe = if ($Phase -eq 'Seed') { 'CandidateBlocked' } else { 'PreviousBlocked' }
            & "$PSHOME\pwsh.exe" -NoProfile -NonInteractive -File $PSCommandPath -Run $Run -Phase $probe -PlanSha256 $PlanSha256
            if ($LASTEXITCODE) { throw "Lease check failed for $probe." }
        }
    }
    $legacyMove = 'Not applicable'
    if ($plan.Previous.Version -eq '0.8.0' -and $role -eq 'Candidate') {
        Assert-HistoricalMoveHold "$data\review" $saved.MoveHold
        $legacyMove = 'Replay refused'
    }
    Assert-HistoricalHistory -Profile $data -Id $saved.History
    foreach ($source in $sources) {
        if ([IO.File]::ReadAllText($source) -cne $source) { throw 'Pending source changed.' }
    }
    if ((Get-ChildItem -LiteralPath $destination -Force) -or
        @(Get-ChildItem -LiteralPath "$data\transfer-queue" -File -Filter '*.queue').Count -ne 1) {
        throw 'Unexpected output or queue records.'
    }
    [ordered]@{
        Phase = $Phase; Version = $package.Version; Process = $PID; Ticket = $saved.Id
        State = $observed; LegacyMove = $legacyMove; Updater = $updater; QueueSha256 = Get-HistoricalDigest $queueFile
        JournalSha256 = Get-HistoricalDigest "$data\operations.jsonl"
    } | ConvertTo-Json | Out-File -LiteralPath "$Run\$Phase.json" -NoClobber
} finally {
    if ($ticket) { $ticket.Dispose() }
}
