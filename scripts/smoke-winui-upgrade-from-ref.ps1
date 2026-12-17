#requires -Version 5.1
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
$previousWorktree = Join-Path ([System.IO.Path]::GetTempPath()) ("sumafile-previous-ref-" + [System.Guid]::NewGuid().ToString("N"))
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

    $tempRoot = [System.IO.Path]::GetFullPath([System.IO.Path]::GetTempPath())
    $fullPath = [System.IO.Path]::GetFullPath($resolved.Path)
    if (-not $fullPath.StartsWith($tempRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to remove previous-ref worktree outside ${tempRoot}: $fullPath"
    }

    Invoke-Native git @("worktree", "remove", "--force", $fullPath)
}

$newInstallerPath = Resolve-NewInstaller -Explicit $NewInstaller -BundleDir $bundleDir

# The first build predates its own tag. A missing tag on any later version,
# an explicit ref that cannot be resolved, or a Git error must fail the smoke.
if (-not $PreviousRef) {
    $PreviousRef = "refs/tags/v0.8.0"
    git -C $root show-ref --verify --quiet $PreviousRef
    if ($LASTEXITCODE -eq 1 -and (Get-SumaFileDisplayVersion -Root $root) -eq "0.8.0") {
        Write-Host "Skipping baseline upgrade: the first Public Beta has no v0.8.0 tag yet."
        exit 0
    }
    if ($LASTEXITCODE -ne 0) {
        throw "Could not resolve $PreviousRef. Fetch the Public Beta tag or pass -PreviousRef <git-ref>."
    }
}

try {
    Invoke-Native git @("worktree", "add", "--detach", $previousWorktree, $PreviousRef)
    $createdWorktree = $true

    Invoke-Native powershell @(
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
    Invoke-Native powershell @(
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
