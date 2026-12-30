#requires -Version 7.2
# Compare all three local delivery formats without installing them.
# -TestLauncher also tries the portable files in a disposable local workspace.
# -TestSetupGate compiles the signed Setup reader path into a non-installing NSIS probe.
[CmdletBinding()]
# -TestCommands uses Windows UI Automation with that copy and disposable folders.
param([string]$SevenZip = '7z.exe', [switch]$WriteHashes, [switch]$TestLauncher,
    [switch]$TestCommands, [switch]$TestSetupGate, [switch]$RequireUpdaterSignature, [string]$BackgroundResults,
    [string]$PilotResults, [string]$CandidateReport, [ValidateNotNullOrEmpty()][string]$TransferResults,
    [ValidateNotNullOrEmpty()][string]$ReconstructionResults)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\lib\payload-ownership.ps1"
. "$PSScriptRoot\lib\transfer-runtime.ps1"
$candidate = $PSBoundParameters.ContainsKey('PilotResults') -or $PSBoundParameters.ContainsKey('CandidateReport') -or
    $PSBoundParameters.ContainsKey('TransferResults') -or $PSBoundParameters.ContainsKey('ReconstructionResults')
if ($candidate) {
    if (!$PilotResults -or !$CandidateReport -or !$BackgroundResults -or !$RequireUpdaterSignature) {
        throw 'Use -CandidateReport with -PilotResults, -BackgroundResults and -RequireUpdaterSignature.'
    }
    if (Test-Path -LiteralPath $CandidateReport) { throw 'Choose a new candidate report path.' }
    . "$PSScriptRoot\lib\candidate-evidence.ps1"
    $source = Get-QualificationSource
}
$root = (Resolve-Path -LiteralPath "$PSScriptRoot\..").Path
$dist = "$root\dist\winui"
$payload = "$dist\payload"
$verifyArgs = @("$PSScriptRoot\check-winui-updater.mjs")
if ($RequireUpdaterSignature) { $verifyArgs += '--require-signature' }
if ($TestSetupGate -and !$RequireUpdaterSignature) { throw 'Use -TestSetupGate with -RequireUpdaterSignature.' }
$verifiedUpdater = & node @verifyArgs
if ($LASTEXITCODE -ne 0) { throw 'The local updater files failed verification.' }
$updater = $verifiedUpdater | ConvertFrom-Json
Write-Host "Verified updater files $verifiedUpdater"
$stem = "SumaFile_$($updater.version)_x64-winui"
$archive = "$dist\$stem-portable.zip"
$setup = "$dist\$stem-setup.exe"
$msi = "$dist\$stem.msi"
$program = (Get-Command -Name $SevenZip -CommandType Application | Select-Object -First 1).Source

function Get-PackageDigest([string]$Path) {
    $file = [IO.File]::OpenRead($Path)
    try { [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($file)).ToLowerInvariant() }
    finally { $file.Dispose() }
}

function Read-Payload([string]$Path, [switch]$Nsis) {
    $result = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($file in Get-ChildItem -LiteralPath $Path -File -Force -Recurse) {
        $name = [IO.Path]::GetRelativePath($Path, $file.FullName)
        # 7-Zip also exposes the installer's own runtime and generated uninstaller.
        if ($Nsis -and ($name -like '$PLUGINSDIR\*' -or $name -eq 'uninstall.exe')) { continue }
        $result.Add($name, (Get-PackageDigest $file.FullName))
    }
    return $result
}

function Assert-PayloadMatches([string]$Label, [string]$Path, $Expected, [switch]$Nsis) {
    if (-not $Nsis) { Assert-WinUIPayloadOwnership -Path $Path }
    $actual = Read-Payload -Path $Path -Nsis:$Nsis
    if ($Nsis -and $updater.installReady) {
        # These two files belong to signed Setup only. Reconstruct their
        # exact contents from the independently extracted portable files.
        & node "$PSScriptRoot\setup-inventory.mjs" verify $updater.version $portable $extraPlugins $Path
        if ($LASTEXITCODE) { throw 'The signed Setup inventory does not match this release.' }
        foreach ($name in 'SumaFile.Setup.inventory.json','SumaFile.Setup.inventory.json.sig') {
            if (!$actual.Remove($name)) { throw "Missing Setup file $name" }
        }
    }
    foreach ($file in $Expected.Keys) {
        if (-not $actual.ContainsKey($file)) { throw "$Label is missing $file" }
        if ($actual[$file] -cne $Expected[$file]) { throw "$Label has a different SHA-256 for $file" }
    }
    if ($Expected.Count -ne $actual.Count) {
        $extra = $actual.Keys | Where-Object { -not $Expected.ContainsKey($_) }
        throw "$Label includes extra files $($extra -join ', ')"
    }
    Write-Host "$Label matches all $($actual.Count) payload files."
}

function New-PortableProcessInfo([string]$File, [string]$Arguments, [string]$Folder) {
    $info = [Diagnostics.ProcessStartInfo]::new($File, $Arguments)
    $info.WorkingDirectory = $Folder
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    foreach ($name in @($info.Environment.Keys)) {
        if ($name -match '^(SUMAFILE|SIMPLEFILE)_') { [void]$info.Environment.Remove($name) }
    }
    $info.Environment['GIT_CONFIG_NOSYSTEM'] = '1'
    $info.Environment['GIT_CONFIG_GLOBAL'] = 'NUL'
    return $info
}

function Test-LocalLauncher([string]$Project, $Expected) {
    . "$PSScriptRoot\lib\smoke-processes.ps1"
    Copy-Item -LiteralPath "$root\Run SumaFile.cmd" -Destination $Project
    $folder = "$Project\dist\winui\payload"
    $exe = "$folder\SumaFile.exe"
    $data = "$Project\.sumafile-local"
    $profile = "$data\profile"
    $app = $null
    $ready = $failed = $null
    try {
        # Exercise the same one-shot response as checked Setup, without
        # changing registration or supplying any launcher profile paths.
        $info = New-PortableProcessInfo $env:ComSpec '/d /c "Run SumaFile.cmd"' $Project
        $token = [guid]::NewGuid().ToString('N')
        $prefix = "Local\SumaFile.SetupActivation.v1.$token"
        $created = $false
        $ready = [Threading.EventWaitHandle]::new($false, 'ManualReset', "$prefix.Ready", [ref]$created)
        if (!$created) { throw 'Unexpected existing Setup readiness event.' }
        $failed = [Threading.EventWaitHandle]::new($false, 'ManualReset', "$prefix.Failed", [ref]$created)
        if (!$created) { throw 'Unexpected existing Setup failure event.' }
        $info.Environment['SUMAFILE_SETUP_ACTIVATION'] = $token
        $child = [Diagnostics.Process]::Start($info)
        try {
            if (-not $child.WaitForExit(10000)) { $child.Kill(); throw 'The local launcher stalled.' }
            if ($child.ExitCode -ne 0) { throw "The launcher returned $($child.ExitCode)." }
        } finally { $child.Dispose() }
        $timer = [Diagnostics.Stopwatch]::StartNew()
        while ($true) {
            if (!$app) {
                $app = Get-Process -Name SumaFile -ErrorAction SilentlyContinue |
                    Where-Object { $_.Path -eq $exe } | Select-Object -First 1
                # Keep the exit code available if startup fails between polls.
                if ($app) {
                    try { [void]$app.Handle }
                    catch { if (!$app.HasExited) { throw } }
                }
            }
            if ($app -and $app.HasExited) {
                throw "The local copy exited before it was ready ($(Get-SumaFileLaunchStatus $app $profile))."
            }
            if ($failed.WaitOne(0)) { throw 'The portable app reported a Setup startup failure.' }
            if ($app -and $ready.WaitOne(0) -and $app.MainWindowHandle -ne [IntPtr]::Zero -and
                (Test-Path -LiteralPath "$profile\metadata.db") -and
                (Test-Path -LiteralPath "$data\plugins.log") -and
                (Test-Path -LiteralPath "$profile\startup-timing.log") -and
                (Select-String -LiteralPath "$profile\startup-timing.log" -SimpleMatch 'MainWindow.Connect.ready' -Quiet)) { break }
            if ($timer.Elapsed.TotalSeconds -gt 25) {
                throw "Local profile startup did not finish ($(Get-SumaFileLaunchStatus $app $profile))."
            }
            if ($app) { $app.Refresh() }
            Start-Sleep -Milliseconds 100
        }
        if (!(Test-Path -LiteralPath "$data\plugins" -PathType Container) -or
            !(Select-String -LiteralPath "$data\plugins.log" -SimpleMatch "SUMAFILE_PLUGIN_PACKAGE_ROOT sets the optional plugin folder: $data\plugins" -Quiet)) {
            throw 'The launcher did not isolate optional packages from the rebuilt application.'
        }
        Write-Host 'Project launcher opened the portable app with local settings, optional plugins and log.'
        if ($TestCommands) {
            Test-SumaFileCommands -Application $app -Project $Project
        }
    } finally {
        try {
            if ($app -and -not $app.HasExited) {
                $helpers = @(Get-SumaFileSmokeChildren -Parent $app -Root $folder)
                try {
                    [void]$app.CloseMainWindow()
                    if (-not $app.WaitForExit(8000)) {
                        $app.Kill()
                        [void]$app.WaitForExit(5000)
                        throw 'The local copy did not close cleanly.'
                    }
                    if ($app.ExitCode -ne 0) { throw "The portable app returned $($app.ExitCode) on close." }
                } finally { Stop-SumaFileSmokeChildren -Children $helpers }
            }
        } finally {
            if ($app) { $app.Dispose() }
            if ($ready) { $ready.Dispose() }
            if ($failed) { $failed.Dispose() }
        }
    }
    Assert-PayloadMatches 'Portable files after closing' $folder $Expected
    if ($TestCommands) { Test-MissingService $Project $folder }
}

function Test-MissingService([string]$Project, [string]$Source) {
    # Model an incomplete extraction without changing the verified ZIP contents.
    $folder = "$Project\incomplete"
    $state = "$Project\incomplete-state"
    New-Item -ItemType Directory -Path $folder, $state | Out-Null
    foreach ($item in Get-ChildItem -LiteralPath $Source -Force) {
        if ($item.Name -ne 'simplefile-service.exe') {
            Copy-Item -LiteralPath $item.FullName -Destination $folder -Recurse
        }
    }
    # ServiceLocator also checks parent directories in development checkouts.
    for ($dir = [IO.DirectoryInfo]::new($folder); $dir; $dir = $dir.Parent) {
        foreach ($exe in 'simplefile-service.exe', 'target\debug\simplefile-service.exe', 'target\release\simplefile-service.exe') {
            if (Test-Path -LiteralPath (Join-Path $dir.FullName $exe) -PathType Leaf) {
                throw 'The missing-service check needs a TEMP directory outside any SumaFile build.'
            }
        }
    }
    $info = New-PortableProcessInfo "$folder\SumaFile.exe" '--no-plugins' $folder
    $info.Environment['SIMPLEFILE_APP_DATA_DIR'] = $state
    $info.Environment['SIMPLEFILE_METADATA_DB'] = "$state\metadata.db"
    $info.Environment['SUMAFILE_PLUGIN_PACKAGE_ROOT'] = "$state\plugins"
    $info.Environment['SUMAFILE_PLUGIN_LOG_PATH'] = "$state\plugins.log"
    $app = [Diagnostics.Process]::Start($info)
    try {
        $timer = [Diagnostics.Stopwatch]::StartNew()
        while ($app.MainWindowHandle -eq [IntPtr]::Zero) {
            if ($app.HasExited -or $timer.Elapsed.TotalSeconds -gt 20) {
                throw "No startup error window ($(Get-SumaFileLaunchStatus $app $state))."
            }
            Start-Sleep -Milliseconds 80
            $app.Refresh()
        }
        Test-SumaFileCommands -Application $app -Project $Project -MissingService
        if (!$app.WaitForExit(8000) -or $app.ExitCode -ne 0) { throw 'The startup error did not close cleanly.' }
        Write-Host 'An incomplete portable copy showed repair instructions and closed without opening the workspace.'
    } finally {
        if (!$app.HasExited) {
            [void]$app.CloseMainWindow()
            if (!$app.WaitForExit(8000)) { $app.Kill(); [void]$app.WaitForExit(5000) }
        }
        $app.Dispose()
    }
}

if ($TestCommands) { . "$PSScriptRoot\lib\smoke-release-commands.ps1" }

Assert-WinUIPayloadOwnership -Path $payload
$expected = Read-Payload $payload
foreach ($required in Get-TransferRuntimeFiles) {
    if (!$expected.ContainsKey($required)) { throw "The WinUI payload is missing $required." }
}
if ($PSBoundParameters.ContainsKey('BackgroundResults')) {
    . "$PSScriptRoot\lib\background-evidence.ps1"
    if ($candidate) {
        $plugins = Read-CandidatePlugins $payload
        $runs = Read-CandidateRuns $BackgroundResults $PilotResults $source $expected
        if ($TransferResults) { $runs.transfer = Read-CandidateTransfer $TransferResults }
    } else {
        Assert-BackgroundPackageResults $BackgroundResults $expected
    }
    Write-Host 'Verified the production process results against the packaged transfer runtime.'
}
$notices = Get-Content -LiteralPath "$payload\THIRD-PARTY.json" -Raw | ConvertFrom-Json
if ($notices.schema -ne 1 -or (Get-PackageDigest "$payload\THIRD-PARTY-NOTICES.txt") -cne $notices.noticesSha256 -or
    -not $expected.ContainsKey('LICENSE.txt') -or -not ($notices.packages.ecosystem -contains 'Cargo') -or
    -not ($notices.packages.ecosystem -contains 'NuGet')) {
    throw 'The release inventory is missing, incomplete or does not match the notice text.'
}
Write-Host "Verified notices for $($notices.packages.Count) resolved dependencies."
$temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
$work = Join-Path $temp ('sumafile-packages-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    $project = "$work\Local files & folders"
    $portable = "$project\dist\winui\payload"
    $archiveHash = Get-PackageDigest $archive
    [IO.Compression.ZipFile]::ExtractToDirectory($archive, $portable)
    Assert-PayloadMatches 'Portable ZIP' $portable $expected
    if ($TestLauncher -or $TestCommands) { Test-LocalLauncher $project $expected }
    # Rebuild the installer-only plugin files from the verified portable
    # marketplace packages so both installers have an independent reference.
    . "$PSScriptRoot\lib\plugin-staging.ps1"
    $extraPlugins = "$work\setup-plugins"
    New-SetupPluginStage -Marketplace "$portable\marketplace" -Destination $extraPlugins
    $extraFiles = Read-Payload $extraPlugins
    # Keep the original payload inventory intact for the final candidate check.
    $installerFiles = [Collections.Generic.Dictionary[string,string]]::new($expected, [StringComparer]::OrdinalIgnoreCase)
    foreach ($file in $extraFiles.Keys) {
        $installerFiles.Add("plugins\$script:SetupPluginFolder\$file", $extraFiles[$file])
    }
    & $program x -y "-o$work\setup" $setup | Out-Null
    if ($LASTEXITCODE) { throw "7-Zip failed to extract the installer with code $LASTEXITCODE." }
    Assert-PayloadMatches 'NSIS setup' "$work\setup" $installerFiles -Nsis
    if ($updater.installReady) {
        . "$PSScriptRoot\lib\setup-readiness.ps1"
        Test-SetupInventory "$work\setup" $work $portable $extraPlugins -TestGate:$TestSetupGate
        if ($candidate) { $inventoryHash = Get-QualificationHash "$work\setup\SumaFile.Setup.inventory.json" }
    } elseif ($candidate) {
        throw 'A candidate report requires a signed, installable Setup.'
    }
    . "$PSScriptRoot\lib\msi-image.ps1"
    # An administrative image always contains every feature. Check the
    # compiled ownership of each staged file before extracting that image.
    $msiHash = Get-PackageDigest $msi
    $features = & "$PSScriptRoot\check-msi-features.ps1" -MsiPath $msi -Sha256 $msiHash -Version ($updater.version.Split('-')[0])
    if ($features.Files.Count -ne $installerFiles.Count) { throw 'Unexpected compiled MSI file count.' }
    foreach ($file in $installerFiles.Keys) {
        if (!$features.Files.Contains($file.Replace('\','/'))) { throw "Missing compiled MSI file: $file." }
    }
    Write-Host "Verified MSI feature ownership for all $($features.Files.Count) files."
    $image = Join-Path $work 'image'
    $arguments = @('/a', ('"' + $msi + '"'), '/qn', '/norestart', ('TARGETDIR="' + $image + '"'))
    $unpack = Start-Process -FilePath "$env:SystemRoot\System32\msiexec.exe" -ArgumentList $arguments -WindowStyle Hidden -Wait -PassThru
    if ($unpack.ExitCode) { throw "MSI extraction failed with code $($unpack.ExitCode)." }
    $msiPayload = Get-WinUIMsiPayload -Image $image -MsiPath $msi
    Assert-PayloadMatches 'MSI' $msiPayload $installerFiles
    $inputs = [ordered]@{ $archive=$archiveHash; $setup=$updater.sha256; $msi=$msiHash }
    $packages = foreach ($file in $inputs.Keys) {
        if ((Get-PackageDigest $file) -cne $inputs[$file]) {
            throw "$([IO.Path]::GetFileName($file)) changed during package verification."
        }
        [ordered]@{ name=[IO.Path]::GetFileName($file); sha256=$inputs[$file]; bytes=(Get-Item -LiteralPath $file).Length }
    }
    if ($candidate) {
        # Inspect reconstruction only once, after the potentially slow MSI
        # extraction. Bind it to the Setup inventory that passed its trial.
        $runs.delivery = Read-CandidateDelivery $runs.pilot $PilotResults $updater.version $portable $extraPlugins "$work\setup" $ReconstructionResults
        if ($inventoryHash -cne (Get-QualificationHash "$work\setup\SumaFile.Setup.inventory.json")) {
            throw 'The checked Setup inventory changed before candidate reporting.'
        }
        Assert-CandidatePlugins $payload $plugins
        $finalUpdater = & node @verifyArgs
        if ($LASTEXITCODE -or $finalUpdater -cne $verifiedUpdater) { throw 'The updater inputs changed during verification.' }
        Assert-QualificationSource $source (Get-QualificationSource)
        Assert-PayloadMatches 'Staged WinUI payload' $payload $expected
        Assert-CandidateRunsUnchanged $BackgroundResults $PilotResults $source $expected $runs
        if ($TransferResults) { Assert-CandidateTransferFiles $TransferResults $runs.transfer }
        $record = [ordered]@{
            schema=1; scope='Local candidate cross-check'; releaseQualified=$false
            utc=[DateTime]::UtcNow.ToString('o'); testSource=$source; runs=$runs; packages=$packages; updater=$updater
            plugins=$plugins.results
            setupGate=[bool]$TestSetupGate
            launcher=[bool]($TestLauncher -or $TestCommands); commands=[bool]$TestCommands
        }
        $record | ConvertTo-Json -Depth 12 | Out-File -LiteralPath $CandidateReport -Encoding utf8 -NoClobber
        Write-Host "Local candidate report saved in $CandidateReport"
    }
    $checksums = foreach ($package in $packages) {
        "$($package.sha256)  $($package.name)"
    }
    $checksums
    if ($WriteHashes) { $checksums | Set-Content -LiteralPath "$dist\SHA256SUMS.txt" -Encoding ascii }
} finally {
    $verified = (Resolve-Path -LiteralPath $work).Path
    if ($verified -ne $work -or -not $verified.StartsWith($temp, [StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::GetFileName($verified) -notmatch '^sumafile-packages-[a-f0-9]{32}$') {
        throw "Unexpected package verification folder $verified"
    }
    Remove-Item -LiteralPath $verified -Recurse -Force
}
