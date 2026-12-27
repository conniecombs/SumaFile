#requires -Version 7.2
# Interpret compiled rows independently of the WiX harvest. Extraction alone
# includes all features and cannot show which files a user can deselect.
function Assert-MsiUpgradeRows($Rows, [string]$Version) {
    # MajorUpgrade migrates older features (1) and only detects newer products (2).
    $older = @($Rows | Where-Object ActionProperty -CEQ 'WIX_UPGRADE_DETECTED')
    $newer = @($Rows | Where-Object ActionProperty -CEQ 'WIX_DOWNGRADE_DETECTED')
    if ($Rows.Count -ne 2 -or $older.Count -ne 1 -or $newer.Count -ne 1 -or
        $older[0].VersionMin -or $older[0].VersionMax -cne $Version -or $older[0].Attributes -ne '1' -or
        $newer[0].VersionMax -or $newer[0].VersionMin -cne $Version -or $newer[0].Attributes -ne '2') {
        throw "Unexpected MSI upgrade bounds or migration flags for $Version."
    }
    foreach ($row in $Rows) {
        if ($row.UpgradeCode -ine $script:HistoricalUpgradeCode -or $row.Language -or $row.Remove) {
            throw 'Unexpected MSI upgrade scope.'
        }
    }
}

function Get-MsiTargetName([string]$Name) {
    # Directory.DefaultDir may specify target:source, then short|long names.
    $leaf = $Name.Split(':')[0].Split('|')[-1]
    if (!$leaf -or $leaf -match '[\\/]|[. ]$') { throw "Invalid MSI target name: $Name" }
    $leaf
}

function Get-MsiFilePath($Directories, [string]$Directory, [string]$Name) {
    $path = Get-MsiTargetName $Name
    $visited = [Collections.Generic.HashSet[string]]::new()
    while ($Directory -cne 'INSTALLDIR') {
        if (!$visited.Add($Directory) -or !$Directories.ContainsKey($Directory)) {
            throw "Broken MSI directory chain at $Directory for $path."
        }
        $row = $Directories[$Directory]
        $path = (Get-MsiTargetName $row.DefaultDir) + '/' + $path
        $Directory = $row.Directory_Parent
    }
    $path
}

function Get-MsiFeatureMap($Tables, [string]$Version) {
    Assert-MsiUpgradeRows $Tables.Upgrade $Version
    $defaults = @(Get-LifecycleFeatures 'Default')
    $optional = @(Get-MsiFeaturesForVersion $Version)
    $expected = @('MainFeature') + $optional
    if ($Tables.InstallLevel -ne '1' -or $Tables._Tables.Name -contains 'Condition' -or
        $Tables.Feature.Count -ne $expected.Count) { throw 'Unexpected MSI feature inventory or install level.' }
    $counts = [ordered]@{}
    foreach ($row in $Tables.Feature) {
        $feature = $row.Feature
        $main = $feature -ceq 'MainFeature'
        $level = if ($main -or $feature -cin $defaults) { '1' } else { '2' }
        # Disallow advertisement (8) everywhere and absence (16) for the host.
        $flags = if ($main) { '24' } else { '8' }
        $parent = if ($main) { '' } else { 'MainFeature' }
        if ($feature -cnotin $expected -or $counts.Contains($feature) -or $row.Feature_Parent -cne $parent -or
            $row.Level -ne $level -or $row.Attributes -ne $flags) { throw "Invalid MSI feature: $feature." }
        $counts.Add($feature, 0)
    }

    $folders = @{}
    foreach ($feature in $optional) {
        $id = 'com.sumafile.' + $feature.ToLowerInvariant()
        $prefix = if ($id -cin $script:BundledPluginIds) { 'plugins' } else { "plugins/$script:SetupPluginFolder" }
        $folders.Add("$prefix/$id", $feature)
    }
    $dirs = @{}
    foreach ($row in $Tables.Directory) { $dirs.Add($row.Directory, $row) }
    if (!$dirs.ContainsKey('INSTALLDIR') -or $dirs.INSTALLDIR.Directory_Parent -cne 'LocalProgramsFolder' -or
        (Get-MsiTargetName $dirs.INSTALLDIR.DefaultDir) -cne 'SumaFile-WinUI' -or
        !$dirs.ContainsKey('LocalProgramsFolder') -or $dirs.LocalProgramsFolder.Directory_Parent -cne 'LocalAppDataFolder' -or
        (Get-MsiTargetName $dirs.LocalProgramsFolder.DefaultDir) -cne 'Programs') {
        throw 'Unexpected MSI application directory.'
    }
    $owners = @{}
    foreach ($link in $Tables.FeatureComponents) {
        if ($link.Feature_ -cnotin $expected -or $owners.ContainsKey($link.Component_)) {
            throw "Ambiguous MSI feature owner for $($link.Component_)."
        }
        $owners.Add($link.Component_, $link.Feature_)
    }
    $components = @{}
    foreach ($row in $Tables.Component) {
        if ($row.Condition -or !$owners.ContainsKey($row.Component)) {
            throw "Conditional or unowned MSI component: $($row.Component)."
        }
        $components.Add($row.Component, $row.Directory_)
    }
    if ($owners.Count -ne $components.Count) { throw 'Unknown MSI component reference.' }
    foreach ($id in 'ApplicationShortcut','InstallDirMemory') {
        if ($owners[$id] -cne 'MainFeature') { throw "MSI $id must belong to MainFeature." }
    }
    $catalogs = @('plugins/bundled.json', "plugins/$script:SetupPluginFolder/bundled.json")
    $files = [ordered]@{}
    foreach ($file in $Tables.File) {
        $path = Get-MsiFilePath $dirs $components[$file.Component_] $file.FileName
        $feature = 'MainFeature'
        if ($path -like 'plugins/*' -and $path -cnotin $catalogs) {
            $folder = $path.Substring(0, $path.LastIndexOf('/'))
            $feature = $folders[$folder]
            if (!$feature) { throw "Unrecognized MSI plugin path: $path." }
        }
        if ($owners[$file.Component_] -cne $feature) { throw "Wrong MSI owner for $path. Expected $feature." }
        $files.Add($path, $feature)
        $counts[$feature]++
    }
    $required = @('SumaFile.exe','simplefile-service.exe') + $catalogs
    foreach ($folder in $folders.Keys) { $required += "$folder/plugin.json" }
    foreach ($feature in $optional) {
        if ($feature -cnotin $defaults) { $required += "marketplace/SumaFile.$feature.sfplugin" }
    }
    foreach ($path in $required) {
        if (!$files.Contains($path)) { throw "Missing MSI file: $path." }
    }
    [pscustomobject]@{ DefaultFeatures = $defaults; FileCounts = $counts; Files = $files }
}
