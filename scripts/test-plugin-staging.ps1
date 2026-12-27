#requires -Version 5.1
# Tests scripts/lib/plugin-staging.ps1's bundled.json writer and checker with two fake plugins in a temp root:
# the list is valid JSON without a BOM for more than one plugin, and the checker reports a stale hash and a
# missing id. Cases 8, 11 and 13 use the selected configuration's existing plugins and marketplace folders.
# Prepare them first with scripts/build-plugins.ps1 -Configuration Debug or Release. These checks exercise
# installer staging on disposable copies. They do not verify the original plugin archive.
# Prints "Plugin staging tests passed." or throws.
[CmdletBinding()]
param([ValidateSet('Debug', 'Release')][string]$Configuration = 'Debug')
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3.0
. (Join-Path $PSScriptRoot 'lib\plugin-staging.ps1')

function Assert-Throws([scriptblock]$Action, [string]$Expected, [string]$Case) {
    $message = $null
    try { & $Action } catch { $message = $_.Exception.Message }
    if ($null -eq $message) { throw "${Case}: expected an error containing '$Expected', but nothing was thrown." }
    if (-not $message.Contains($Expected)) { throw "${Case}: expected an error containing '$Expected', got: $message" }
}

$ids = @('com.example.one', 'com.example.two')
$tmp = Join-Path ([System.IO.Path]::GetTempPath()) ('sumafile-staging-test-' + [guid]::NewGuid().ToString('N'))
try {
    $utf8 = New-Object System.Text.UTF8Encoding $false
    foreach ($id in $ids) {
        $dir = Join-Path $tmp $id
        New-Item -ItemType Directory -Force -Path $dir | Out-Null
        [System.IO.File]::WriteAllText((Join-Path $dir 'plugin.json'), "{`"id`":`"$id`",`"name`":`"$id`"}", $utf8)
    }
    $listPath = Join-Path $tmp 'bundled.json'

    # 1. Written without a BOM.
    Write-BundledPluginList -Root $tmp -PluginIds $ids
    $bytes = [System.IO.File]::ReadAllBytes($listPath)
    if ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF) {
        throw "Case 1: $listPath starts with a UTF-8 BOM."
    }

    # 2. Valid JSON with exactly two entries, in order, each with its manifest hash.
    $list = [System.Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json
    $entries = @($list.plugins)
    if ($entries.Count -ne 2) { throw "Case 2: expected 2 entries, got $($entries.Count)." }
    for ($i = 0; $i -lt $ids.Count; $i++) {
        $expectedHash = Get-PluginStagingSha256 (Join-Path (Join-Path $tmp $ids[$i]) 'plugin.json')
        if ($entries[$i].id -cne $ids[$i]) { throw "Case 2: entry $i has id '$($entries[$i].id)'; expected $($ids[$i])." }
        if ($entries[$i].manifestSha256 -cne $expectedHash) {
            throw "Case 2: entry $i has hash '$($entries[$i].manifestSha256)'; expected $expectedHash."
        }
    }

    # 3. The checker accepts it.
    Assert-BundledPluginList -Root $tmp -PluginIds $ids

    # 4. A changed manifest no longer matches its listed hash.
    [System.IO.File]::WriteAllText((Join-Path (Join-Path $tmp 'com.example.two') 'plugin.json'), '{"id":"com.example.two","changed":true}', $utf8)
    Assert-Throws { Assert-BundledPluginList -Root $tmp -PluginIds $ids } 'hashes to' 'Case 4'

    # 5. With the list rewritten, an id it does not list is reported before hashes and the count.
    Write-BundledPluginList -Root $tmp -PluginIds $ids
    Assert-Throws { Assert-BundledPluginList -Root $tmp -PluginIds @('com.example.one', 'com.example.two', 'com.example.three') } `
        'does not list com.example.three' 'Case 5'

    # 6. A one-plugin list passes, and the count check still sees the extra entry.
    Assert-Throws { Assert-BundledPluginList -Root $tmp -PluginIds @('com.example.one') } 'lists 2 plugins; expected 1.' 'Case 6'
    Write-BundledPluginList -Root $tmp -PluginIds @('com.example.one')
    Assert-BundledPluginList -Root $tmp -PluginIds @('com.example.one')
} finally {
    if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Recurse -Force }
}

# 7. Both configurations must use the verified imported set. Include tools and licenses.
$repo = Get-PluginStagingRepoRoot
$stage = Join-Path $repo "target\plugin-stage\$Configuration"
$plugins = Join-Path $stage 'plugins'
$bundledIds = @($script:BundledPluginIds)
if (($bundledIds -join ',') -cne 'com.sumafile.sevenzip,com.sumafile.remote,com.sumafile.git') { throw 'Case 7: bundled IDs changed.' }
foreach ($config in 'Debug','Release') {
    foreach ($id in $bundledIds) {
        $sources = Get-BundledPluginSources -Id $id -Configuration $config
        foreach ($name in $sources.Keys) {
            if ($sources[$name] -ne (Join-Path $repo "target\plugin-stage\$config\plugins\$id\$name")) {
                throw "Case 7: wrong staging source for $id $name."
            }
        }
    }
}
Assert-Throws { Get-BundledPluginSources -Id 'com.example.arbitrary' } 'Unknown bundled plugin' 'Case 7'

# 8. App-owned plugin items in an install folder: everything the app writes beside its bundled plugins. A clean
# staged install folder has none; the user's plugins, the installer's dot folders, plugin data, the approvals file
# and the plugin log are each listed once, sorted. The state check sees a changed and a deleted file.
$install = Join-Path ([System.IO.Path]::GetTempPath()) ('sumafile-app-owned-test-' + [guid]::NewGuid().ToString('N'))
try {
    $utf8 = New-Object System.Text.UTF8Encoding $false
    $installPlugins = Join-Path $install 'plugins'
    Copy-Item -LiteralPath $plugins -Destination $installPlugins -Recurse
    Assert-BundledPlugins -Root $installPlugins
    Assert-BundledPluginsFresh -Root $installPlugins -Configuration $Configuration
    $clean = @(Get-AppOwnedPluginItems -InstallDir $install)
    if ($clean.Count -ne 0) { throw "Case 8: a clean staged install folder lists app-owned items: [$($clean -join ', ')]." }

    $userPlugin = Join-Path $installPlugins 'com.example.user'
    New-Item -ItemType Directory -Force -Path $userPlugin | Out-Null
    [System.IO.File]::WriteAllText((Join-Path $userPlugin 'plugin.json'), '{"id":"com.example.user"}', $utf8)
    New-Item -ItemType Directory -Force -Path (Join-Path $installPlugins '.com.example.user.installing-x') | Out-Null
    $dataFile = Join-Path (Join-Path (Join-Path $install 'plugins-data') 'x') 'a.txt'
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dataFile) | Out-Null
    [System.IO.File]::WriteAllText($dataFile, 'data', $utf8)
    foreach ($name in @('plugin-approvals.json', 'plugins.log', 'plugins.log.1')) {
        [System.IO.File]::WriteAllText((Join-Path $install $name), $name, $utf8)
    }
    $expectedItems = @('plugin-approvals.json', 'plugins-data', 'plugins.log', 'plugins.log.1',
        'plugins\.com.example.user.installing-x', 'plugins\com.example.user')
    $items = @(Get-AppOwnedPluginItems -InstallDir $install)
    if (($items -join '|') -cne ($expectedItems -join '|')) {
        throw "Case 8: app-owned items are [$($items -join ', ')]; expected [$($expectedItems -join ', ')]."
    }
    # The approval store's interrupted writes are app-owned too.
    $approvalsTmp = Join-Path $install 'plugin-approvals.json.1234.0a1b.tmp'
    [System.IO.File]::WriteAllText($approvalsTmp, 'tmp', $utf8)
    $withTmp = @(Get-AppOwnedPluginItems -InstallDir $install)
    if ($withTmp -cnotcontains 'plugin-approvals.json.1234.0a1b.tmp' -or $withTmp.Count -ne 7) {
        throw "Case 8: with an approvals temp file the items are [$($withTmp -join ', ')]."
    }
    Remove-Item -LiteralPath $approvalsTmp -Force

    $before = Get-AppOwnedPluginState -InstallDir $install
    $again = Get-AppOwnedPluginState -InstallDir $install
    if (@($before.Keys).Count -eq 0 -or (@($before.Keys) -join '|') -cne (@($again.Keys) -join '|')) {
        throw "Case 8: the app-owned state is not stable: [$(@($before.Keys) -join ', ')] then [$(@($again.Keys) -join ', ')]."
    }
    Assert-AppOwnedPluginStateUnchanged -InstallDir $install -Before $before

    [System.IO.File]::WriteAllText($dataFile, 'changed', $utf8)
    Assert-Throws { Assert-AppOwnedPluginStateUnchanged -InstallDir $install -Before $before } 'plugins-data\x\a.txt' 'Case 8 (changed)'
    Assert-Throws { Assert-AppOwnedPluginStateUnchanged -InstallDir $install -Before $before } "App-owned plugin files changed under $install" 'Case 8 (message)'

    $before = Get-AppOwnedPluginState -InstallDir $install
    Remove-Item -LiteralPath (Join-Path $install 'plugins.log') -Force
    # The exact change, so a match on plugins.log.1 (still there) cannot pass for it.
    Assert-Throws { Assert-AppOwnedPluginStateUnchanged -InstallDir $install -Before $before } 'plugins.log (removed)' 'Case 8 (deleted)'
} finally {
    if (Test-Path -LiteralPath $install) { Remove-Item -LiteralPath $install -Recurse -Force }
}

# 9. The pre-release plugin locations under %LOCALAPPDATA%\SumaFile, here a temp stand-in. The paths are built from
# segments, so no script holds a literal the packaging check forbids.
$localAppData = Join-Path ([System.IO.Path]::GetTempPath()) ('sumafile-legacy-test-' + [guid]::NewGuid().ToString('N'))
try {
    New-Item -ItemType Directory -Force -Path $localAppData | Out-Null
    $empty = Get-LegacyPluginLocationSnapshot -LocalAppData $localAppData
    if (@($empty.Keys).Count -ne 0) { throw "Case 9: a snapshot without a SumaFile folder is [$(@($empty.Keys) -join ', ')]." }
    Assert-LegacyPluginLocationsUnchanged -Before $empty -LocalAppData $localAppData

    $sumaFile = Join-Path $localAppData 'SumaFile'
    $legacyLog = Join-Path $sumaFile 'plugins.log'
    $legacyData = Join-Path $sumaFile 'plugins-data'
    New-Item -ItemType Directory -Force -Path (Join-Path $legacyData 'y') | Out-Null
    New-Item -ItemType Directory -Force -Path (Join-Path (Join-Path $sumaFile 'plugins') 'com.example.old') | Out-Null
    [System.IO.File]::WriteAllText($legacyLog, "old line`r`n", $utf8)
    [System.IO.File]::WriteAllText((Join-Path $sumaFile 'plugin-approvals.json'), '{}', $utf8)
    # The app's own files beside them are not plugin locations.
    [System.IO.File]::WriteAllText((Join-Path $sumaFile 'startup-timing.log'), 'timing', $utf8)

    $before = Get-LegacyPluginLocationSnapshot -LocalAppData $localAppData
    $expectedLegacy = @('plugin-approvals.json', 'plugins', 'plugins-data', 'plugins-data\y', 'plugins.log', 'plugins\com.example.old')
    $legacyKeys = @($before.Keys | Sort-Object)
    if (($legacyKeys -join '|') -cne (@($expectedLegacy | Sort-Object) -join '|')) {
        throw "Case 9: the legacy snapshot is [$($legacyKeys -join ', ')]; expected [$($expectedLegacy -join ', ')]."
    }
    Assert-LegacyPluginLocationsUnchanged -Before $before -LocalAppData $localAppData
    [System.IO.File]::WriteAllText((Join-Path $sumaFile 'startup-timing.log'), 'timing, longer', $utf8)
    Assert-LegacyPluginLocationsUnchanged -Before $before -LocalAppData $localAppData

    [System.IO.File]::AppendAllText($legacyLog, "new line`r`n", $utf8)
    Assert-Throws { Assert-LegacyPluginLocationsUnchanged -Before $before -LocalAppData $localAppData } 'plugins.log (changed)' 'Case 9 (log)'
    Assert-Throws { Assert-LegacyPluginLocationsUnchanged -Before $before -LocalAppData $localAppData } `
        'The app changed a pre-release plugin location under %LOCALAPPDATA%\SumaFile: ' 'Case 9 (message)'

    $before = Get-LegacyPluginLocationSnapshot -LocalAppData $localAppData
    New-Item -ItemType Directory -Force -Path (Join-Path $legacyData 'x') | Out-Null
    Assert-Throws { Assert-LegacyPluginLocationsUnchanged -Before $before -LocalAppData $localAppData } 'plugins-data\x' 'Case 9 (folder)'
} finally {
    if (Test-Path -LiteralPath $localAppData) { Remove-Item -LiteralPath $localAppData -Recurse -Force }
}

# 10. The installer smokes' helpers: the user plugin seed, the folder-gone wait, the quick folder snapshot and the
# launcher's refusal of an executable outside its smoke root. Nothing is installed or started.
$smoke = Join-Path ([System.IO.Path]::GetTempPath()) ('sumafile-installer-helpers-test-' + [guid]::NewGuid().ToString('N'))
try {
    $utf8 = New-Object System.Text.UTF8Encoding $false
    $seedInstall = Join-Path $smoke 'install'
    New-Item -ItemType Directory -Force -Path $seedInstall | Out-Null
    New-UserPluginSeed -InstallDir $seedInstall
    $seeded = Get-AppOwnedPluginState -InstallDir $seedInstall
    $seededFiles = @($seeded.Keys | Where-Object { [string]$seeded[$_] -cne '<dir>' } | Sort-Object)
    $expectedSeedFiles = @('plugin-approvals.json', 'plugins-data\com.example.smoke-user\data.txt',
        'plugins\com.example.smoke-user\payload.txt', 'plugins\com.example.smoke-user\plugin.json') | Sort-Object
    if (($seededFiles -join '|') -cne ($expectedSeedFiles -join '|')) {
        throw "Case 10: the seeded app-owned files are [$($seededFiles -join ', ')]; expected [$($expectedSeedFiles -join ', ')]."
    }
    $approvalsText = [System.IO.File]::ReadAllText((Join-Path $seedInstall 'plugin-approvals.json'))
    if ($approvalsText -cne '{}') { throw "Case 10: a seed without approvals writes '{}', got '$approvalsText'." }
    # An approvals file the app already wrote is kept.
    [System.IO.File]::WriteAllText((Join-Path $seedInstall 'plugin-approvals.json'), '{"kept":true}', $utf8)
    New-UserPluginSeed -InstallDir $seedInstall
    $approvalsText = [System.IO.File]::ReadAllText((Join-Path $seedInstall 'plugin-approvals.json'))
    if ($approvalsText -cne '{"kept":true}') { throw "Case 10: the seed replaced an existing approvals file: '$approvalsText'." }

    # Wait-FolderGone returns at once for a missing folder and throws within its timeout for one that stays.
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    Wait-FolderGone -Path (Join-Path $smoke 'never-created') -TimeoutSeconds 30
    if ($watch.Elapsed.TotalSeconds -ge 2) { throw "Case 10: Wait-FolderGone took $($watch.Elapsed.TotalSeconds) s for a missing folder." }
    $watch.Restart()
    Assert-Throws { Wait-FolderGone -Path $seedInstall -TimeoutSeconds 1 } "$seedInstall still exists 1 s after uninstall: " 'Case 10 (stays)'
    Assert-Throws { Wait-FolderGone -Path $seedInstall -TimeoutSeconds 1 } 'plugins\com.example.smoke-user' 'Case 10 (entries)'
    if ($watch.Elapsed.TotalSeconds -ge 10) { throw "Case 10: Wait-FolderGone overran its 1 s timeout: $($watch.Elapsed.TotalSeconds) s." }

    # Get-FolderSnapshot: empty for a missing folder; a length change, a time change and an added file are named.
    $missing = Get-FolderSnapshot -Path (Join-Path $smoke 'never-created')
    if (@($missing.Keys).Count -ne 0) { throw "Case 10: the snapshot of a missing folder is [$(@($missing.Keys) -join ', ')]." }
    $snapDir = Join-Path $smoke 'snap'
    New-Item -ItemType Directory -Force -Path (Join-Path $snapDir 'sub') | Out-Null
    $snapFile = Join-Path (Join-Path $snapDir 'sub') 'a.txt'
    [System.IO.File]::WriteAllText($snapFile, 'one', $utf8)
    $snapBefore = Get-FolderSnapshot -Path $snapDir
    if ((@($snapBefore.Keys) -join '|') -cne 'sub|sub\a.txt' -or [string]$snapBefore['sub'] -cne '<dir>') {
        throw "Case 10: the folder snapshot is [$(@($snapBefore.Keys) -join ', ')]."
    }
    Assert-FolderSnapshotUnchanged -Path $snapDir -Before $snapBefore -Label 'Case 10 folder'
    [System.IO.File]::WriteAllText($snapFile, 'longer', $utf8)
    Assert-Throws { Assert-FolderSnapshotUnchanged -Path $snapDir -Before $snapBefore -Label 'Case 10 folder' } `
        "Case 10 folder changed under ${snapDir}: sub\a.txt (changed)" 'Case 10 (length)'
    $snapBefore = Get-FolderSnapshot -Path $snapDir
    [System.IO.File]::SetLastWriteTimeUtc($snapFile, [datetime]::UtcNow.AddMinutes(-5))
    Assert-Throws { Assert-FolderSnapshotUnchanged -Path $snapDir -Before $snapBefore -Label 'Case 10 folder' } 'sub\a.txt (changed)' 'Case 10 (time)'
    $snapBefore = Get-FolderSnapshot -Path $snapDir
    [System.IO.File]::WriteAllText((Join-Path $snapDir 'b.txt'), 'new', $utf8)
    Assert-Throws { Assert-FolderSnapshotUnchanged -Path $snapDir -Before $snapBefore -Label 'Case 10 folder' } 'b.txt (added)' 'Case 10 (added)'

    # Start-InstalledSumaFile launches only an app under its smoke root. The outside executable is a path that does
    # not exist, so a broken refusal could start nothing either.
    $outsideExe = Join-Path (Join-Path ([System.IO.Path]::GetTempPath()) ('sumafile-outside-' + [guid]::NewGuid().ToString('N'))) 'SumaFile.exe'
    Assert-Throws { Start-InstalledSumaFile -Exe $outsideExe -SmokeRoot $smoke } 'outside the smoke root' 'Case 10 (outside)'
    # A sibling folder whose name only starts with the smoke root's is outside it too.
    Assert-Throws { Start-InstalledSumaFile -Exe ($smoke + '-other\SumaFile.exe') -SmokeRoot $smoke } 'outside the smoke root' 'Case 10 (prefix)'
} finally {
    if (Test-Path -LiteralPath $smoke) { Remove-Item -LiteralPath $smoke -Recurse -Force }
}

# 11. The freshness test must detect a modified UI and a modified bundled tool.
$probe = Join-Path ([IO.Path]::GetTempPath()) ('plugin-fresh-' + [guid]::NewGuid().ToString('N'))
try {
    Copy-Item -LiteralPath $plugins -Destination $probe -Recurse
    foreach ($item in 'com.sumafile.git\SumaFile.Git.dll','com.sumafile.sevenzip\7za.exe') {
        [IO.File]::AppendAllText((Join-Path $probe $item), 'changed')
        $id = Split-Path -Parent $item
        Assert-Throws { Assert-BundledPluginsFresh -Root $probe -Configuration $Configuration } "Bundled plugin $id in $probe is stale" 'Case 11'
        Copy-Item -LiteralPath (Join-Path $plugins $item) -Destination (Join-Path $probe $item) -Force
        Assert-BundledPluginsFresh -Root $probe -Configuration $Configuration
    }
} finally {
    if (Test-Path -LiteralPath $probe) { Remove-Item -LiteralPath $probe -Recurse -Force }
}

# 12. Only the three optional, separately approved managed packages belong in marketplace.
$optional = @('TextInspector', 'FileMix', 'IntelligentAutoTagger')
$catalog = Join-Path ([System.IO.Path]::GetTempPath()) ('sumafile-catalog-test-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $catalog | Out-Null
try {
    Assert-Throws { Assert-MarketplacePackages -Root $catalog } 'Missing marketplace package' 'Case 12 missing'
    foreach ($short in $optional) {
        if ($short -eq 'IntelligentAutoTagger') {
            Assert-Throws { Assert-MarketplacePackages -Root $catalog } 'SumaFile.IntelligentAutoTagger.sfplugin' 'Case 12 missing tagger'
        }
        $assembly = "SumaFile.$short"
        $zip = [System.IO.Compression.ZipFile]::Open((Join-Path $catalog "$assembly.sfplugin"), 'Create')
        try {
            foreach ($name in @('plugin.json', "$assembly.deps.json", "$assembly.dll")) {
                $writer = [System.IO.StreamWriter]::new($zip.CreateEntry($name).Open())
                try {
                    $writer.Write((@{ id = "com.sumafile.$($short.ToLowerInvariant())"; ui = @{ assembly = "$assembly.dll" } } | ConvertTo-Json))
                } finally { $writer.Dispose() }
            }
        } finally { $zip.Dispose() }
    }
    Assert-MarketplacePackages -Root $catalog
    $zip = [System.IO.Compression.ZipFile]::Open((Join-Path $catalog 'SumaFile.IntelligentAutoTagger.sfplugin'), 'Update')
    try { $null = $zip.CreateEntry('model_quantized.onnx') } finally { $zip.Dispose() }
    Assert-Throws { Assert-MarketplacePackages -Root $catalog } 'Unexpected marketplace package contents' 'Case 12 extra'
} finally {
    foreach ($short in $optional) {
        [System.IO.File]::Delete((Join-Path $catalog "SumaFile.$short.sfplugin"))
    }
    [System.IO.Directory]::Delete($catalog)
}

# 13. Installer staging must preserve all three files from each actual marketplace package.
$setup = Join-Path ([IO.Path]::GetTempPath()) ('sumafile-setup-test-' + [guid]::NewGuid().ToString('N'))
try {
    $marketplace = Join-Path $stage 'marketplace'
    New-SetupPluginStage -Marketplace $marketplace -Destination $setup
    $optionalIds = foreach ($short in $optional) {
        $id = "com.sumafile.$($short.ToLowerInvariant())"
        $package = [IO.Compression.ZipFile]::OpenRead((Join-Path $marketplace "SumaFile.$short.sfplugin"))
        try {
            foreach ($entry in $package.Entries) {
                $stream = $entry.Open()
                $sha = [Security.Cryptography.SHA256]::Create()
                try { $hash = [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') }
                finally { $sha.Dispose(); $stream.Dispose() }
                $path = Join-Path (Join-Path $setup $id) $entry.Name
                if ((Get-PluginStagingSha256 $path) -ne $hash) { throw "Case 13: staged bytes differ at $path." }
            }
        } finally { $package.Dispose() }
        $id
    }
    Assert-BundledPluginList -Root $setup -PluginIds $optionalIds
} finally {
    if (Test-Path -LiteralPath $setup) { Remove-Item -LiteralPath $setup -Recurse -Force }
}

Write-Host 'Plugin staging tests passed.'
