#requires -Version 5.1
# Real release identities. The guest runner verifies the pinned input hashes
# and discards the guest on failure. Never attempt recovery on an unknown owner.
function Invoke-HistoricalMsi {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][string]$Previous,
        [Parameter(Mandatory = $true)][string]$Candidate,
        [Parameter(Mandatory = $true)][string]$FromVersion,
        [Parameter(Mandatory = $true)][string]$ToVersion,
        [Parameter(Mandatory = $true)][string]$WorkRoot,
        [Parameter(Mandatory = $true)][ValidateSet('Default','Custom')][string]$Location,
        [Parameter(Mandatory = $true)][string]$EvidenceDir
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

    function Read-HistoricalPackage([string]$Path, [string]$Version) {
        if ($Path -notmatch '^[A-Za-z]:\\[^:]+\.msi$' -or [IO.Path]::GetFullPath($Path) -cne $Path -or
            $Version -cnotmatch '^[0-9]+\.[0-9]+\.[0-9]+$') {
            throw "Invalid MSI path or version for $Path."
        }
        Assert-LifecycleDirectory ([IO.Path]::GetDirectoryName($Path))
        Assert-MsiPluginItem $Path $false
        $identity = Get-HistoricalIdentity $Path
        if ($identity.Version -cne $Version) { throw "Unexpected MSI version at $Path." }
        # The 0.8.0 and 0.8.5 packages predate IntelligentAutoTagger.
        $features = @(Get-LifecycleFeatures 'All' | Where-Object {
            [version]$Version -gt [version]'0.8.5' -or $_ -ne 'IntelligentAutoTagger'
        })
        [pscustomobject]@{
            Path = $Path; Code = $identity.ProductCode; Sha256 = Get-HistoricalDigest $Path
            Version = $Version; Features = $features; Payload = $null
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
        $apps = @(Get-ChildItem -LiteralPath $target -Filter SumaFile.exe -Recurse -File)
        if ($apps.Count -ne 1) { throw "Expected one SumaFile.exe in $target." }
        $Package.Payload = $apps[0].DirectoryName
        Assert-LifecycleDirectory $Package.Payload
        $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($apps[0].FullName)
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
        foreach ($name in 'SumaFile.exe','simplefile-service.exe') {
            Assert-LifecycleFile (Join-Path $Package.Payload $name) (Join-Path $installDir $name)
        }
        $selection = @{
            ProductCode = $Package.Code; InstallDir = $installDir; PayloadDir = $Package.Payload
            SetupPluginsDir = Join-Path $Package.Payload "plugins\$script:SetupPluginFolder"
            AvailableFeatures = $Package.Features; SelectedFeatures = $selected
        }
        Assert-MsiFeatureSelection @selection
        if ($null -ne $Before) { Assert-AppOwnedPluginStateUnchanged -InstallDir $installDir -Before $Before }
        Write-Host "Confirmed $($Package.Code) in $installDir with $($selected -join ', ')."
    }

    $programs = Split-Path -Path $default -Parent
    if (Test-Path -LiteralPath $programs) { Assert-LifecycleDirectory $programs }
    $old = Read-HistoricalPackage $Previous $FromVersion
    $new = Read-HistoricalPackage $Candidate $ToVersion
    if ($old.Code -eq $new.Code -or [version]$FromVersion -ge [version]$ToVersion) {
        throw 'The two release MSIs must have distinct ProductCodes and increasing versions.'
    }
    Write-Host "MSI $FromVersion to $ToVersion ($Location)."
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
    Assert-HistoricalInstall $old
    New-UserPluginSeed -InstallDir $installDir
    Set-Content -LiteralPath (Join-Path $installDir 'plugins.log') -Value 'Disposable plugin log'
    $before = Get-AppOwnedPluginState -InstallDir $installDir

    # Remove only the verified file of this disposable installation. Require
    # repair to restore the original bytes before testing the major upgrade.
    Assert-HistoricalOwner $old.Code
    Remove-Item -LiteralPath (Join-Path $installDir 'SumaFile.exe') -Force
    Invoke-HistoricalInstaller 'repair' "/fomus $($old.Code)"
    Assert-HistoricalInstall $old $before

    # Leave the directory and feature properties unset during migration.
    Invoke-HistoricalInstaller 'upgrade' ('/i "' + $Candidate + '"')
    Assert-HistoricalInstall $new $before
    Invoke-HistoricalInstaller 'downgrade' ('/i "' + $Previous + '"') -NewerCode $new.Code
    Assert-HistoricalInstall $new $before
    Invoke-HistoricalInstaller 'uninstall' "/x $($new.Code)"
    Wait-FolderGone -Path $installDir -TimeoutSeconds 60
    Assert-HistoricalOwner
    [ordered]@{
        Status = 'Passed'; FromVersion = $FromVersion; ToVersion = $ToVersion; Location = $Location
        PreviousSha256 = $old.Sha256; CandidateSha256 = $new.Sha256
        UpgradeCode = $upgradeCode; PreviousProductCode = $old.Code; CandidateProductCode = $new.Code
        InstallDir = $installDir; SelectedFeatures = $selected; PreservedPluginState = $before
        Uninstalled = $true; CleanupVerified = $true
    } | ConvertTo-Json -Depth 5 | Out-File -LiteralPath $report -Encoding utf8 -NoClobber
    Write-Host "Verified MSI repair, upgrade, downgrade refusal and uninstall ($Location)."
}
