# Check the same process token as PilotGeneration before building any fixtures.
# Membership in Administrators alone does not tell us which token is in use.
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'The copy engine pilot requires Windows.' }
if (-not ('SumaFile.PilotToken' -as [type])) {
    Add-Type -Namespace SumaFile -Name PilotToken -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
public static extern bool GetTokenInformation(
    Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token, int tokenClass,
    out uint value, uint length, out uint returned);
'@
}

$identity = [Security.Principal.WindowsIdentity]::GetCurrent([Security.Principal.TokenAccessLevels]::Query)
try {
    [uint32]$elevated = 0
    [uint32]$size = 0
    $ok = [SumaFile.PilotToken]::GetTokenInformation($identity.AccessToken, 20, [ref]$elevated, 4, [ref]$size)
    if (-not $ok -or $size -ne 4) {
        throw 'Windows could not verify the current process token. No pilot tests were started.'
    }
    if ($elevated -ne 0) {
        throw ('The SumaFile pilot cannot run as Administrator. Press Win+R, type pwsh -NoProfile, ' +
            'press Enter, then rerun the command in that window. Starting pwsh from this elevated ' +
            'window inherits its privileges. No pilot tests were started.')
    }
} finally {
    $identity.Dispose()
}
