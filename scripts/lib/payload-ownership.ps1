#requires -Version 7
# Only NSIS owns the uninstaller and the interrupted-update marker.
function Assert-WinUIPayloadOwnership {
    param([Parameter(Mandatory = $true)][string]$Path)

    foreach ($entry in Get-ChildItem -LiteralPath $Path -Force -ErrorAction Stop) {
        if ($entry.Name.TrimEnd([char[]]' .') -in 'uninstall.exe','SumaFile.Setup.pending') {
            throw "The payload root '$Path' contains $($entry.Name), which is reserved for NSIS."
        }
    }
}
