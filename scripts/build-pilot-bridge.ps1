#requires -Version 7.2
# Compile the test-only handoff adapter and inert owner into a fresh pilot stage.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $WorkRoot,
    [Parameter(Mandatory)][string] $OutputFile,
    [string] $MakeNsis
)
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'The NSIS bridge pilot requires Windows.' }
if (-not $MakeNsis) {
    foreach ($base in @(${env:ProgramFiles(x86)}, $env:ProgramFiles)) {
        if ($base -and (Test-Path -LiteralPath "$base\NSIS\makensis.exe" -PathType Leaf)) {
            $MakeNsis = "$base\NSIS\makensis.exe"
            break
        }
    }
}
if (-not $MakeNsis -or $MakeNsis -notmatch '^[A-Za-z]:\\.+\\makensis\.exe$' -or
    -not (Test-Path -LiteralPath $MakeNsis -PathType Leaf)) {
    throw 'Supply the absolute path of a local makensis.exe with -MakeNsis.'
}
foreach ($path in @($WorkRoot, $OutputFile)) {
    if ($path -notmatch '^[A-Za-z]:\\' -or $path -match '["$]' -or $path.Substring(2).Contains(':')) {
        throw 'Supply absolute local pilot paths.'
    }
}
$WorkRoot = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($WorkRoot))
$OutputFile = [IO.Path]::GetFullPath($OutputFile)
$stage = [IO.DirectoryInfo]::new([IO.Path]::GetDirectoryName($OutputFile))
$drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($WorkRoot))
if ($drive.DriveType -ne 'Fixed' -or $drive.DriveFormat -ne 'NTFS' -or
    $stage.Parent.FullName -ne $WorkRoot -or $stage.Name -notmatch '^stage-[a-zA-Z0-9-]+$' -or
    [IO.Path]::GetFileName($OutputFile) -cne 'SumaFile.PilotBridge.exe' -or
    (Test-Path -LiteralPath $OutputFile)) {
    throw 'Choose an unused SumaFile.PilotBridge.exe in a stage-* directory under the NTFS test root.'
}
for ($dir = $stage; $dir; $dir = $dir.Parent) {
    if (-not $dir.Exists -or ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'The bridge stage must be an existing local folder without redirection.'
    }
}

$owner = Join-Path $stage.FullName 'SumaFile.PilotLegacyOwner.exe'
if (Test-Path -LiteralPath $owner) { throw 'The bridge test owner already exists.' }
$fixtures = [ordered]@{ 'NsisBridge.nsi' = $OutputFile; 'NsisLegacyOwner.nsi' = $owner }
$oldTemp = $env:TEMP
$oldTmp = $env:TMP
try {
    $env:TEMP = $env:TMP = Join-Path $WorkRoot 'tmp'
    New-Item -ItemType Directory -Force -Path $env:TEMP | Out-Null
    foreach ($fixture in $fixtures.GetEnumerator()) {
        $source = Join-Path $PSScriptRoot '..\tools\SumaFile.PilotTests' $fixture.Key
        & $MakeNsis '/V2' '/WX' '/NOCONFIG' "/DOUTFILE=$($fixture.Value)" $source
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $fixture.Value -PathType Leaf)) {
            throw "Could not compile $($fixture.Key) ($LASTEXITCODE)."
        }
    }
} finally {
    $env:TEMP = $oldTemp
    $env:TMP = $oldTmp
}
