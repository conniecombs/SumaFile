# Shared by Windows PowerShell background tests and the PowerShell 7 pilot.
function Get-QualificationSource {
    $raw = & node "$PSScriptRoot\qualification-source.mjs"
    if ($LASTEXITCODE) { throw 'Unable to identify local test sources.' }
    $raw | ConvertFrom-Json
}

function Assert-QualificationSource($Expected, $Actual) {
    foreach ($tree in @($Expected, $Actual)) {
        if ($tree -isnot [pscustomobject] -or
            $tree.head -isnot [string] -or $tree.head -cnotmatch '^[a-f0-9]{40}([a-f0-9]{24})?$' -or
            ($tree.files -isnot [long] -and $tree.files -isnot [int]) -or $tree.files -lt 1 -or
            $tree.sha256 -isnot [string] -or $tree.sha256 -cnotmatch '^[a-f0-9]{64}$') {
            throw 'Missing or invalid test source identity.'
        }
    }
    if ($Expected.head -cne $Actual.head -or $Expected.files -ne $Actual.files -or
        $Expected.sha256 -cne $Actual.sha256) {
        throw 'The test sources differ. Rebuild and repeat both suites from one checkout.'
    }
}

function Get-QualificationHash([string] $Path) {
    $file = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
    if ($file.PSIsContainer -or $file.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "Expected an ordinary file at $Path."
    }
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256 -ErrorAction Stop).Hash
}
