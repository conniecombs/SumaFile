#requires -Version 5.1
# Older updaters identify Setup by this file alone. Only NSIS may add it,
# after the shared payload is built.
function Assert-WinUIPayloadOwnership {
    param([Parameter(Mandatory = $true)][string]$Path)

    foreach ($entry in Get-ChildItem -LiteralPath $Path -Force -ErrorAction Stop) {
        if ($entry.Name.TrimEnd([char[]]' .') -ieq 'uninstall.exe') {
            throw "The payload root '$Path' contains uninstall.exe, which is reserved for NSIS."
        }
    }
}
