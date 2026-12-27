#requires -Version 5.1
# Use the release payload, with separate test-only product, component and
# upgrade identities. The default also launches the installed application.
# InstallerOnly exercises Windows Installer without starting any app processes.
[CmdletBinding()]
param(
    [switch]$InstallerOnly,
    [ValidateSet('Default','Custom','Minimal','All','Matrix')][string]$FeatureProfile = 'Default',
    [switch]$KeepEvidence
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version 3.0

$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$payloadDir = Join-Path $root "dist\winui\payload"
$harvestedWxs = Join-Path $root "dist\winui\wix\harvested.wxs"
$iconPath = Join-Path $root "packaging\winui\icon.ico"
$lifecycleStartMenuFolder = Join-Path ([Environment]::GetFolderPath('Programs')) "SumaFile Lifecycle Smoke"
$timeoutSeconds = 25
$defaultInstallDir = Join-Path $env:LOCALAPPDATA "Programs\SumaFile-WinUI"

. (Join-Path $PSScriptRoot "lib\plugin-staging.ps1")
. (Join-Path $PSScriptRoot "lib\wix-msi.ps1")
# Wait-PathsExist.
. (Join-Path $PSScriptRoot "lib\smoke-common.ps1")

. (Join-Path $PSScriptRoot 'lib\msi-feature-state.ps1')
. (Join-Path $PSScriptRoot 'lib\msi-lifecycle.ps1')

if (!$InstallerOnly -and $FeatureProfile -ne 'Default') {
    throw 'Use -InstallerOnly for non-default features. The launch check requires the default bundled plugins.'
}


# Confirm that the test identity and folder are unused.
$payloadExe = Join-Path $payloadDir "SumaFile.exe"
if (-not (Test-Path -LiteralPath $payloadExe -PathType Leaf)) { throw "No WinUI payload at $payloadExe. Run 'npm run release:build' first." }
if (-not (Test-Path -LiteralPath $harvestedWxs -PathType Leaf)) { throw "No WiX harvest at $harvestedWxs. Run 'npm run release:build' first." }
$wixBin = Resolve-WixBin
if (-not $wixBin) { throw "WiX v3.14.1 or later (candle, light, heat and WixUtilExtension.dll) was not found." }

if (!$InstallerOnly) {
    Assert-NoSumaFileProcess
} elseif (Get-Process -Name SumaFile,SimpleFile,SimpleFile.App -ErrorAction SilentlyContinue) {
    throw 'Close the running SumaFile desktop before testing the MSI.'
}
# NSIS stops services by image name. This per-user MSI never does that.
if ((Test-Path -LiteralPath $lifecycleStartMenuFolder) -or
    (Test-Path -LiteralPath $script:LifecycleRegistryKey) -or
    @(Get-MsiRelatedProductCodes -UpgradeCode $script:LifecycleUpgradeCode).Count) {
    throw 'Found an existing lifecycle installation or artifacts. Leaving them untouched.'
}
foreach ($temp in [IO.Path]::GetTempPath(), (Join-Path $env:LOCALAPPDATA 'Temp'), (Join-Path $env:SystemRoot 'Temp')) {
    if (Test-Path -LiteralPath (Join-Path $temp 'SumaFile-no-purge')) { throw "Reserved fallback folder exists in $temp." }
}
$existing = @(Get-SumaFileUninstallEntries -Scope CurrentUser)
if (@(Get-MsiRelatedProductCodes -UpgradeCode '{8F3C1B6A-4D2E-4E91-9C77-2A6B5E1D0C44}').Count) {
    throw 'A release MSI is registered. Preserve the existing installation.'
}
$neighbor = Get-LifecycleNeighbor -Entries $existing -InstallerOnly:$InstallerOnly
$machineBefore = @(Get-SumaFileUninstallEntries -Scope Machine)
$defaultBefore = Get-FolderSnapshot -Path $defaultInstallDir
$legacy = Get-LegacyPluginLocationSnapshot

$smokeRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("sumafile-msi-lifecycle-" + [System.Guid]::NewGuid().ToString("N"))
$wixDir = Join-Path $smokeRoot "wix"
$installDir = Join-Path $smokeRoot "SumaFile Custom"
$productCodes = @()
$process = $null
$passed = $false

New-Item -ItemType Directory -Path $smokeRoot | Out-Null
Assert-LifecycleRoot $smokeRoot

function Assert-InstalledSelection([string]$Code, [string[]]$Features) {
    Assert-LifecycleOwner $smokeRoot $Code
    Assert-LifecycleFile $payloadExe (Join-Path $installDir 'SumaFile.exe')
    Assert-MsiFeatureSelection -ProductCode $Code -InstallDir $installDir -PayloadDir $payloadDir -SelectedFeatures $Features
    Assert-FolderSnapshotUnchanged -Path $defaultInstallDir -Before $defaultBefore -Label 'MSI maintenance'
    Assert-SumaFileUninstallEntriesUnchanged -Scope Machine -Before $machineBefore -IgnoreKeyNames $productCodes -Label 'MSI maintenance'
}

function Assert-LifecycleRemoved {
    foreach ($code in $productCodes) {
        if (Test-MsiProductRegistered -ProductCode $code) { throw "Lifecycle product $code is still registered after the uninstall." }
    }
    if (Test-Path -LiteralPath $script:LifecycleRegistryKey) { throw "$script:LifecycleRegistryKey is still there after the uninstall." }
    if (Test-Path -LiteralPath $lifecycleStartMenuFolder) { throw "$lifecycleStartMenuFolder is still there after the uninstall." }
    Assert-SumaFileUninstallEntriesUnchanged -Scope CurrentUser -Before $existing -Label 'MSI lifecycle'
    Assert-SumaFileUninstallEntriesUnchanged -Scope Machine -Before $machineBefore -Label "The MSI lifecycle smoke"
    Assert-FolderSnapshotUnchanged -Path $defaultInstallDir -Before $defaultBefore -Label "The MSI lifecycle smoke"
    Assert-LegacyPluginLocationsUnchanged -Before $legacy

    if (@(Get-MsiRelatedProductCodes -UpgradeCode $script:LifecycleUpgradeCode).Count) {
        throw 'A lifecycle registration remains.'
    }
}

function Test-LifecycleRepair([string]$Code, [string]$Label, [string[]]$Features, [Collections.IDictionary]$Before) {
    Assert-LifecycleOwner $smokeRoot $Code
    # Only remove known bytes from our own test installation. Repair through
    # the registered product, not an install with forced feature selection.
    $missing = @('SumaFile.exe','plugins\bundled.json')
    if ($Features -contains 'SevenZip') { $missing += 'plugins\com.sumafile.sevenzip\plugin.json' }
    foreach ($relative in $missing) {
        $installed = Join-Path $installDir $relative
        Assert-LifecycleFile (Join-Path $payloadDir $relative) $installed
        Remove-Item -LiteralPath $installed -Force
        if (Test-Path -LiteralPath $installed) { throw "Could not remove repair input $relative." }
    }
    Assert-LifecycleOwner $smokeRoot $Code
    Invoke-LifecycleInstaller $smokeRoot $Label "/fomus $Code"
    Assert-InstalledSelection $Code $Features
    Assert-AppOwnedPluginStateUnchanged -InstallDir $installDir -Before $Before
    Write-Host "Repair restored $($missing.Count) missing files and preserved the selected features and user data."
}

function Invoke-LifecycleCase([string]$Selection) {
    $features = @(Get-LifecycleFeatures $Selection)
    # Specify features only for the first install. Exercise the real defaults
    # with no feature properties and require v2 to migrate the actual choices.
    $options = '/i "' + $v1Msi + '" INSTALLDIR="' + $installDir + '"'
    if ($Selection -ne 'Default') {
        $options += ' ADDLOCAL=' + ((@('MainFeature') + $features) -join ',')
        $absent = @(Get-LifecycleFeatures 'All' | Where-Object { $_ -notin $features })
        if ($absent.Count) { $options += ' REMOVE=' + ($absent -join ',') }
    }
    if ((Test-Path -LiteralPath $installDir) -or (Test-Path -LiteralPath $script:LifecycleRegistryKey) -or
        (Test-Path -LiteralPath $lifecycleStartMenuFolder) -or
        @(Get-MsiRelatedProductCodes -UpgradeCode $script:LifecycleUpgradeCode).Count) {
        throw 'The lifecycle destination is no longer available.'
    }
    Invoke-LifecycleInstaller $smokeRoot "$Selection-install" $options
    Assert-InstalledSelection $v1Code $features

    if ($InstallerOnly) {
        Set-Content -LiteralPath (Join-Path $installDir 'plugins.log') -Value 'Disposable plugin log'
    } else {
        $exePath = Join-Path $installDir 'SumaFile.exe'
        Assert-BundledPlugins -Root (Join-Path $installDir "plugins")
        $script:process = Start-InstalledSumaFile -Exe $exePath -SmokeRoot $smokeRoot
        $windowProcess = Wait-SumaFileWindow -Process $process -TimeoutSeconds $timeoutSeconds
        Write-Host "Installed SumaFile shows its window: PID $($windowProcess.Id), title '$($windowProcess.MainWindowTitle)'."
        $sevenZipData = Join-Path (Join-Path $installDir "plugins-data") "com.sumafile.sevenzip"
        Wait-PathsExist @(
            (Join-Path $installDir "plugins.log"),
            $sevenZipData,
            (Join-Path $sevenZipData "tmp")
        ) $timeoutSeconds "The installed app's plugin log, data folder and backend temp folder must be in its install folder."
        $stopped = @(Stop-ProcessesUnderFolder -Path $installDir -MainProcess $process)
        $script:process = $null
        Write-Host "Closed the installed app; stopped by path: $(if ($stopped.Count) { $stopped -join ', ' } else { 'nothing left' })."
    }
    New-UserPluginSeed -InstallDir $installDir
    Set-Content -LiteralPath (Join-Path $installDir 'plugins.log.1') -Value 'First rotation'
    Set-Content -LiteralPath (Join-Path $installDir 'plugin-approvals.json.smoke.tmp') -Value '{}'
    $before = Get-AppOwnedPluginState -InstallDir $installDir
    $canary = Join-Path $installDir 'unrelated.txt'
    if ($Selection -eq 'Custom') {
        Set-Content -LiteralPath $canary -Value ([guid]::NewGuid().ToString())
        $canaryHash = Get-PluginStagingSha256 $canary
    }

    Test-LifecycleRepair $v1Code "$Selection-repair-v1" $features $before
    if ($InstallerOnly -and $Selection -eq 'Default') {
        Test-LifecycleSetupCollision $smokeRoot $installDir
    }

    # No INSTALLDIR or selection properties on the major upgrade.
    Assert-LifecycleOwner $smokeRoot $v1Code
    Invoke-LifecycleInstaller $smokeRoot "$Selection-upgrade" ('/i "' + $v2Msi + '"')
    if (Test-MsiProductRegistered -ProductCode $v1Code) { throw "v1 is still registered after the upgrade." }
    Assert-InstalledSelection $v2Code $features
    Assert-AppOwnedPluginStateUnchanged -InstallDir $installDir -Before $before

    Test-LifecycleRepair $v2Code "$Selection-repair-v2" $features $before
    Assert-LifecycleOwner $smokeRoot $v2Code
    Invoke-LifecycleInstaller $smokeRoot "$Selection-downgrade" ('/i "' + $v1Msi + '"') -ExpectNewerProduct $v2Code
    Assert-InstalledSelection $v2Code $features
    Assert-AppOwnedPluginStateUnchanged -InstallDir $installDir -Before $before
    if (Test-MsiProductRegistered -ProductCode $v1Code) { throw 'The rejected predecessor was registered.' }

    Assert-LifecycleOwner $smokeRoot $v2Code
    Invoke-LifecycleInstaller $smokeRoot "$Selection-uninstall" "/x $v2Code"
    if ($Selection -eq 'Custom') {
        $left = @(Get-ChildItem -LiteralPath $installDir -Force)
        if ($left.Count -ne 1 -or $left[0].FullName -ine $canary -or
            (Get-PluginStagingSha256 $canary) -cne $canaryHash) {
            throw 'Uninstall must leave only the unrelated file, unchanged.'
        }
    } else {
        Wait-FolderGone -Path $installDir -TimeoutSeconds 60
    }
    Assert-LifecycleRemoved
    if ($Selection -eq 'Default') {
        # Reuse the exact v2 package only after proving complete removal.
        Invoke-LifecycleInstaller $smokeRoot 'reinstall' ('/i "' + $v2Msi + '" INSTALLDIR="' + $installDir + '"')
        Assert-InstalledSelection $v2Code $features
        if (@(Get-AppOwnedPluginItems -InstallDir $installDir).Count) { throw 'Reinstall recovered deleted user state.' }
        Invoke-LifecycleInstaller $smokeRoot 'remove-reinstall' "/x $v2Code"
        Wait-FolderGone -Path $installDir -TimeoutSeconds 60
        Assert-LifecycleRemoved
    }
    Write-Host "MSI lifecycle passed for $Selection. Checked install, upgrade, repair, uninstall and user state."
}

try {
    $harvestedWxs = New-LifecycleHarvest (Split-Path -Parent $harvestedWxs) (Join-Path $wixDir 'inputs')
    # v1 at the payload's numeric version and v2 with the third field + 1, both with the lifecycle identity.
    $versionInfo = (Get-Item -LiteralPath $payloadExe).VersionInfo
    $v1Version = "{0}.{1}.{2}" -f $versionInfo.FileMajorPart, $versionInfo.FileMinorPart, $versionInfo.FileBuildPart
    $v2Version = "{0}.{1}.{2}" -f $versionInfo.FileMajorPart, $versionInfo.FileMinorPart, ($versionInfo.FileBuildPart + 1)
    $v1Msi = Join-Path $wixDir "v1.msi"
    $v2Msi = Join-Path $wixDir "v2.msi"
    New-WinUIMsi -WixBin $wixBin -PayloadDir $payloadDir -HarvestedWxs $harvestedWxs -IconPath $iconPath `
        -ProductVersion $v1Version -WorkDir (Join-Path $wixDir "obj1") -MsiPath $v1Msi -LifecycleSmoke
    New-WinUIMsi -WixBin $wixBin -PayloadDir $payloadDir -HarvestedWxs $harvestedWxs -IconPath $iconPath `
        -ProductVersion $v2Version -WorkDir (Join-Path $wixDir "obj2") -MsiPath $v2Msi -LifecycleSmoke

    $v1Code = Get-MsiPropertyValue -MsiPath $v1Msi -Name "ProductCode"
    $v2Code = Get-MsiPropertyValue -MsiPath $v2Msi -Name "ProductCode"
    $upgradeCode = Get-MsiPropertyValue -MsiPath $v1Msi -Name "UpgradeCode"
    if (-not $v1Code -or -not $v2Code -or $v1Code -eq $v2Code) { throw "The lifecycle MSIs have ProductCodes '$v1Code' and '$v2Code'." }
    if ($upgradeCode -ne $script:LifecycleUpgradeCode -or $upgradeCode -ne (Get-MsiPropertyValue -MsiPath $v2Msi -Name 'UpgradeCode')) {
        throw 'Unexpected lifecycle UpgradeCode.'
    }
    foreach ($code in @($v1Code, $v2Code)) {
        if (Test-MsiProductRegistered -ProductCode $code) { throw "Lifecycle product $code is already registered." }
    }
    $related = @(Get-MsiRelatedProductCodes -UpgradeCode $upgradeCode)
    if ($related.Count -gt 0) {
        throw "A lifecycle product from an earlier run is still registered: $($related -join ', '). Uninstall it with msiexec /x first."
    }
    $productCodes = @($v1Code, $v2Code)
    Write-Host "Built lifecycle MSIs v1 $v1Version ($v1Code) and v2 $v2Version ($v2Code), UpgradeCode $upgradeCode."

    # Compile one pair for the matrix. Before each repeat, the preceding
    # case must prove complete deregistration. The shared-folder case runs
    # last because it deliberately leaves an unrelated file behind.
    $cases = if ($FeatureProfile -eq 'Matrix') { 'Default','Minimal','All','Custom' } else { $FeatureProfile }
    foreach ($selection in $cases) { Invoke-LifecycleCase $selection }
    $passed = $true
}
finally {
    if (!$InstallerOnly) { Stop-ProcessesUnderFolder -Path $installDir -MainProcess $process | Out-Null }
    foreach ($code in $productCodes) {
        if (Test-MsiProductRegistered -ProductCode $code) {
            Assert-LifecycleOwner $smokeRoot $code
            Invoke-LifecycleInstaller $smokeRoot 'cleanup' "/x $code"
            if (Test-MsiProductRegistered -ProductCode $code) { throw "Cleanup left $code registered." }
        }
    }
    if ($neighbor) {
        $after = Get-LifecycleNeighbor -Entries @(Get-SumaFileUninstallEntries -Scope CurrentUser) -InstallerOnly
        if (!$after -or @(Get-PluginStateChanges $neighbor $after).Count) {
            throw 'The separate NSIS installation or its registration changed.'
        }
        Write-Host "Verified $($after.Count) unchanged NSIS file, directory and registration entries."
    }
    if ($passed -and !$KeepEvidence) {
        Assert-LifecycleRoot $smokeRoot
        if (Get-ChildItem -LiteralPath $smokeRoot -Force -Recurse -Attributes ReparsePoint | Select-Object -First 1) {
            throw "Unexpected link in $smokeRoot. Preserving evidence."
        }
        Remove-Item -LiteralPath $smokeRoot -Recurse -Force
    } else {
        Write-Host "MSI lifecycle evidence: $smokeRoot"
    }
}
