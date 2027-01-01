#requires -Version 7.2
# Prepare the private NSIS definition separately so it can be compiled and
# inspected without installing either version or touching the registry.
function New-NsisLifecycleSource {
    param(
        [Parameter(Mandatory)][string]$SourceDirectory,
        [Parameter(Mandatory)][string]$Destination,
        [Parameter(Mandatory)][ValidatePattern('^[A-Za-z]:\\[-a-zA-Z0-9 _().\\]+$')][string]$InstallDirectory,
        [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{32}$')][string]$Id
    )
    $nsisKey = "Software\SumaFile-NSIS-$Id"
    $msiKey = "Software\SumaFile-MSI-$Id"
    $scope = "Global\SumaFile.Lifecycle.$Id"
    $source = [IO.File]::ReadAllText("$SourceDirectory\sumafile-winui.nsi")
    $text = $source.Replace('Software\Microsoft\Windows\CurrentVersion\Uninstall\SumaFile-WinUI', $nsisKey).
        Replace('$LOCALAPPDATA\Programs\SumaFile-WinUI', $InstallDirectory).
        Replace('!define MsiKey "Software\SumaFile\WinUI"', '!define MsiKey "' + $msiKey + '"').
        Replace('!define SetupRegistration "Global\SumaFile.Setup.v1"', '!define SetupRegistration "' + $scope + '"').
        Replace('SetCompressor /SOLID lzma', 'SetCompressor zlib')
    if ($text.Contains('!include "SetupOwnership.nsh"') -and !$text.Contains('!define MsiKey "' + $msiKey + '"')) {
        throw 'Unexpected MSI ownership key.'
    }
    if ($text.Contains('!include "RegistrationGate.nsh"') -and !$text.Contains('!define SetupRegistration "' + $scope + '"')) {
        throw 'Unexpected Setup registration gate.'
    }
    # Both historical and current fixtures omit shell integration, process
    # control and relaunch. Checked handoffs must abort before installation.
    $text = $text -replace '(?m)^.*\$(?:SMPROGRAMS|DESKTOP).*$',''
    $text = $text -replace '(?ms)^Function \.onInstSuccess.*?^FunctionEnd',''
    $text = $text -replace '(?m)^.*!insertmacro VerifyUpdate(?:Checkpoint|Source)\b.*$','      Abort'
    $text = $text -replace '(?m)^ *!insertmacro (?:VerifyUpdateTarget|(?:Begin|Finish)UpdateAdmission) *\r?$',''
    $text = $text -replace '(?m)^!include "UpdateAdmission\.nsh"\r?$',''
    $text = $text -replace '(?m)^.*(?:InstalledProcesses\.nsh|UpdateCheckpoint\.nsh|DefineProcessScan|DefineStopInstalledProcesses|Call (?:un\.)?(?:WaitFor|Stop)InstalledProcesses|Var WasRunning).*$',''
    if (!$text.Contains('InstallDir "' + $InstallDirectory + '"') -or !$text.Contains('!define PluginKey "' + $nsisKey + '"') -or
        $text -match 'SumaFile-WinUI|Global\\SumaFile\.Setup\.|CreateShortCut|InstalledProcesses|VerifyUpdate|ActivateCheckedSetup|\$LOCALAPPDATA|\$DESKTOP|\$SMPROGRAMS|\bExec(?:Wait|ToStack)?\b') {
        throw 'Unexpected NSIS definition. Review fixture isolation before running.'
    }
    foreach ($header in 'SetupOwnership.nsh','InstallationGate.nsh','RegistrationGate.nsh','UpdateHandoff.nsh','SetupHost.nsh') {
        if ($text.Contains('!include "' + $header + '"')) {
            Copy-Item -LiteralPath "$SourceDirectory\$header" -Destination $Destination
        }
    }
    [IO.File]::WriteAllText("$Destination\fixture.nsi", $text)
}
