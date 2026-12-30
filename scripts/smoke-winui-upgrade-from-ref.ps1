#requires -Version 7
[CmdletBinding()]
param(
    [string]$PreviousRef = $env:SUMAFILE_PREVIOUS_REF,
    [string]$NewInstaller,
    [switch]$KeepPreviousWorktree
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = "Stop"

$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$bundleDir = Join-Path $root "dist\winui"
# Invoke-Native and Resolve-NewInstaller.
. (Join-Path $PSScriptRoot "lib\smoke-common.ps1")
# The baseline build creates deeply nested Rust and WinUI paths. Use the
# runner's short scratch root and enable long paths only for these Git calls.
$tempRoot = if ($env:RUNNER_TEMP) { $env:RUNNER_TEMP } else { [System.IO.Path]::GetTempPath() }
$tempRoot = [System.IO.Path]::GetFullPath($tempRoot)
$previousWorktree = Join-Path $tempRoot ("sf-" + [System.Guid]::NewGuid().ToString("N").Substring(0, 16))
$createdWorktree = $false

function Resolve-PreviousInstaller {
    param([Parameter(Mandatory = $true)][string]$Worktree)

    $installer = Get-ChildItem -Path (Join-Path $Worktree "dist\winui") -Filter "SumaFile_*_x64-winui-setup.exe" -File -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1
    if (-not $installer) {
        throw "Previous ref did not produce a WinUI NSIS installer under $Worktree\dist\winui."
    }

    return $installer.FullName
}

function Remove-PreviousWorktree {
    if (-not $createdWorktree -or $KeepPreviousWorktree) {
        return
    }

    $resolved = Resolve-Path -LiteralPath $previousWorktree -ErrorAction SilentlyContinue
    if (-not $resolved) {
        return
    }

    $fullPath = [System.IO.Path]::GetFullPath($resolved.Path)
    $parent = [System.IO.Path]::GetDirectoryName($fullPath)
    if (-not [string]::Equals($parent.TrimEnd('\'), $tempRoot.TrimEnd('\'), [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to remove previous-ref worktree outside ${tempRoot}: $fullPath"
    }

    Invoke-Native git @("-c", "core.longpaths=true", "worktree", "remove", "--force", $fullPath)
}

$newInstallerPath = Resolve-NewInstaller -Explicit $NewInstaller -BundleDir $bundleDir

# The first beta was installed before its draft had a tag. If the tag is
# absent, use that version's original main commit only in its own history.
# A supplied reference is always used as-is and must resolve.
if (-not $PreviousRef) {
    $PreviousRef = "refs/tags/v0.8.0"
    git -C $root show-ref --verify --quiet $PreviousRef
    if ($LASTEXITCODE -eq 1) {
        $PreviousRef = "67258eb6952835a05d06a7dab4300c774bc4fed9"
        git -C $root merge-base --is-ancestor $PreviousRef HEAD
    }
    if ($LASTEXITCODE -ne 0) {
        throw "Could not resolve $PreviousRef. Fetch the Public Beta tag or pass -PreviousRef <git-ref>."
    }
}

try {
    Invoke-Native git @("-c", "core.longpaths=true", "worktree", "add", "--detach", $previousWorktree, $PreviousRef)
    $createdWorktree = $true

    Invoke-Native "$PSHOME\pwsh.exe" @(
        "-NoProfile",
        "-ExecutionPolicy",
        "Bypass",
        "-File",
        "scripts\build-winui-release.ps1",
        "-SkipChecks",
        "-SkipSmoke",
        "-RequireInstaller"
    ) -WorkingDirectory $previousWorktree

    $previousInstallerPath = Resolve-PreviousInstaller -Worktree $previousWorktree
    Invoke-Native "$PSHOME\pwsh.exe" @(
        "-NoProfile",
        "-ExecutionPolicy",
        "Bypass",
        "-File",
        (Join-Path $root "scripts\smoke-winui-upgrade.ps1"),
        "-PreviousInstaller",
        $previousInstallerPath,
        "-NewInstaller",
        $newInstallerPath
    )
}
finally {
    Remove-PreviousWorktree
}
