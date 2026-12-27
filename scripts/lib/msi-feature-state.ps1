#requires -Version 5.1
# Dot-source after wix-msi.ps1 and plugin-staging.ps1. Query the registered
# product without launching it or asking Windows Installer to configure it.
function Get-MsiFeatureStates([string]$ProductCode, [string[]]$Features) {
    $installer = New-Object -ComObject WindowsInstaller.Installer
    try {
        $states = @{}
        foreach ($feature in $Features) {
            $states[$feature] = [int](Invoke-MsiComMember $installer 'FeatureState' GetProperty @($ProductCode, $feature))
        }
        $states
    }
    finally { [void][System.Runtime.InteropServices.Marshal]::ReleaseComObject($installer) }
}

function Assert-MsiPluginItem([string]$Path, [bool]$Directory) {
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
    if ($item.PSIsContainer -ne $Directory -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Unexpected MSI plugin item at $Path."
    }
}

function Get-MsiPluginFileHashes([string]$Directory) {
    # The six managed plugin folders are flat. Also reject extra files, links
    # and empty subdirectories without descending into a user-controlled tree.
    Assert-MsiPluginItem $Directory $true
    $files = @{}
    foreach ($file in Get-ChildItem -LiteralPath $Directory -Force -ErrorAction Stop) {
        Assert-MsiPluginItem $file.FullName $false
        $files[$file.Name] = Get-PluginStagingSha256 $file.FullName
    }
    if (!$files.ContainsKey('plugin.json')) { throw "Missing manifest in $Directory." }
    $files
}

function Get-LifecycleFeatures([string]$Profile) {
    switch -Exact ($Profile) {
        'Default' { 'SevenZip','Remote','Git' }
        'Custom'  { 'SevenZip','TextInspector','FileMix' }
        'Minimal' { return }
        'All'     { 'SevenZip','Remote','Git','TextInspector','FileMix','IntelligentAutoTagger' }
        default   { throw "Unknown MSI feature profile: $Profile" }
    }
}

# Keep the same feature contract in the host's read-only table check and
# in the guest's check of Windows Installer's registered feature states.
function Get-MsiFeaturesForVersion([version]$Version) {
    Get-LifecycleFeatures 'All' | Where-Object {
        $_ -cne 'IntelligentAutoTagger' -or $Version -gt [version]'0.8.5'
    }
}

function Assert-MsiFeatureSelection {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][string]$ProductCode,
        [Parameter(Mandatory = $true)][string]$InstallDir,
        [Parameter(Mandatory = $true)][string]$PayloadDir,
        [AllowEmptyCollection()][ValidateNotNull()][string[]]$SelectedFeatures = @(Get-LifecycleFeatures 'Default'),
        [string]$SetupPluginsDir = (Join-Path (Split-Path -Parent $PayloadDir) 'wix\setup-plugins'),
        [ValidateNotNullOrEmpty()][string[]]$AvailableFeatures = @(Get-LifecycleFeatures 'All')
    )
    # Query only features authored into this version. Older products have no
    # IntelligentAutoTagger feature. Unknown or repeated names are not valid.
    $optional = $AvailableFeatures
    $known = @(Get-LifecycleFeatures 'All')
    if (@($optional | Sort-Object -Unique).Count -ne $optional.Count -or
        @($optional | Where-Object { $_ -cnotin $known }).Count) {
        throw 'Invalid MSI feature inventory.'
    }
    foreach ($name in $SelectedFeatures) {
        if ($optional -cnotcontains $name) { throw "Unknown optional MSI feature '$name'." }
    }
    $features = @('MainFeature') + $optional
    $states = Get-MsiFeatureStates $ProductCode $features
    foreach ($name in $features) {
        # INSTALLSTATE_LOCAL = 3, INSTALLSTATE_ABSENT = 2. Advertised, broken
        # and unknown states must never count as a deliberate omission.
        $expected = if ($name -eq 'MainFeature' -or $name -cin $SelectedFeatures) { 3 } else { 2 }
        if ($states[$name] -ne $expected) {
            throw "MSI $ProductCode feature $name has state $($states[$name]), expected $expected."
        }
    }

    # Both catalogs belong to MainFeature, even when no plugins are selected.
    $plugins = Join-Path $InstallDir 'plugins'
    $sources = [ordered]@{
        $plugins = Join-Path $PayloadDir 'plugins'
        (Join-Path $plugins $script:SetupPluginFolder) = $SetupPluginsDir
    }
    foreach ($target in $sources.Keys) {
        Assert-MsiPluginItem $target $true
        $list = Join-Path $target $script:BundledListFileName
        Assert-MsiPluginItem $list $false
        $original = Join-Path $sources[$target] $script:BundledListFileName
        if ((Get-PluginStagingSha256 $list) -cne (Get-PluginStagingSha256 $original)) {
            throw "Installed plugin catalog differs from the MSI inputs at $list."
        }
    }
    foreach ($name in $optional) {
        $id = 'com.sumafile.' + $name.ToLowerInvariant()
        $target = if ($id -cin $script:BundledPluginIds) { $plugins } else { Join-Path $plugins $script:SetupPluginFolder }
        $folder = Join-Path $target $id
        if ($name -cnotin $SelectedFeatures) {
            if (Test-Path -LiteralPath $folder -ErrorAction Stop) { throw "Unselected $name left $folder." }
            continue
        }
        $source = Get-MsiPluginFileHashes (Join-Path $sources[$target] $id)
        $installed = Get-MsiPluginFileHashes $folder
        $changes = @(Get-PluginStateChanges $source $installed)
        if ($changes.Count) { throw "Installed $name files differ from the MSI inputs at $folder. $($changes -join ', ')" }
    }
}
