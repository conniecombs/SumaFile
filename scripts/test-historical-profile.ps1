#requires -Version 7.6
# Rehearse a queue and history handoff using the two libraries from each
# verified portable release. No installed profile or installer is involved.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$WorkRoot,
    [Parameter(Mandatory)][string]$PreviousZip,
    [Parameter(Mandatory)][string]$PreviousSha256,
    [Parameter(Mandatory)][string]$CandidateZip,
    [Parameter(Mandatory)][string]$CandidateSha256,
    [switch]$CheckUpdater
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3
. "$PSScriptRoot\lib\historical-host.ps1"
. "$PSScriptRoot\lib\historical-common.ps1"

function Export-ProfileLibraries([string]$Path, [string]$Pin, [string]$Folder, [string[]]$Versions) {
    if ($Path -notmatch '^[a-z]:\\[^:]+\.zip$' -or [IO.Path]::GetFullPath($Path) -cne $Path) {
        throw "Expected an absolute local ZIP path: $Path"
    }
    Assert-HistoricalDirectory ([IO.Path]::GetDirectoryName($Path))
    Assert-HistoricalDigest $Path $Pin
    $zip = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        # Hold the archive open without write sharing across validation and
        # extraction. Never execute or extract anything else in the archive.
        Assert-HistoricalDigest $Path $Pin
        New-Item -ItemType Directory -Path $Folder | Out-Null
        $package = [ordered]@{ Sha256 = $Pin; Version = $null; Files = [ordered]@{} }
        foreach ($name in 'SimpleFile.Ipc.dll','SimpleFile.Core.dll') {
            $entries = @($zip.Entries | Where-Object FullName -EQ $name)
            if ($entries.Count -ne 1 -or $entries[0].FullName -cne $name -or
                ($entries[0].Length -lt 1 -or $entries[0].Length -gt 32MB)) {
                throw "Expected one ordinary library for $name."
            }
            $file = Join-Path $Folder $name
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entries[0], $file, $false)
            $assembly = [Reflection.AssemblyName]::GetAssemblyName($file)
            $version = $assembly.Version.ToString(3)
            if ($assembly.Name + '.dll' -cne $name -or $version -cnotin $Versions -or
                ($package.Version -and $package.Version -cne $version)) {
                throw "Unexpected assembly identity for $name in $Path."
            }
            $package.Version = $version
            $package.Files[$name] = Get-HistoricalDigest $file
        }
        $package
    } finally { $zip.Dispose() }
}

if (!$IsWindows -or ![Environment]::Is64BitProcess) { throw 'Use 64-bit PowerShell on Windows.' }
Assert-HistoricalDirectory $WorkRoot
$run = Join-Path $WorkRoot ('profile-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $run, "$run\data", "$run\tmp" | Out-Null
$previous = Export-ProfileLibraries $PreviousZip $PreviousSha256 "$run\previous" @('0.8.0','0.8.2','0.8.5')
$candidate = Export-ProfileLibraries $CandidateZip $CandidateSha256 "$run\candidate" @('0.8.6')
$plan = [ordered]@{ Previous = $previous; Candidate = $candidate; CheckUpdater = [bool]$CheckUpdater }
$plan | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath "$run\plan.json"

$worker = Join-Path $PSScriptRoot 'lib\historical-profile-worker.ps1'
$pin = Get-HistoricalDigest "$run\plan.json"
foreach ($phase in 'Seed','Handoff','PreviousRead','Restart1','Restart2') {
    & "$PSHOME\pwsh.exe" -NoProfile -NonInteractive -File $worker -Run $run -Phase $phase -PlanSha256 $pin
    if ($LASTEXITCODE) { throw "Profile $phase failed. Inspect $run." }
}

Assert-HistoricalDigest "$run\plan.json" $pin
$states = [ordered]@{
    Seed = 'Paused'; CandidateBlocked = 'Blocked'; Handoff = 'Interrupted'
    PreviousBlocked = 'Blocked'; PreviousRead = 'Interrupted'; Restart1 = 'Interrupted'; Restart2 = 'Interrupted'
}
$rows = [ordered]@{}
foreach ($phase in $states.Keys) {
    $row = Get-Content -LiteralPath "$run\$phase.json" -Raw | ConvertFrom-Json -NoEnumerate
    Assert-HistoricalTextFields $row @('Phase','Ticket','Version','State','QueueSha256','JournalSha256','LegacyMove','Updater')
    $role = if ($phase -in 'Seed','PreviousBlocked','PreviousRead') { $previous } else { $candidate }
    $expected = if (!$CheckUpdater -or $role.Version -cne $candidate.Version) { 'Not tested' }
        elseif ($phase -eq 'CandidateBlocked') { 'Blocked' } else { 'Readable' }
    if ($row.Updater -cne $expected) { throw "Unexpected updater result for $phase." }
    if ($row.Phase -cne $phase -or $row.Version -cne $role.Version -or $row.State -cne $states[$phase]) {
        throw "Unexpected reader or state for $phase."
    }
    $rows[$phase] = $row
}
if ($rows.Seed.QueueSha256 -ceq $rows.Handoff.QueueSha256) { throw 'Missing candidate queue write.' }
foreach ($phase in $states.Keys) {
    $expected = if ($phase -in 'Seed','CandidateBlocked') { $rows.Seed } else { $rows.Handoff }
    $row = $rows[$phase]
    if ($row.Ticket -cne $rows.Seed.Ticket -or $row.JournalSha256 -cne $rows.Seed.JournalSha256 -or
        $row.QueueSha256 -cne $expected.QueueSha256) {
        throw "Unexpected ticket, queue or history change during $phase."
    }
}
[ordered]@{
    Packages = $plan; Phases = @($rows.Values)
    LegacyMove = $rows.Handoff.LegacyMove
    Scope = 'Portable queue and operation journal only'
} | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath "$run\profile-evidence.json"
[pscustomobject]@{ Status = 'Passed'; From = $previous.Version; To = $candidate.Version; Directory = $run }
