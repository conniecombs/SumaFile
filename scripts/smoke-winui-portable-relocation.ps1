#requires -Version 7.2
# Exercise an existing local release without launching the desktop or installing it.
# Supply an existing local work folder and the clean build containing payload/ and the ZIP.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $WorkRoot,
    [string] $DistributionDir = [IO.Path]::GetFullPath("$PSScriptRoot\..\dist\winui")
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\lib\smoke-common.ps1"
. "$PSScriptRoot\lib\payload-ownership.ps1"
. "$PSScriptRoot\lib\plugin-staging.ps1"

function Assert-LocalDirectory([string] $Path) {
    if (!$IsWindows -or $Path -notmatch '^[A-Za-z]:\\' -or $Path.Substring(2).Contains(':') -or
        [IO.Path]::GetFullPath($Path) -cne $Path -or
        [IO.DriveInfo]::new([IO.Path]::GetPathRoot($Path)).DriveType -notin 'Fixed','Removable') {
        throw "Use a canonical local Windows directory: $Path"
    }
    $parents = [Collections.Generic.Stack[IO.DirectoryInfo]]::new()
    for ($dir = [IO.DirectoryInfo]::new($Path); $dir; $dir = $dir.Parent) { $parents.Push($dir) }
    foreach ($dir in $parents) {
        if (!$dir.Exists -or $dir.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Missing or linked directory: $dir"
        }
    }
}

function Read-PortableTree([string] $Folder) {
    Assert-LocalDirectory $Folder
    Assert-WinUIPayloadOwnership -Path $Folder
    $tree = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    foreach ($entry in Get-ChildItem -LiteralPath $Folder -Force -Recurse) {
        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked payload entry: $entry" }
        $name = [IO.Path]::GetRelativePath($Folder, $entry.FullName)
        if ($entry.PSIsContainer) { $tree.Add("$name\", '') }
        else { $tree.Add($name, (Get-FileHash -LiteralPath $entry.FullName).Hash) }
    }
    return $tree
}

function Expand-CheckedZip([string] $Archive, [string] $Destination, $Expected) {
    $file = Get-Item -LiteralPath $Archive -Force
    if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked archive: $Archive" }
    $zip = [IO.Compression.ZipFile]::OpenRead($file.FullName)
    try {
        # Only allow exact relative paths inventoried from the clean build. Reject
        # alternate streams, traversal, duplicates and links before extraction.
        $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($entry in $zip.Entries) {
            $name = $entry.FullName.Replace('/', '\')
            if (!$Expected.ContainsKey($name) -or !$seen.Add($name) -or
                ($entry.ExternalAttributes -band 0x400) -or (($entry.ExternalAttributes -shr 16) -band 0xf000) -eq 0xa000) {
                throw "Unexpected portable ZIP entry: $name"
            }
        }
        [IO.Compression.ZipFileExtensions]::ExtractToDirectory($zip, $Destination)
        Write-Host "Portable archive SHA-256 $((Get-FileHash -LiteralPath $Archive).Hash)"
    } finally { $zip.Dispose() }
}

function Assert-PortableTree([string] $Folder, $Expected) {
    $actual = Read-PortableTree $Folder
    foreach ($name in $Expected.Keys) {
        if (!$actual.ContainsKey($name) -or $actual[$name] -cne $Expected[$name]) {
            throw "Missing or changed portable entry: $name"
        }
    }
    if ($actual.Count -ne $Expected.Count) { throw "Unexpected files or directories under $Folder." }
}

function Test-PortableLocation([string] $Folder, $Expected) {
    Assert-PortableTree $Folder $Expected
    Write-Host "Testing the packaged service and plugins under $Folder."
    & "$PSScriptRoot\smoke-winui-file-ops.ps1" -PayloadDir $Folder
    Assert-PortableTree $Folder $Expected
}

Assert-LocalDirectory $WorkRoot
Assert-LocalDirectory $DistributionDir
$payload = Join-Path $DistributionDir 'payload'
if ((Join-Path $WorkRoot 'temp').StartsWith("$payload\", [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Keep the work folder outside the reference payload.'
}
$version = Get-SumaFileDisplayVersion -Root (Split-Path -Parent $PSScriptRoot)
if ($version -notmatch '^\d+\.\d+\.\d+(-[a-zA-Z0-9._-]+)?$') { throw 'Invalid release version.' }
$archive = Join-Path $DistributionDir "SumaFile_$($version)_x64-winui-portable.zip"
$expected = Read-PortableTree $payload
if (!$expected.ContainsKey('SumaFile.exe') -or !$expected.ContainsKey('simplefile-service.exe')) {
    throw 'Build the WinUI payload before testing relocation.'
}
Assert-BundledPlugins -Root "$payload\plugins"
Assert-MarketplacePackages -Root "$payload\marketplace"

$work = Join-Path $WorkRoot ('sumafile-portable-' + [guid]::NewGuid().ToString('N'))
$original = Join-Path $work 'original'
$moved = Join-Path $work 'Portable files é 文'
$oldTemp, $oldTmp = $env:TEMP, $env:TMP
New-Item -ItemType Directory -Path $work | Out-Null
try {
    Assert-LocalDirectory $work
    $env:TEMP = $env:TMP = $work
    Expand-CheckedZip $archive $original $expected
    Test-PortableLocation $original $expected
    if ((Resolve-Path -LiteralPath $original).ProviderPath -cne "$work\original" -or
        [IO.Path]::GetFullPath($moved) -cne "$work\Portable files é 文" -or (Test-Path -LiteralPath $moved)) {
        throw 'Unexpected portable relocation paths.'
    }
    [IO.Directory]::Move($original, $moved)
    Test-PortableLocation $moved $expected
    if (Test-Path -LiteralPath $original) { throw 'The service recreated the previous path.' }

    Assert-LocalDirectory $work
    if ((Resolve-Path -LiteralPath $work).ProviderPath -cne $work -or
        [IO.Path]::GetDirectoryName($work) -ine [IO.Path]::TrimEndingDirectorySeparator($WorkRoot) -or
        [IO.Path]::GetFileName($work) -cnotmatch '^sumafile-portable-[a-f0-9]{32}$' -or
        (Get-ChildItem -LiteralPath $work -Force -Recurse -Attributes ReparsePoint | Select-Object -First 1)) {
        throw "Unexpected portable work folder: $work"
    }
    Remove-Item -LiteralPath $work -Recurse -Force
    $files = @($expected.Values | Where-Object { $_ }).Count
    Write-Host "Portable relocation passed. All $files payload files matched before and after both runs."
} catch {
    Write-Warning "Portable relocation failed. Inspect $work."
    throw
} finally {
    $env:TEMP, $env:TMP = $oldTemp, $oldTmp
}
