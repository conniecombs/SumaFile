#requires -Version 7
# Entry point for the Windows Sandbox logon command only. Both installer
# helpers repeat this check before making any changes to the guest.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Case,
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{64}$')][string]$PlanSha256
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3

function Assert-HistoricalGuest {
    $account = [Security.Principal.WindowsIdentity]::GetCurrent().Name
    if ($PSScriptRoot -ine 'C:\SumaIn\lib' -or $account -notmatch '\\WDAGUtilityAccount$' -or
        (Get-CimInstance Win32_ComputerSystem).Model -ne 'Virtual Machine' -or
        !(Test-Path -LiteralPath 'C:\SumaOut' -PathType Container)) {
        throw 'Run only in the generated offline Windows Sandbox.'
    }
    foreach ($adapter in [Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces()) {
        if ($adapter.NetworkInterfaceType -ne 'Loopback' -and $adapter.OperationalStatus -eq 'Up') {
            throw 'The sandbox must be offline.'
        }
    }
}

Assert-HistoricalGuest
$inputs = 'C:\SumaIn'
$output = 'C:\SumaOut'
if (Get-ChildItem -LiteralPath $output -Force) { throw 'A fresh case output folder is required.' }
$local = 'C:\SumaTest'
$work = "$local\work"
$evidence = "$local\evidence"
$guest = [Environment]::MachineName
$result = [ordered]@{
    Status = 'Failed'; Case = $Case; PlanSha256 = $PlanSha256; Guest = $guest
    StartedUtc = [datetime]::UtcNow.ToString('o'); Evidence = [ordered]@{}
}
$transcribing = $false
$files = @('transcript.log')
try {
    New-Item -ItemType Directory -Path $local, $work, $evidence, "$local\lib", "$local\tmp" | Out-Null
    $env:TEMP = $env:TMP = "$local\tmp"
    Start-Transcript -LiteralPath "$evidence\transcript.log" -NoClobber | Out-Null
    $transcribing = $true
    $planFile = "$inputs\plan.json"
    if ((Get-FileHash -LiteralPath $planFile).Hash -ne $PlanSha256) { throw 'Changed plan.' }
    $plan = Get-Content -LiteralPath $planFile -Raw -Encoding UTF8 | ConvertFrom-Json
    $common = "$PSScriptRoot\historical-common.ps1"
    if ((Get-FileHash -LiteralPath $common).Hash -ne $plan.Helpers.'historical-common.ps1') {
        throw 'Changed guest validation helper.'
    }
    . $common
    Assert-HistoricalPlan $plan
    if ($guest -eq $plan.HostName) { throw 'Host machine cannot run the guest job.' }
    $result.RunId = $plan.Id
    $files = @(Get-HistoricalEvidence $plan.Kind $Case)

    # Only pinned files cross the boundary. Run installers from the local
    # guest drive so repair never relies on a redirected source or share.
    foreach ($name in Get-HistoricalHelpers $plan.Kind) {
        Copy-Item -LiteralPath "$inputs\lib\$name" -Destination "$local\lib"
    }
    foreach ($installer in $plan.Previous, $plan.Candidate) {
        Copy-Item -LiteralPath (Join-Path $inputs $installer.File) -Destination $local
    }
    Assert-HistoricalInputs $local $plan
    foreach ($name in Get-HistoricalHelpers $plan.Kind) {
        if ($name -notin 'historical-guest.ps1','historical-common.ps1') { . "$local\lib\$name" }
    }
    Assert-NoSumaFileProcess
    foreach ($scope in 'Machine','CurrentUser') {
        Assert-SumaFileUninstallEntriesUnchanged -Scope $scope -Before @() -Label 'Historical upgrade'
    }
    foreach ($path in @('HKCU:\Software\SumaFile', "$env:APPDATA\com.simplefile.desktop",
        "$env:LOCALAPPDATA\Programs\SumaFile-WinUI") + @(Get-SumaFileShortcutPaths)) {
        if (Test-Path -LiteralPath $path) { throw "The guest already contains $path." }
    }
    $location, $route = $Case.Split('-')
    $parameters = @{
        Previous = Join-Path $local $plan.Previous.File
        Candidate = Join-Path $local $plan.Candidate.File
        WorkRoot = $work; Location = $location; EvidenceDir = $evidence
    }
    if ($plan.Kind -ceq 'Setup') {
        Invoke-HistoricalSetup @parameters -Route $route -FromVersion $plan.Previous.Version -ToVersion $plan.Candidate.Version
    } else {
        Invoke-HistoricalMsi @parameters -Plan $plan
    }
    $result.Status = 'Passed'
}
catch {
    $result.Error = $_.Exception.Message
    Write-Host $result.Error
}
finally {
    if ($transcribing) { Stop-Transcript | Out-Null }
}

foreach ($file in $files) {
    $path = Join-Path $evidence $file
    if ($result.Status -eq 'Failed' -and !(Test-Path -LiteralPath $path)) { continue }
    try {
        $item = Get-Item -LiteralPath $path -Force
        if (!$item.Length -or $item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Invalid evidence $file." }
        $result.Evidence[$file] = (Get-FileHash -LiteralPath $path).Hash
        [IO.File]::Copy($path, (Join-Path $output $file), $false)
    }
    catch {
        if ($result.Status -ne 'Failed') { $result.Error = $_.Exception.Message }
        $result.Status = 'Failed'
    }
}
$result.FinishedUtc = [datetime]::UtcNow.ToString('o')
$result | ConvertTo-Json -Depth 4 | Out-File -LiteralPath "$output\result.tmp" -NoClobber -Encoding utf8
[IO.File]::Move("$output\result.tmp", "$output\result.json")
if ($result.Status -ne 'Passed') { throw $result.Error }
