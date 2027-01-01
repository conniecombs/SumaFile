# Only called after the complete signed NSIS payload was checked against
# the portable ZIP and separately reconstructed optional plugin files.
function Invoke-SetupReader([string]$File, [string]$Arguments, [string]$Profile, [int]$ExpectedExit) {
    $info = New-PortableProcessInfo $File $Arguments (Split-Path -Parent $File)
    $info.Environment['SIMPLEFILE_APP_DATA_DIR'] = $Profile
    $info.Environment['SIMPLEFILE_METADATA_DB'] = Join-Path $Profile 'metadata.db'
    $info.RedirectStandardError = $true
    $process = [Diagnostics.Process]::Start($info)
    try {
        $errors = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(300000)) { $process.Kill($true); throw 'Setup verification stalled.' }
        if ($process.ExitCode -ne $ExpectedExit) {
            $reason = if ($errors.Wait(3000)) { $errors.Result.Trim() }
            throw "Unexpected result from $File for $Profile (exit $($process.ExitCode), expected $ExpectedExit). $reason"
        }
    } finally { $process.Dispose() }
}

function Assert-TrialFiles([string]$SetupFolder, [string]$Trial) {
    # Both invocations of ExtractSetupHost must contain identical files.
    # No unverified executable or extra runtime dependency may start.
    $files = Read-Payload $Trial
    $installed = Read-Payload $SetupFolder -Nsis
    foreach ($name in $installed.Keys) {
        if ($name -like 'plugins\*' -and $name -notin 'plugins\bundled.json','plugins\.sumafile-setup\bundled.json') { continue }
        if (!$files.ContainsKey($name) -or $files[$name] -cne $installed[$name]) {
            throw "Setup extracted a different trial file for $name."
        }
        [void]$files.Remove($name)
    }
    if ($files.Count) { throw 'Setup extracted unlisted files for the trial.' }
}

function New-SetupGateProbe([string]$Folder, [string]$Work, [string]$Portable, [string]$Plugins) {
    $compiler = Join-Path ${env:ProgramFiles(x86)} 'NSIS\makensis.exe'
    $directory = New-Item -ItemType Directory -Path (Join-Path $Work 'Setup gate #')
    $probe = Join-Path $directory.FullName 'installation-probe.exe'
    $options = @('/V2', '/WX', '/NOCONFIG', "/DPROBE=$probe", "/DSETUP_INVENTORY=$Folder",
        "/DPAYLOAD=$Portable", "/DSETUP_PLUGINS=$Plugins", "/DCHECK_SERVICE=$Portable\simplefile-service.exe")
    & $compiler @options "$PSScriptRoot\..\..\tools\InstallationGateProbe.nsi" | Out-Host
    if ($LASTEXITCODE -or !(Test-Path -LiteralPath $probe -PathType Leaf)) { throw 'Could not compile the signed Setup gate probe.' }
    return $probe
}

function Test-StaleSetupConsent([string]$Service, [string]$Profile, [string]$Previous, [string]$Current) {
    if ($Previous -cnotmatch '\A[0-9a-f]{128}\z' -or $Previous.Substring(0,64) -ceq $Current.Substring(0,64) -or
        $Previous.Substring(64) -ceq $Current.Substring(64)) {
        throw 'Expected independent workspace and transfer changes.'
    }
    # Isolate each change. A single test with two stale halves could pass
    # even if the service ignored one half of the checkpoint.
    $workspace = $Previous.Substring(0,64) + $Current.Substring(64)
    $transfers = $Current.Substring(0,64) + $Previous.Substring(64)
    foreach ($stale in $workspace, $transfers) {
        Invoke-SetupReader $Service "--verify-setup-trial $stale" $Profile 1
    }
}

function Test-SetupInventory([string]$Folder, [string]$Work, [string]$Portable, [string]$Plugins, [switch]$TestGate) {
    $trial = Join-Path $Folder '$PLUGINSDIR\checkpoint'
    Assert-TrialFiles $Folder $trial
    $unused = Join-Path $Work 'unused-profile'
    Invoke-SetupReader "$Folder\simplefile-service.exe" '--verify-setup-inventory' $unused 0
    if (Test-Path -LiteralPath $unused) { throw 'Setup inventory verification initialized a profile.' }
    if ($TestGate) { $gate = New-SetupGateProbe $Folder $Work $Portable $Plugins }

    $profiles = Join-Path $Work 'reader tests #'
    $cases = & node "$PSScriptRoot\..\setup-reader-fixtures.mjs" $profiles
    if ($LASTEXITCODE) { throw 'Could not create the disposable reader fixtures.' }
    $cases = $cases | ConvertFrom-Json
    if (($cases.name -join ',') -cne 'original,current,future,misdirected') { throw 'Missing reader fixtures.' }
    foreach ($case in $cases) {
        $profile = Join-Path $profiles $case.name
        $before = Read-Payload $profile
        $checkpoint = $case.checkpoint
        if ($checkpoint -cnotmatch '^[0-9a-f]{128}$') { throw 'Missing fixture checkpoint.' }
        if ($case.name -ceq 'current') {
            Test-StaleSetupConsent "$trial\simplefile-service.exe" $profile $case.previous $checkpoint
        }
        # Even the two semantically invalid snapshots have matching hashes.
        # They must reach and be refused by the packaged desktop reader.
        Invoke-SetupReader "$trial\simplefile-service.exe" "--verify-setup-checkpoint $checkpoint" $profile 0
        $expectedExit = if ($case.name -in 'original','current') { 0 } else { 1 }
        Invoke-SetupReader "$trial\simplefile-service.exe" "--verify-setup-trial $checkpoint" $profile $expectedExit
        if ($TestGate) {
            # Only the profile and transfer digests are consumed by this probe.
            # A dummy source digest keeps the real registration out of the test.
            $token = $checkpoint + ('0' * 64)
            $handoff = "/S /SumaFileUpdateV2=$token /D=$(Split-Path -Parent $gate)"
            Invoke-SetupReader $gate $handoff $profile ($expectedExit * 6)
        }
        $after = Read-Payload $profile
        if ($before.Count -ne 2 -or $after.Count -ne $before.Count -or
            @($before.Keys | Where-Object { !$after.ContainsKey($_) -or $before[$_] -cne $after[$_] }).Count -or
            @(Get-ChildItem -LiteralPath $profile -Recurse -Directory -Force).Count -ne 1) {
            throw "The packaged reader changed a disposable profile ($($case.name))."
        }
    }
    Write-Host 'Verified signed Setup files, two stale checkpoint refusals and four read-only WinUI startup cases.'
    if ($TestGate) { Write-Host 'Verified all four cases through the non-installing NSIS gate.' }
}
