#Requires -Version 7
param([Parameter(Mandatory)][string]$File, [switch]$Prepare)
$ErrorActionPreference = 'Stop'
$item = Get-Item -LiteralPath $File -Force
if ($Prepare) {
    $item.CreationTimeUtc = [DateTime]::Parse('2021-02-03T04:05:06Z').ToUniversalTime()
    $item.Attributes = $item.Attributes -bor [IO.FileAttributes]::Hidden -bor [IO.FileAttributes]::ReadOnly
    $item.Refresh()
}
$streams = @(Get-Item -LiteralPath $File -Stream * -Force |
    Where-Object Stream -ne ':$DATA' | Sort-Object Stream | ForEach-Object {
        $stream = [IO.File]::OpenRead($File + ':' + $_.Stream)
        try {
            [ordered]@{ name=$_.Stream; bytes=$stream.Length; sha256=(Get-FileHash -InputStream $stream -Algorithm SHA256).Hash }
        } finally { $stream.Dispose() }
    })
[ordered]@{
    attributes=[int]($item.Attributes -band ([IO.FileAttributes]::Hidden -bor [IO.FileAttributes]::ReadOnly))
    created=$item.CreationTimeUtc.Ticks.ToString()
    written=$item.LastWriteTimeUtc.Ticks.ToString()
    streams=$streams
} | ConvertTo-Json -Depth 4 -Compress
