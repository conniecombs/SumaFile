#requires -Version 7.2
# Preparation knows the compiled feature map. Only the isolated guest has
# the extracted and installed bytes. Bind the two using relative names.
function Get-HistoricalMsiDigest([string[]]$Entries) {
    [Array]::Sort($Entries, [StringComparer]::Ordinal)
    $bytes = [Text.Encoding]::UTF8.GetBytes($Entries -join [char]0)
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
}

function Get-HistoricalMsiMembership([string[]]$Paths) {
    [pscustomobject]@{ FileCount = $Paths.Count; PathsSha256 = Get-HistoricalMsiDigest $Paths }
}

function Get-HistoricalMsiSelections([Collections.IDictionary]$Files) {
    $sets = [ordered]@{ Image = Get-HistoricalMsiMembership $Files.Keys }
    foreach ($case in Get-HistoricalCases 'MSI') {
        $selected = @('MainFeature') + @(Get-LifecycleFeatures $case)
        $paths = @($Files.Keys | Where-Object { $Files[$_] -cin $selected })
        $sets[$case] = Get-HistoricalMsiMembership $paths
    }
    [pscustomobject]$sets
}

function Assert-HistoricalMsiMembership($Actual, $Expected, [string]$Label) {
    if (($Actual.FileCount -isnot [int] -and $Actual.FileCount -isnot [long]) -or
        $Actual.FileCount -le 0 -or $Actual.FileCount -ne $Expected.FileCount -or
        $Actual.PathsSha256 -isnot [string] -or $Actual.PathsSha256 -cne $Expected.PathsSha256) {
        throw "Unexpected MSI payload membership for $Label."
    }
}

function Get-HistoricalMsiFiles([string]$Root, $Expected, [Collections.IDictionary]$Preserved) {
    Assert-LifecycleDirectory $Root
    $files = @{}
    foreach ($item in Get-ChildItem -LiteralPath $Root -Recurse -Force -ErrorAction Stop) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Linked MSI payload item: $($item.FullName)"
        }
        if ($item.PSIsContainer) { continue }
        $relative = [IO.Path]::GetRelativePath($Root, $item.FullName)
        # The seeded state is checked separately. Never exclude a whole folder.
        if ($null -ne $Preserved -and $Preserved.Contains($relative)) { continue }
        $path = $relative.Replace('\', '/')
        $files.Add($path, (Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256 -ErrorAction Stop).Hash)
    }
    Assert-HistoricalMsiMembership (Get-HistoricalMsiMembership $files.Keys) $Expected $Root
    $files
}

function Get-HistoricalMsiReceipt($Installed, $Image) {
    # Include the name in each row so exchanging two files changes the digest.
    $entries = foreach ($path in $Installed.Keys) {
        if ($Installed[$path] -cne $Image[$path]) {
            throw "Installed MSI file differs from the administrative image: $path"
        }
        "$($Installed[$path]) $path"
    }
    [pscustomobject]@{
        FileCount = $Installed.Count
        PathsSha256 = Get-HistoricalMsiDigest $Installed.Keys
        ContentSha256 = Get-HistoricalMsiDigest $entries
        DesktopSha256 = $Installed['SumaFile.exe']
    }
}
