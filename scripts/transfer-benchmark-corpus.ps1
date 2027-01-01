#requires -Version 7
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
        'empty-files' {
            for ($i = 0; $i -lt $SmallFiles; $i++) { & $write (Join-Path $tree "empty-$i") 0 $i }
        }
        'deep-tree' {
            $folder = $tree
            for ($depth = 0; $depth -lt 32; $depth++) {
                $folder = Join-Path $folder 'd'
                New-Item -ItemType Directory -Path $folder | Out-Null
                & $write (Join-Path $folder "leaf.bin") 4096 $depth
            }
        }
        'mixed-files' {
            $sizes = @(0,4096,65536,524288,3145728)
            for ($i = 0; $i -lt $MediumFiles; $i++) {
                & $write (Join-Path $tree "file-$i.bin") $sizes[$i % $sizes.Count] $i
            }
        }
        'named-streams' {
            $file = Join-Path $tree 'download.bin'
            & $write $file 8192 1
            [IO.File]::WriteAllBytes($file + ':Zone.Identifier', [Text.Encoding]::ASCII.GetBytes("[ZoneTransfer]`r`nZoneId=3`r`n"))
            [IO.File]::WriteAllBytes($file + ':attachment', [byte[]](1,3,5,7))
        }
        { $_ -in 'merge-unchanged','merge-changed' } {
            for ($i = 0; $i -lt [math]::Max(10, $SmallFiles); $i++) { & $write (Join-Path $tree "file-$i.bin") 4096 $i }
        }
        'competing-jobs' {
            foreach ($side in 'job-a','job-b') {
                $folder = New-Item -ItemType Directory -Path (Join-Path $tree $side)
                for ($i = 0; $i -lt $MediumFiles; $i++) { & $write (Join-Path $folder.FullName "file-$i.bin") (3 * 1MB) $i }
            }
        }
        { $_ -in 'small-one-folder','small-selected-files' } {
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
