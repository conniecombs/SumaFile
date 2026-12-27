#requires -Version 5.1
# Guest only. The caller supplies hash-pinned, local setup files and discards the
# guest on failure. Never try to recover an ambiguous install by uninstalling it.
function Invoke-HistoricalSetup {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Previous,
        [Parameter(Mandatory)][string]$Candidate,
        [Parameter(Mandatory)][string]$FromVersion,
        [Parameter(Mandatory)][string]$ToVersion,
        [Parameter(Mandatory)][string]$WorkRoot,
        [Parameter(Mandatory)][ValidateSet('Default','Custom')][string]$Location,
        [Parameter(Mandatory)][ValidateSet('Registry','Explicit')][string]$Route,
        [Parameter(Mandatory)][string]$EvidenceDir
    )
    $ErrorActionPreference = 'Stop'
    Get-Command -Name Assert-HistoricalGuest -CommandType Function -ErrorAction Stop | Out-Null
    Assert-HistoricalGuest
    foreach ($dir in $WorkRoot, $EvidenceDir, $env:LOCALAPPDATA, $env:APPDATA) {
        Assert-LifecycleDirectory $dir
    }

    $ownerKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\SumaFile-WinUI'
    $msiKey = 'HKCU:\Software\SumaFile\WinUI'
    $defaultDir = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Programs\SumaFile-WinUI'
    $installDir = if ($Location -eq 'Custom') { Join-Path $WorkRoot 'Historical SumaFile' } else { $defaultDir }
    $uninstaller = Join-Path $installDir 'uninstall.exe'
    $shortcuts = @(Get-SumaFileShortcutPaths)
    $settingsDir = Join-Path $env:APPDATA 'com.simplefile.desktop'
    $sentinel = Join-Path $settingsDir ('historical-' + [guid]::NewGuid().ToString('N') + '.txt')
    $report = Join-Path $EvidenceDir "setup-$Location-$Route.json"

    function Get-SetupPackageHash([string]$Path, [string]$Version) {
        if ($Path -notmatch '^[A-Za-z]:\\[^:]+\.exe$' -or [IO.Path]::GetFullPath($Path) -cne $Path -or
            $Version -cnotmatch '^[0-9]+\.[0-9]+\.[0-9]+$') {
            throw "Invalid setup path or version for $Path."
        }
        Assert-LifecycleDirectory ([IO.Path]::GetDirectoryName($Path))
        if ((Get-HistoricalIdentity $Path).Version -cne $Version) { throw "Unexpected Setup version at $Path." }
        Get-HistoricalDigest $Path
    }

    function Invoke-SetupProcess([string]$File, [string]$Digest, [switch]$SpecifyDirectory) {
        Assert-NoSumaFileProcess
        if ((Get-HistoricalDigest $File) -cne $Digest) { throw "The executable changed: $File" }
        # NSIS consumes the rest of the command line as the unquoted /D= path.
        $arguments = if ($SpecifyDirectory) { "/S /D=$installDir" } else { '/S' }
        Write-Host "Running $File $arguments"
        $process = Start-Process -FilePath $File -ArgumentList $arguments -WorkingDirectory $WorkRoot -WindowStyle Hidden -Wait -PassThru
        if ($process.ExitCode -ne 0) { throw "$File exited with code $($process.ExitCode)." }
    }

    function Assert-SetupIsolation {
        Assert-SumaFileUninstallEntriesUnchanged -Scope Machine -Before @() -Label 'Historical setup'
        if ((Test-Path -LiteralPath $msiKey) -or ($Location -eq 'Custom' -and (Test-Path -LiteralPath $defaultDir))) {
            throw 'Unexpected MSI owner or second installation in the default folder.'
        }
    }

    function Assert-SetupAbsent {
        Assert-SetupIsolation
        Assert-SumaFileUninstallEntriesUnchanged -Scope CurrentUser -Before @() -Label 'Historical setup'
        foreach ($path in @($ownerKey, $installDir) + $shortcuts) {
            if (Test-Path -LiteralPath $path) { throw "Expected no existing SumaFile item at $path." }
        }
        foreach ($shortcut in $shortcuts) {
            $legacyLink = Join-Path ([IO.Path]::GetDirectoryName($shortcut)) 'SimpleFile (WinUI).lnk'
            if (Test-Path -LiteralPath $legacyLink) { throw "Found a legacy shortcut at $legacyLink." }
        }
    }

    function Get-SetupOwner([string]$Version) {
        Assert-SetupIsolation
        $entries = @(Get-SumaFileUninstallEntries -Scope CurrentUser)
        if ($entries.Count -ne 1 -or $entries[0].Key -cne $ownerKey) { throw 'Expected one HKCU SumaFile-WinUI owner.' }
        $values = $entries[0].Values
        $quoted = '"' + $uninstaller + '"'
        if ($values.DisplayVersion -cne $Version -or $values.Publisher -cne 'SumaFile Team' -or
            $values.InstallLocation -cne $installDir -or $values.DisplayIcon -cne "$installDir\SumaFile.exe" -or
            $values.UninstallString -cne $quoted -or $values.QuietUninstallString -cne "$quoted /S") {
            throw "Unexpected SumaFile registration for $Version in $installDir."
        }
        Assert-LifecycleDirectory $installDir
        if (Get-ChildItem -LiteralPath $installDir -Force -Recurse -Attributes ReparsePoint | Select-Object -First 1) {
            throw "Linked item in $installDir."
        }
        $files = [ordered]@{}
        foreach ($name in 'SumaFile.exe','simplefile-service.exe','uninstall.exe') {
            $files[$name] = Get-HistoricalDigest (Join-Path $installDir $name)
        }
        $pe = [Diagnostics.FileVersionInfo]::GetVersionInfo("$installDir\SumaFile.exe")
        $numeric = "$($pe.FileMajorPart).$($pe.FileMinorPart).$($pe.FileBuildPart)"
        if ($numeric -cne $Version) { throw "SumaFile.exe version $numeric does not match $Version." }
        Wait-PathsExist $shortcuts 15 'Missing SumaFile shortcuts.'
        Write-Host "Verified HKCU owner and installed files for $Version at $installDir."
        $files
    }

    function Assert-SettingsSurvived {
        Assert-LifecycleDirectory $settingsDir
        if ((Get-HistoricalDigest $sentinel) -cne $settingsHash) { throw 'Roaming settings changed.' }
        Assert-LegacyPluginLocationsUnchanged -Before $legacy
    }

    $programs = Split-Path -Path $defaultDir -Parent
    if (Test-Path -LiteralPath $programs) { Assert-LifecycleDirectory $programs }
    Assert-SetupAbsent
    if (Test-Path -LiteralPath $report) { throw "Evidence already exists: $report" }
    $previousHash = Get-SetupPackageHash $Previous $FromVersion
    $candidateHash = Get-SetupPackageHash $Candidate $ToVersion
    if ($previousHash -ceq $candidateHash -or [version]$FromVersion -ge [version]$ToVersion) {
        throw 'Expected a distinct, newer release.'
    }
    $legacy = Get-LegacyPluginLocationSnapshot
    Invoke-SetupProcess $Previous $previousHash -SpecifyDirectory:($Location -eq 'Custom')
    $old = Get-SetupOwner $FromVersion
    Assert-BundledPlugins -Root (Join-Path $installDir 'plugins')

    Write-Host 'Seeding a user plugin, its approval and data, and a roaming settings sentinel.'
    New-UserPluginSeed -InstallDir $installDir
    $plugin = Join-Path $installDir "plugins\$script:UserPluginSeedId"
    $approval = @{ $script:UserPluginSeedId = @{
        ManifestHash = Get-HistoricalDigest (Join-Path $plugin 'plugin.json')
        SignatureStatus = 'Unsigned'
        State = 'Disabled'
        UpdatedAt = [DateTimeOffset]::UtcNow.ToString('o')
        Folder = $plugin
    }}
    [IO.File]::WriteAllText((Join-Path $installDir 'plugin-approvals.json'), ($approval | ConvertTo-Json))
    $state = Get-AppOwnedPluginState -InstallDir $installDir
    [IO.Directory]::CreateDirectory($settingsDir) | Out-Null
    Assert-LifecycleDirectory $settingsDir
    [guid]::NewGuid().ToString() | Out-File -LiteralPath $sentinel -NoClobber -Encoding ascii
    $settingsHash = Get-HistoricalDigest $sentinel

    Invoke-SetupProcess $Candidate $candidateHash -SpecifyDirectory:($Route -eq 'Explicit')
    $new = Get-SetupOwner $ToVersion
    if ($old['SumaFile.exe'] -ceq $new['SumaFile.exe']) { throw 'The upgrade left the old application bytes.' }
    Assert-AppOwnedPluginStateUnchanged -InstallDir $installDir -Before $state
    Assert-SettingsSurvived
    Assert-BundledPlugins -Root (Join-Path $installDir 'plugins')
    foreach ($id in $script:MarketplacePackages.Values) {
        if (Test-Path -LiteralPath "$installDir\plugins\.sumafile-setup\$id") {
            throw "Upgrade silently enabled the optional plugin $id."
        }
    }
    if (Test-Path -LiteralPath "$installDir\tools\7zip") { throw 'Obsolete 7-Zip tools survived the upgrade.' }
    Write-Host 'Verified bundled plugins, user plugin bytes, approvals, data and roaming settings after upgrade.'

    # Recheck ownership immediately before removal. Never execute a command from the registry.
    $verified = Get-SetupOwner $ToVersion
    if (@(Get-PluginStateChanges $new $verified).Count) { throw 'Installed files changed before uninstall.' }
    Invoke-SetupProcess $uninstaller $new['uninstall.exe']
    Wait-FolderGone -Path $installDir -TimeoutSeconds 60
    Wait-ShortcutsGone -Paths $shortcuts
    Assert-SetupAbsent
    Assert-SettingsSurvived
    Write-Host 'Verified removal of the NSIS owner, installation and shortcuts, with roaming settings intact.'
    [ordered]@{
        Location = $Location; Route = $Route; InstallDir = $installDir; RegistryKey = $ownerKey
        Status = 'Passed'; FromVersion = $FromVersion; ToVersion = $ToVersion
        PreviousSha256 = $previousHash; CandidateSha256 = $candidateHash
        Before = $old; After = $new; PreservedPluginState = $state
        SettingsSha256 = $settingsHash; Uninstalled = $true; CleanupVerified = $true
    } | ConvertTo-Json -Depth 5 | Out-File -LiteralPath $report -Encoding utf8 -NoClobber
}
