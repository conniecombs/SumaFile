#requires -Version 7
# Shared by the host and Windows Sandbox. Keep the file lists closed. No
# filenames supplied by a guest report are used to open files on the host.
$script:HistoricalUpgradeCode = '{8F3C1B6A-4D2E-4E91-9C77-2A6B5E1D0C44}'

function Get-HistoricalIdentity([string]$Path) {
    $extension = [IO.Path]::GetExtension($Path).ToLowerInvariant()
    $product = $null
    if ($extension -eq '.msi') {
        $product = Get-MsiPropertyValue $Path ProductCode
        $version = Get-MsiPropertyValue $Path ProductVersion
        if ((Get-MsiPropertyValue $Path ProductName) -cne 'SumaFile' -or
            (Get-MsiPropertyValue $Path Manufacturer) -cne 'SumaFile Team' -or
            (Get-MsiPropertyValue $Path UpgradeCode) -ine $script:HistoricalUpgradeCode -or
            [guid]::ParseExact($product,'B') -eq [guid]::Empty) {
            throw "Unexpected release MSI identity in $Path."
        }
    } else {
        $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($Path)
        $version = $info.ProductVersion
        if ($info.ProductName -cne 'SumaFile' -or $info.CompanyName -cne 'SumaFile Team' -or
            $info.FileDescription -cne 'SumaFile WinUI host') {
            throw "Unexpected Setup identity in $Path."
        }
    }
    [pscustomobject]@{ Version = $version; ProductCode = $product }
}

function Get-HistoricalHelpers([string]$Kind) {
    'historical-guest.ps1','historical-common.ps1','smoke-common.ps1','plugin-staging.ps1',
    'msi-lifecycle.ps1','msi-feature-state.ps1','wix-msi.ps1'
    switch ($Kind) {
        'Setup' { 'historical-setup.ps1' }
        'MSI'   { 'historical-msi.ps1','historical-msi-payload.ps1','msi-image.ps1' }
        default { throw "Unsupported installer family $Kind." }
    }
}

function Get-HistoricalCases([string]$Kind) {
    switch ($Kind) {
        'Setup' { 'Default-Registry','Custom-Registry','Default-Explicit','Custom-Explicit' }
        'MSI'   { 'Default','Custom' }
        default { throw "Unsupported installer family $Kind." }
    }
}

function Get-HistoricalEvidence([string]$Kind, [string]$Case) {
    if ($Case -cnotin (Get-HistoricalCases $Kind)) { throw "Unexpected case $Case." }
    if ($Kind -eq 'MSI') {
        "msi-$Case.json"
        'previous-image.log','candidate-image.log','install.log','repair.log','upgrade.log','downgrade.log','uninstall.log'
    } else {
        "setup-$Case.json"
    }
    'transcript.log'
}

function Get-HistoricalDigest([string]$Path) {
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
    if ($item.PSIsContainer -or $item.Attributes -band [IO.FileAttributes]::ReparsePoint -or !$item.Length) {
        throw "Expected a nonempty ordinary file at $Path."
    }
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256 -ErrorAction Stop).Hash.ToLowerInvariant()
}

function Assert-HistoricalDigest([string]$Path, [string]$Sha256) {
    if ($Sha256 -notmatch '^[0-9a-f]{64}$' -or (Get-HistoricalDigest $Path) -ne $Sha256) {
        throw "SHA-256 mismatch for $Path."
    }
}

function Assert-HistoricalPlan($Plan) {
    if ($Plan.Schema -ne 1 -or $Plan.Id -cnotmatch '^[a-f0-9]{32}$' -or
        $Plan.Source -cnotin 'Rebuilt','Published' -or !$Plan.HostName -or
        $Plan.Previous.Version -cnotin '0.8.0','0.8.5' -or $Plan.Candidate.Version -cne '0.8.6' -or
        $Plan.Previous.Sha256 -eq $Plan.Candidate.Sha256) {
        throw 'Unexpected historical upgrade plan.'
    }
    $extension = if ($Plan.Kind -ceq 'MSI') { 'msi' } elseif ($Plan.Kind -ceq 'Setup') { 'exe' } else { throw 'Invalid installer family.' }
    if ($Plan.Previous.File -cne "previous.$extension" -or $Plan.Candidate.File -cne "candidate.$extension") {
        throw 'Unexpected installer names.'
    }
    $expected = @(Get-HistoricalHelpers $Plan.Kind)
    if (Compare-Object $expected @($Plan.Helpers.PSObject.Properties.Name) -CaseSensitive) {
        throw 'Unexpected guest helper list.'
    }
}

function Assert-HistoricalInputs([string]$Directory, $Plan) {
    Assert-HistoricalPlan $Plan
    foreach ($name in Get-HistoricalHelpers $Plan.Kind) {
        Assert-HistoricalDigest (Join-Path $Directory "lib\$name") $Plan.Helpers.$name
    }
    foreach ($installer in $Plan.Previous, $Plan.Candidate) {
        Assert-HistoricalDigest (Join-Path $Directory $installer.File) $installer.Sha256
    }
}
