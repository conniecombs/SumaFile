#requires -Version 7.2
# Only unpack operator-pinned local NSIS images. Never run them.
. (Join-Path $PSScriptRoot 'historical-common.ps1')
. (Join-Path $PSScriptRoot 'historical-host.ps1')

function Import-PilotBridgePackages([string] $Stage, [string] $Checksums) {
    Assert-HistoricalDirectory $Stage
    if ($Checksums -notmatch '^[A-Za-z]:\\[^:]+$') { throw 'Use a local checksum list.' }
    Assert-HistoricalDirectory ([IO.Path]::GetDirectoryName($Checksums))
    $inputFile = Get-Item -LiteralPath $Checksums -Force
    if ($inputFile.PSIsContainer -or $inputFile.Length -gt 16KB -or
        $inputFile.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Invalid checksum list.' }
    $rows = [IO.File]::ReadAllLines($Checksums)
    if ($rows.Count -ne 3) { throw 'Supply one pinned Setup each for 0.8.0, 0.8.2 and 0.8.5.' }
    $extractor = (Get-Command 7z.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    $root = (New-Item -ItemType Directory -Path "$Stage\bridge-sources" -ErrorAction Stop).FullName
    foreach ($row in $rows) {
        if ($row -notmatch '^([a-f0-9]{64})  ([A-Z]:\\[^:]+\.exe)$') { throw 'Expected SHA256, two spaces and an absolute Setup path.' }
        $hash, $path = $Matches[1].ToLowerInvariant(), $Matches[2]
        Assert-HistoricalDirectory ([IO.Path]::GetDirectoryName($path))
        if ([IO.File]::GetAttributes($path) -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked installer.' }
        $pin = [IO.File]::Open($path, 'Open', 'Read', 'Read')
        try {
            $package = Get-HistoricalPackage $path $hash 'old'
            $version = $package.Version
            if ($version -cnotin '0.8.0','0.8.2','0.8.5') { throw 'Unsupported bridge predecessor.' }
            $tree = (New-Item -ItemType Directory -Path "$root\$version" -ErrorAction Stop).FullName
            & $extractor x -y -bso0 "-o$tree" $path
            if ($LASTEXITCODE) { throw "Cannot unpack Setup $version." }
            Assert-HistoricalDigest $path $hash
            $report = node "$PSScriptRoot\..\inspect-bridge-package.mjs" $tree $version $hash
            if ($LASTEXITCODE) { throw "Incomplete Setup $version." }
            $report | Out-File -LiteralPath "$root\$version.json" -Encoding utf8NoBOM -NoClobber
            Write-Host "Inspected Setup $version ($hash) without installation."
        } finally {
            $pin.Dispose()
        }
    }
}
