#requires -Version 5.1
# Hold a single read handle for hashing and extraction. Only host-supplied
# names may become paths, and no entry is written before the full list passes.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Archive,
    [Parameter(Mandatory)][string]$Destination,
    [Parameter(Mandatory)][string]$Sha256
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName System.IO.Compression
$names = ConvertFrom-Json -InputObject $env:SF_ARCHIVE_PATHS
$remaining = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($name in $names) {
    if ($name -cnotmatch '^[a-zA-Z0-9_-][a-zA-Z0-9_.-]*(/[a-zA-Z0-9_-][a-zA-Z0-9_.-]*)*$' -or !$remaining.Add($name)) {
        throw "Invalid host archive layout"
    }
}
if (!$remaining.Count -or (Test-Path -LiteralPath $Destination)) { throw 'Expected a fresh extraction directory' }
$file = [IO.File]::OpenRead($Archive)
try {
    if ($file.Length -gt 512MB) { throw 'Oversized plugin archive' }
    $hash = [Security.Cryptography.SHA256]::Create()
    try { $actual = [BitConverter]::ToString($hash.ComputeHash($file)).Replace('-', '').ToLowerInvariant() }
    finally { $hash.Dispose() }
    if ($actual -cne $Sha256) { throw 'Plugin archive SHA-256 mismatch' }
    $file.Position = 0
    $zip = [IO.Compression.ZipArchive]::new($file, [IO.Compression.ZipArchiveMode]::Read)
    try {
        $budget = 512MB
        foreach ($entry in $zip.Entries) {
            if (!$remaining.Remove($entry.FullName)) { throw "Unexpected or duplicate plugin entry $($entry.FullName)" }
            $type = ($entry.ExternalAttributes -shr 16) -band 0xf000
            if ($type -notin 0,0x8000 -or ($entry.ExternalAttributes -band 0x410)) { throw 'Link or directory in plugin archive' }
            if ($entry.Length -le 0 -or $entry.Length -gt $budget) { throw 'Invalid plugin entry size' }
            $budget -= $entry.Length
        }
        if ($remaining.Count) { throw 'Missing plugin archive entries' }
        $buffer = [byte[]]::new(65536)
        foreach ($name in $names) {
            $entry = $zip.GetEntry($name)
            $path = [IO.Path]::Combine($Destination, $name)
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
            $inputStream = $entry.Open()
            try {
                $output = [IO.File]::Open($path, [IO.FileMode]::CreateNew)
                try {
                    while (($n = $inputStream.Read($buffer, 0, $buffer.Length)) -gt 0) {
                        if ($output.Position + $n -gt $entry.Length) { throw 'Oversized decompressed entry' }
                        $output.Write($buffer, 0, $n)
                    }
                    if ($output.Position -ne $entry.Length) { throw 'Truncated plugin entry' }
                } finally { $output.Dispose() }
            } finally { $inputStream.Dispose() }
        }
    } finally { $zip.Dispose() }
} finally { $file.Dispose() }
