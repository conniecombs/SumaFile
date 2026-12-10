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
        'sparse-file' {
            $file = Join-Path $tree 'sparse.bin'
            [IO.File]::WriteAllBytes($file, [byte[]]@())
            & fsutil.exe sparse setflag $file | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "The benchmark source does not support creating sparse files" }
            $stream = [IO.File]::OpenWrite($file)
            try {
                $length = [long]$LargeMiB * 1MB + 17
                $stream.SetLength($length)
                $stream.Write($Block, 0, 4096)
                $stream.Position = $length - 4096
                $stream.Write($Block, 4096, 4096)
            } finally { $stream.Dispose() }
        }
        'one-large-file' {
            & $write (Join-Path $tree 'large.bin') ([long]$LargeMiB * 1MB) 1
        }
    }
    $files = @(Get-ChildItem -LiteralPath $tree -Recurse -File)
    return [pscustomobject]@{ Name = $Name; Path = $tree; Files = $files.Count; Bytes = ($files | Measure-Object -Property Length -Sum).Sum }
}
