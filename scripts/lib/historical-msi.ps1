#requires -Version 7
# Real release identities. The guest runner verifies the pinned input hashes
# and discards the guest on failure. Never attempt recovery on an unknown owner.
function Invoke-HistoricalMsi {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][string]$Previous,
        [Parameter(Mandatory = $true)][string]$Candidate,
        [Parameter(Mandatory = $true)][string]$WorkRoot,
        [Parameter(Mandatory = $true)][ValidateSet('Default','Custom')][string]$Location,
        [Parameter(Mandatory = $true)][string]$EvidenceDir,
        [Parameter(Mandatory = $true)]$Plan
    )
    $ErrorActionPreference = 'Stop'
    Get-Command -Name Assert-HistoricalGuest -CommandType Function -ErrorAction Stop | Out-Null
    Assert-HistoricalGuest
    foreach ($dir in $WorkRoot, $EvidenceDir, $env:LOCALAPPDATA, $env:APPDATA) {
        Assert-LifecycleDirectory $dir
    }
    $report = Join-Path $EvidenceDir "msi-$Location.json"
    if (Test-Path -LiteralPath $report) { throw "Evidence already exists at $report." }
    $upgradeCode = $script:HistoricalUpgradeCode
    $registryKey = 'HKCU:\Software\SumaFile\WinUI'
    $nsisKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\SumaFile-WinUI'
    $menu = Join-Path ([Environment]::GetFolderPath('Programs')) 'SumaFile'
    $default = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Programs\SumaFile-WinUI'
    $installDir = if ($Location -eq 'Custom') { Join-Path $WorkRoot 'Historical MSI' } else { $default }
    $selected = @(Get-LifecycleFeatures $Location)
    $legacy = Get-LegacyPluginLocationSnapshot

    function Read-HistoricalPackage([string]$Path, $Record) {
        if ($Path -notmatch '^[A-Za-z]:\\[^:]+\.msi$' -or [IO.Path]::GetFullPath($Path) -cne $Path -or
            $Record.Version -cnotmatch '^[0-9]+\.[0-9]+\.[0-9]+$') {
            throw "Invalid MSI path or version for $Path."
        }
        Assert-LifecycleDirectory ([IO.Path]::GetDirectoryName($Path))
        Assert-MsiPluginItem $Path $false
        $identity = Get-HistoricalIdentity $Path
        if ($identity.Version -cne $Record.Version) { throw "Unexpected MSI version at $Path." }
        $features = @(Get-MsiFeaturesForVersion $Record.Version)
        [pscustomobject]@{
            Path = $Path; Code = $identity.ProductCode; Sha256 = Get-HistoricalDigest $Path
            Version = $Record.Version; Features = $features; Payload = $null
            Membership = $Record.Payload; ImageFiles = $null
        }
    }

    function Invoke-HistoricalInstaller([string]$Step, [string]$Arguments, [string]$NewerCode) {
        $log = Join-Path $EvidenceDir "$Step.log"
        if (Test-Path -LiteralPath $log) { throw "MSI log already exists at $log." }
        $options = $Arguments + ' /qn /norestart MSIRESTARTMANAGERCONTROL=Disable /l*v "' + $log + '"'
        Write-Host "MSI $Step - $log"
        $start = @{
            FilePath = "$env:SystemRoot\System32\msiexec.exe"; ArgumentList = $options
            WorkingDirectory = $WorkRoot; WindowStyle = 'Hidden'; Wait = $true; PassThru = $true
        }
        $run = Start-Process @start
        if (!(Get-Item -LiteralPath $log).Length) { throw "No MSI evidence for $Step." }
        if ($NewerCode) {
            if ($run.ExitCode -ne 1603 -or
                !(Select-String -LiteralPath $log -SimpleMatch 'A newer version of SumaFile is already installed.' -Quiet) -or
                !(Select-String -LiteralPath $log -SimpleMatch "WIX_DOWNGRADE_DETECTED = $NewerCode" -Quiet)) {
                throw "Expected an explicit downgrade refusal for $NewerCode. See $log."
            }
        } elseif ($run.ExitCode -ne 0) {
            throw "MSI $Step returned $($run.ExitCode). See $log."
        }
    }

    function Expand-HistoricalPackage($Package, [string]$Step) {
        $target = Join-Path $WorkRoot $Step
        New-Item -ItemType Directory -Path $target | Out-Null
        Invoke-HistoricalInstaller $Step ('/a "' + $Package.Path + '" TARGETDIR="' + $target + '"')
        $Package.Payload = Get-WinUIMsiPayload $target $Package.Path
        $Package.ImageFiles = Get-HistoricalMsiFiles $Package.Payload $Package.Membership.Image
        $info = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $Package.Payload 'SumaFile.exe'))
        if ("$($info.FileMajorPart).$($info.FileMinorPart).$($info.FileBuildPart)" -cne $Package.Version) {
            throw "Desktop executable in $target does not match the MSI version."
        }
    }

    function Assert-HistoricalOwner([string]$ExpectedCode) {
        Assert-NoSumaFileProcess
        Assert-LegacyPluginLocationsUnchanged -Before $legacy
        $related = @(Get-MsiRelatedProductCodes -UpgradeCode $upgradeCode)
        if ((Test-Path -LiteralPath $nsisKey) -or (Test-Path -LiteralPath (Join-Path $installDir 'uninstall.exe')) -or
            ($installDir -ine $default -and (Test-Path -LiteralPath $default))) {
            throw 'An unexpected SumaFile installation or NSIS owner was found.'
        }
        foreach ($scope in 'CurrentUser','Machine') {
            foreach ($entry in Get-SumaFileUninstallEntries -Scope $scope) {
                if (!$ExpectedCode -or $entry.KeyName -ine $ExpectedCode) { throw "Unexpected owner at $($entry.Key)." }
            }
        }
        foreach ($code in $old.Code, $new.Code) {
            if ((Test-MsiProductRegistered -ProductCode $code) -ne ($code -eq $ExpectedCode)) {
                throw "Unexpected MSI registration state for $code."
            }
        }
        if (!$ExpectedCode) {
            if ($related.Count -or (Test-Path -LiteralPath $installDir) -or (Test-Path -LiteralPath $registryKey) -or
                (Test-Path -LiteralPath $menu)) { throw 'Expected a clean guest with no SumaFile installation.' }
            return
        }
        $memory = Get-ItemProperty -LiteralPath $registryKey -Name InstallDir
        if ($related.Count -ne 1 -or $related[0] -ine $ExpectedCode -or $memory.InstallDir -ine "$installDir\") {
            throw "Cannot confirm $ExpectedCode owns $installDir."
        }
        Assert-LifecycleDirectory $installDir
        Assert-LifecycleDirectory $menu
        Assert-MsiPluginItem (Join-Path $menu 'SumaFile.lnk') $false
    }

    function Assert-HistoricalInstall($Package, [Collections.IDictionary]$Before) {
        Assert-HistoricalOwner $Package.Code
        $installed = Get-HistoricalMsiFiles $installDir $Package.Membership.$Location $Before
        $selection = @{
            ProductCode = $Package.Code; InstallDir = $installDir; PayloadDir = $Package.Payload
            SetupPluginsDir = Join-Path $Package.Payload "plugins\$script:SetupPluginFolder"
            AvailableFeatures = $Package.Features; SelectedFeatures = $selected
        }
        Assert-MsiFeatureSelection @selection
        if ($null -ne $Before) { Assert-AppOwnedPluginStateUnchanged -InstallDir $installDir -Before $Before }
        $receipt = Get-HistoricalMsiReceipt $installed $Package.ImageFiles
        Write-Host "Confirmed $($Package.Code) in $installDir with $($selected -join ', ')."
        return $receipt
    }

    $programs = Split-Path -Path $default -Parent
    if (Test-Path -LiteralPath $programs) { Assert-LifecycleDirectory $programs }
    $old = Read-HistoricalPackage $Previous $Plan.Previous
    $new = Read-HistoricalPackage $Candidate $Plan.Candidate
    if ($old.Code -eq $new.Code -or [version]$old.Version -ge [version]$new.Version) {
        throw 'The two release MSIs must have distinct ProductCodes and increasing versions.'
    }
    Write-Host "MSI $($old.Version) to $($new.Version) ($Location)."
    Assert-HistoricalOwner
    Expand-HistoricalPackage $old 'previous-image'
    Expand-HistoricalPackage $new 'candidate-image'

    $options = '/i "' + $Previous + '"'
    if ($Location -eq 'Custom') {
        $absent = @($old.Features | Where-Object { $_ -notin $selected })
        $options += ' INSTALLDIR="' + $installDir + '" ADDLOCAL=MainFeature,' + ($selected -join ',') + ' REMOVE=' + ($absent -join ',')
    }
    Assert-HistoricalOwner
    Invoke-HistoricalInstaller 'install' $options
    $receipts = [ordered]@{ Install = Assert-HistoricalInstall $old }
    New-UserPluginSeed -InstallDir $installDir
    Set-Content -LiteralPath (Join-Path $installDir 'plugins.log') -Value 'Disposable plugin log'
    $before = Get-AppOwnedPluginState -InstallDir $installDir

    # Remove only the verified file of this disposable installation. Require
    # repair to restore the original bytes before testing the major upgrade.
    Assert-HistoricalOwner $old.Code
    Remove-Item -LiteralPath (Join-Path $installDir 'SumaFile.exe') -Force
    Invoke-HistoricalInstaller 'repair' "/fomus $($old.Code)"
    $receipts.Repair = Assert-HistoricalInstall $old $before

    # Leave the directory and feature properties unset during migration.
    Invoke-HistoricalInstaller 'upgrade' ('/i "' + $Candidate + '"')
    $receipts.Upgrade = Assert-HistoricalInstall $new $before
    Invoke-HistoricalInstaller 'downgrade' ('/i "' + $Previous + '"') -NewerCode $new.Code
    $receipts.DowngradeRefused = Assert-HistoricalInstall $new $before
    Invoke-HistoricalInstaller 'uninstall' "/x $($new.Code)"
    Wait-FolderGone -Path $installDir -TimeoutSeconds 60
    Assert-HistoricalOwner
    [ordered]@{
        Status = 'Passed'; FromVersion = $old.Version; ToVersion = $new.Version; Location = $Location
        PreviousSha256 = $old.Sha256; CandidateSha256 = $new.Sha256
        UpgradeCode = $upgradeCode; PreviousProductCode = $old.Code; CandidateProductCode = $new.Code
        InstallDir = $installDir; SelectedFeatures = $selected; PreservedPluginState = $before
        Payload = $receipts
        Uninstalled = $true; CleanupVerified = $true
    } | ConvertTo-Json -Depth 5 | Out-File -LiteralPath $report -Encoding utf8 -NoClobber
    Write-Host "Verified MSI repair, upgrade, downgrade refusal and uninstall ($Location)."
}
