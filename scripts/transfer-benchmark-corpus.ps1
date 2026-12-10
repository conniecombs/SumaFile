function New-Tree([string]$Name, [string]$Root, [byte[]]$Block) {
    $tree = Join-Path $Root $Name
    New-Item -ItemType Directory -Path $tree -Force | Out-Null
    $write = {
        param([string]$File, [long]$Length, [int]$Seed)
        $stream = [IO.File]::Create($File)
        try {
            $left = $Length
            $offset = ($Seed * 4099) % ($Block.Length / 2)
            while ($left -gt 0) {
                $count = [int][math]::Min($left, $Block.Length - $offset)
                $stream.Write($Block, $offset, $count)
                $left -= $count
                $offset = 0
            }
        } finally {
            $stream.Dispose()
        }
    }
    switch ($Name) {
        'small-one-folder' {
            for ($index = 0; $index -lt $SmallFiles; $index++) { & $write (Join-Path $tree "file-$index.bin") 4096 $index }
        }
        'small-300-folders' {
            for ($index = 0; $index -lt $SmallFiles; $index++) {
                $folder = Join-Path $tree "folder-$($index % 300)"
                if ($index -lt 300) { New-Item -ItemType Directory -Path $folder -Force | Out-Null }
                & $write (Join-Path $folder "file-$index.bin") 4096 $index
            }
        }
        'medium-files' {
            for ($index = 0; $index -lt $MediumFiles; $index++) { & $write (Join-Path $tree "file-$index.bin") (3 * 1MB) $index }
        }
        'one-large-file' {
            & $write (Join-Path $tree 'large.bin') ([long]$LargeMiB * 1MB) 1
        }
    }
    $files = @(Get-ChildItem -LiteralPath $tree -Recurse -File)
    return [pscustomobject]@{ Name = $Name; Path = $tree; Files = $files.Count; Bytes = ($files | Measure-Object -Property Length -Sum).Sum }
}

