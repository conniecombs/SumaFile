#requires -Version 7.2
# An administrative extraction leaves a rewritten copy of the MSI at the
# root. Product.wxs places the application under Programs/SumaFile-WinUI.
function Get-WinUIMsiPayload([string]$Image, [string]$MsiPath) {
    $root = Get-Item -LiteralPath $Image -Force -ErrorAction Stop
    if (!$root.PSIsContainer -or ($root.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Unexpected administrative MSI image root: $Image"
    }
    $database = Join-Path $root.FullName ([IO.Path]::GetFileName($MsiPath))
    $payload = Join-Path $root.FullName 'Programs\SumaFile-WinUI'
    $prefix = $payload + [IO.Path]::DirectorySeparatorChar
    $hostPath = Join-Path $payload 'SumaFile.exe'

    foreach ($item in Get-ChildItem -LiteralPath $Image -Force -Recurse -ErrorAction Stop) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Linked entry in administrative MSI image: $($item.FullName)"
        }
        if ($item.PSIsContainer -or $item.FullName -eq $database) { continue }
        if (!$item.FullName.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
            throw "File outside the MSI application folder: $($item.FullName)"
        }
        if ($item.Name -eq 'SumaFile.exe' -and $item.FullName -ne $hostPath) {
            throw "Unexpected additional MSI application: $($item.FullName)"
        }
    }
    foreach ($file in $database, $hostPath) {
        if (!(Test-Path -LiteralPath $file -PathType Leaf)) { throw "Missing MSI image file: $file" }
    }
    return $payload
}
