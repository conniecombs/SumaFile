# Manifest-only input for the offscreen desktop. Never copy a plugin binary.
. (Join-Path $PSScriptRoot 'plugin-staging.ps1')

function Copy-PilotMenuManifests([string] $Source, [string] $Stage) {
    if ($Source -notmatch '^[a-z]:[\\/]' -or
        [IO.DriveInfo]::new([IO.Path]::GetPathRoot($Source)).DriveType -ne 'Fixed') {
        throw 'Menu manifests require an absolute path on a fixed local drive.'
    }
    $sourceRoot = [IO.DirectoryInfo]::new($Source)
    for ($p = $sourceRoot; $null -ne $p; $p = $p.Parent) {
        if (!$p.Exists -or $p.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw 'Missing or linked menu input path.'
        }
    }
    $output = Join-Path $Stage 'menu-manifests'
    New-Item -ItemType Directory -Path $output -ErrorAction Stop | Out-Null
    $files = @('bundled.json')
    foreach ($id in $script:BundledPluginIds) {
        $folder = Get-Item -LiteralPath (Join-Path $Source $id) -Force -ErrorAction Stop
        if (!$folder.PSIsContainer -or $folder.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Missing or linked plugin folder for $id."
        }
        New-Item -ItemType Directory -Path (Join-Path $output $id) -ErrorAction Stop | Out-Null
        $files += "$id\plugin.json"
    }
    foreach ($name in $files) {
        $file = Get-Item -LiteralPath (Join-Path $Source $name) -Force -ErrorAction Stop
        if ($file.PSIsContainer -or $file.Attributes -band [IO.FileAttributes]::ReparsePoint -or
            $file.Length -le 0 -or $file.Length -gt 1MB) {
            throw "Invalid menu manifest $name."
        }
        [IO.File]::Copy($file.FullName, (Join-Path $output $name))
    }
    Assert-BundledPluginList -Root $output -PluginIds $script:BundledPluginIds
}

function Assert-PilotMenuManifests([string] $Stage, $Report) {
    $root = Join-Path $Stage 'menu-manifests'
    Assert-BundledPluginList -Root $root -PluginIds $script:BundledPluginIds
    $versions = (Get-Content -LiteralPath "$PSScriptRoot\..\..\plugins.lock.json" -Raw | ConvertFrom-Json).versions
    foreach ($id in $script:BundledPluginIds) {
        $file = Join-Path $root "$id\plugin.json"
        $row = @($Report.Manifests | Where-Object Id -CEQ $id)
        $data = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json -AsHashtable
        $names = @(if ($data.contributions.ContainsKey('commands')) {
            $data.contributions.commands | ForEach-Object { "plugin:$($id):$($_.id)" }
        })
        if ($row.Count -ne 1 -or $data.id -cne $id -or $data.version -cne $versions.$id -or
            $row[0].Version -cne $data.version -or $row[0].Sha256 -cne (Get-PluginStagingSha256 $file) -or
            $row[0].Commands -ne $names.Count -or
            ($id -ceq 'com.sumafile.git' -and $names -cnotcontains $Report.RetiredCommand)) {
            throw "Changed menu input or inconsistent plugin report for $id."
        }
    }
}
