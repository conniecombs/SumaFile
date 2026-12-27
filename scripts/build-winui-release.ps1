#requires -Version 5.1
[CmdletBinding()]
param(
    [switch]$SkipChecks,
    [switch]$SkipSmoke,
    [switch]$SkipInstaller,
    [switch]$RequireInstaller,
    [switch]$RequireUpdaterSignature,
    [switch]$Clean,
    [ValidateSet("Release")][string]$Configuration = "Release",
    [switch]$OfflinePlugins = ($env:SUMAFILE_PLUGINS_OFFLINE -eq '1')
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = "Stop"

$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$distRoot = Join-Path $root "dist\winui"
$payloadDir = Join-Path $distRoot "payload"
$iconPath = Join-Path $root "packaging\winui\icon.ico"
$appProject = Join-Path $root "src-winui\SimpleFile.App\SimpleFile.App.csproj"

# Validate the imported plugin set again in the finished payload.
. (Join-Path $PSScriptRoot "lib\plugin-staging.ps1")
. (Join-Path $PSScriptRoot "lib\payload-ownership.ps1")
# Resolve-WixBin and New-WinUIMsi build the MSI (WiX v3 with WixUtilExtension).
. (Join-Path $PSScriptRoot "lib\wix-msi.ps1")
# Write-Step and Invoke-Native.
. (Join-Path $PSScriptRoot "lib\smoke-common.ps1")

function Get-ReleaseMetadata {
    $props = Get-Content -LiteralPath (Join-Path $root "src-winui\Directory.Build.props") -Raw
    if ($props -notmatch '<Version>([^<]+)</Version>') {
        throw "Could not read Version from src-winui\Directory.Build.props."
    }
    $numericVersion = $Matches[1]
    $displayVersion = $numericVersion
    if ($props -match '<InformationalVersion>([^<]+)</InformationalVersion>') {
        $displayVersion = $Matches[1]
    }
    $cargoVersions = [ordered]@{}
    foreach ($crate in @("simplefile-core", "simplefile-ipc", "simplefile-service")) {
        $cargo = Get-Content -LiteralPath (Join-Path $root "crates\$crate\Cargo.toml") -Raw
        if ($cargo -notmatch '(?m)^version\s*=\s*"([^"]+)"') {
            throw "Could not read version from crates\$crate\Cargo.toml."
        }
        $cargoVersions[$crate] = $Matches[1]
    }
    $mismatches = $cargoVersions.GetEnumerator() | Where-Object { $_.Value -ne $numericVersion }
    if ($mismatches) {
        $details = ($cargoVersions.GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" }) -join " "
        throw "Version mismatch: $details Directory.Build.props=$numericVersion"
    }
    return [pscustomobject]@{
        Numeric = $numericVersion
        Display = $displayVersion
    }
}

function Build-ServiceExecutable {
    # A clean checkout can have no service and an incremental one can have
    # both Debug and Release. Ask Cargo which binary it actually built.
    $artifacts = @(Invoke-Native cargo @(
        "build", "-p", "simplefile-service", "--bin", "simplefile-service",
        "--locked", "--release", "--message-format=json-render-diagnostics"
    ) | ForEach-Object {
        if ($_ -like '*"executable":*simplefile-service.exe"*') {
            $message = $_ | ConvertFrom-Json
            if ($message.reason -eq "compiler-artifact" -and $message.target.name -eq "simplefile-service") {
                $message.executable
            }
        }
    })
    if ($artifacts.Count -ne 1 -or -not (Test-Path -LiteralPath $artifacts[0] -PathType Leaf)) {
        throw "Cargo did not report a single simplefile-service.exe for this release."
    }
    return (Resolve-Path -LiteralPath $artifacts[0]).Path
}

function Find-PublishDirectory {
    $targetFramework = "net10.0-windows10.0.19041.0"
    $candidates = @(
        (Join-Path $root "src-winui\SimpleFile.App\bin\Release\$targetFramework\win-x64\publish"),
        (Join-Path $root "src-winui\SimpleFile.App\bin\x64\Release\$targetFramework\win-x64\publish")
    )
    $binRoot = Join-Path $root "src-winui\SimpleFile.App\bin"
    if (Test-Path -LiteralPath $binRoot) {
        $candidates += Get-ChildItem -LiteralPath $binRoot -Directory -Recurse -Filter publish |
            Select-Object -ExpandProperty FullName
    }

    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath (Join-Path $candidate "SumaFile.exe")) {
            return $candidate
        }
        if (Test-Path -LiteralPath (Join-Path $candidate "SimpleFile.App.exe")) {
            return $candidate
        }
        if (Test-Path -LiteralPath (Join-Path $candidate "SimpleFile.exe")) {
            return $candidate
        }
    }
    return $null
}

function Resolve-Tool {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [string[]]$CandidateDirs = @()
    )

    $command = Get-Command $Name -ErrorAction SilentlyContinue
    if ($command) {
        return $command.Source
    }

    foreach ($dir in $CandidateDirs) {
        $path = Join-Path $dir $Name
        if (Test-Path -LiteralPath $path) {
            return $path
        }
    }

    $searchRoots = @(
        "${env:ProgramFiles(x86)}",
        $env:ProgramFiles
    ) | Where-Object { $_ }
    foreach ($rootDir in $searchRoots) {
        $found = Get-ChildItem -Path $rootDir -Filter $Name -Recurse -ErrorAction SilentlyContinue |
            Select-Object -First 1
        if ($found) {
            return $found.FullName
        }
    }

    return $null
}

function Assert-Payload {
    param([Parameter(Mandatory = $true)][string]$Directory)

    foreach ($required in @("SumaFile.exe", "simplefile-service.exe", "sumafile-media.exe", "sumafile-video.exe", "LICENSE-oculante.txt", "LICENSE.txt", "THIRD-PARTY-NOTICES.txt", "THIRD-PARTY.json", "resources.pri", "MainWindow.xbf")) {
        $path = Join-Path $Directory $required
        if (-not (Test-Path -LiteralPath $path)) {
            throw "WinUI payload is missing $required under $Directory."
        }
    }

    # 7-Zip ships as the bundled plugin; the payload must not bring back 1.0.4's tools\7zip.
    $legacySevenZip = Join-Path $Directory "tools\7zip"
    if (Test-Path -LiteralPath $legacySevenZip) {
        throw "WinUI payload must not contain $legacySevenZip; 7-Zip ships as the bundled plugin in plugins\com.sumafile.sevenzip."
    }

    Assert-BundledPlugins -Root (Join-Path $Directory "plugins")
    Assert-MarketplacePackages -Root (Join-Path $Directory "marketplace")
    if (Test-Path -LiteralPath (Join-Path $Directory 'plugins\.sumafile-setup')) {
        throw "Installer-only plugin files must not be included in the portable payload."
    }

    # Plugin data, approvals, the plugin log and user-installed plugins are the app's own files in its install folder;
    # a payload that carried them would ship one machine's state to every user.
    $appOwned = @(Get-AppOwnedPluginItems -InstallDir $Directory)
    if ($appOwned.Count -gt 0) {
        throw "WinUI payload must not contain app-owned plugin files: $($appOwned -join ', ')"
    }
}

function Get-Sha256Hash {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [int]$Attempts = 10,
        [int]$DelayMilliseconds = 500
    )

    $share = [System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete
    for ($attempt = 1; $attempt -le $Attempts; $attempt++) {
        try {
            $stream = [System.IO.File]::Open($Path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, $share)
            try {
                $sha256 = [System.Security.Cryptography.SHA256]::Create()
                try {
                    $hashBytes = $sha256.ComputeHash($stream)
                    return ([System.BitConverter]::ToString($hashBytes) -replace "-", "").ToLowerInvariant()
                }
                finally {
                    $sha256.Dispose()
                }
            }
            finally {
                $stream.Dispose()
            }
        }
        catch {
            if ($attempt -lt $Attempts) {
                Start-Sleep -Milliseconds $DelayMilliseconds
                continue
            }
            throw
        }
    }
}

function Test-TextContains {
    param(
        [string]$Text,
        [Parameter(Mandatory = $true)][string]$Needle
    )

    if ([string]::IsNullOrWhiteSpace($Text)) {
        return $false
    }

    return $Text.IndexOf($Needle, [System.StringComparison]::OrdinalIgnoreCase) -ge 0
}

function Get-LikelyWinUILockHolder {
    param([Parameter(Mandatory = $true)][string]$Path)

    $resolved = $Path
    if (Test-Path -LiteralPath $Path) {
        try {
            $resolved = (Resolve-Path -LiteralPath $Path).Path
        }
        catch {
        }
    }

    $forward = $resolved.Replace('\', '/')
    $processNames = @("SumaFile.exe", "SimpleFile.App.exe", "SimpleFile.exe", "simplefile-service.exe", "sumafile-media.exe", "sumafile-video.exe", "sumafile-sevenzip-backend.exe", "sumafile-remote-backend.exe", "sumafile-git-backend.exe")
    $processes = Get-CimInstance Win32_Process -ErrorAction SilentlyContinue
    if (-not $processes) {
        return @()
    }

    return @(
        $processes | Where-Object {
            $isKnownWinUIProcess = $processNames -contains $_.Name
            $matchesExecutable = (Test-TextContains -Text $_.ExecutablePath -Needle $resolved) -or
                (Test-TextContains -Text $_.ExecutablePath -Needle $forward)
            $matchesCommandLine = (Test-TextContains -Text $_.CommandLine -Needle $resolved) -or
                (Test-TextContains -Text $_.CommandLine -Needle $forward)
            $isKnownWinUIProcess -or $matchesExecutable -or $matchesCommandLine
        } | Select-Object ProcessId, Name, ExecutablePath, CommandLine
    )
}

function Remove-PathWithRetry {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [switch]$Recurse,
        [string]$Context = "path",
        [int]$Attempts = 6,
        [int]$DelayMilliseconds = 750
    )

    if (-not (Test-Path -LiteralPath $Path)) {
        return
    }

    $removeArgs = @{
        LiteralPath = $Path
        Force = $true
        ErrorAction = "Stop"
    }
    if ($Recurse) {
        $removeArgs.Recurse = $true
    }

    for ($attempt = 1; $attempt -le $Attempts; $attempt++) {
        try {
            Remove-Item @removeArgs
            return
        }
        catch {
            if ($attempt -lt $Attempts) {
                Start-Sleep -Milliseconds $DelayMilliseconds
                continue
            }

            $lockHolders = @(Get-LikelyWinUILockHolder -Path $Path)
            if ($lockHolders.Count -gt 0) {
                Write-Warning "Possible WinUI payload lock holders:"
                $lockHolders | ForEach-Object {
                    $detail = if ($_.ExecutablePath) { $_.ExecutablePath } else { $_.CommandLine }
                    Write-Warning ("  PID {0} {1} {2}" -f $_.ProcessId, $_.Name, $detail)
                }
            }

            throw "Could not remove $Context at ${Path} after $Attempts attempts. Close any SumaFile window, installer, smoke-test app, Explorer window, or terminal opened inside that path, then rerun. Original error: $($_.Exception.Message)"
        }
    }
}

function New-WinUIPayload {
    param(
        [Parameter(Mandatory = $true)][string]$PublishDir,
        [Parameter(Mandatory = $true)][string]$ServiceExe,
        [Parameter(Mandatory = $true)][string]$Destination
    )

    if (Test-Path -LiteralPath $Destination) {
        Remove-PathWithRetry -Path $Destination -Recurse -Context "WinUI payload directory"
    }
    New-Item -ItemType Directory -Force -Path $Destination | Out-Null
    Copy-Item -Path (Join-Path $PublishDir "*") -Destination $Destination -Recurse -Force

    $uiExe = Join-Path $Destination "SumaFile.exe"
    foreach ($publishedName in @("SimpleFile.App.exe", "SimpleFile.exe")) {
        $publishedExe = Join-Path $Destination $publishedName
        if ((Test-Path -LiteralPath $publishedExe) -and -not (Test-Path -LiteralPath $uiExe)) {
            Move-Item -LiteralPath $publishedExe -Destination $uiExe -Force
        }
    }

    Copy-Item -LiteralPath $ServiceExe -Destination (Join-Path $Destination "simplefile-service.exe") -Force
    # The service's media process is built into the same folder and ships beside it: the service looks for it
    # next to its own executable. Decoders ported from Oculante carry its MIT licence text.
    $mediaExe = Join-Path (Split-Path -Parent $ServiceExe) "sumafile-media.exe"
    if (-not (Test-Path -LiteralPath $mediaExe)) {
        throw "sumafile-media.exe was not produced beside $ServiceExe."
    }
    Copy-Item -LiteralPath $mediaExe -Destination (Join-Path $Destination "sumafile-media.exe") -Force
    # The video process makes video thumbnails with Windows' own decoders. It is a program apart from the media
    # process: it needs Media Foundation, and a Windows without it must still start the media process.
    $videoExe = Join-Path (Split-Path -Parent $ServiceExe) "sumafile-video.exe"
    if (-not (Test-Path -LiteralPath $videoExe)) {
        throw "sumafile-video.exe was not produced beside $ServiceExe."
    }
    Copy-Item -LiteralPath $videoExe -Destination (Join-Path $Destination "sumafile-video.exe") -Force
    Copy-Item -LiteralPath (Join-Path $root "crates\sumafile-media\LICENSE-oculante.txt") -Destination (Join-Path $Destination "LICENSE-oculante.txt") -Force
    Copy-Item -LiteralPath (Join-Path $root 'target\plugin-stage\Release\plugins') -Destination $Destination -Recurse
    Invoke-Native node @("scripts/prepare-plugins.mjs", "--configuration", "Release", "--verify", $Destination)
    Invoke-Native node @("scripts/write-third-party-notices.mjs", $Destination)
    Assert-Payload $Destination
}

$release = Get-ReleaseMetadata
$version = $release.Display
$numericVersion = $release.Numeric
Write-Host "WinUI release version: $version (numeric $numericVersion)"

if ($RequireUpdaterSignature) {
    if (-not $env:SIMPLEFILE_SIGNING_PRIVATE_KEY) {
        throw "SIMPLEFILE_SIGNING_PRIVATE_KEY is required when -RequireUpdaterSignature is supplied."
    }
    if (-not $env:SIMPLEFILE_UPDATER_PUBLIC_KEY) {
        throw "SIMPLEFILE_UPDATER_PUBLIC_KEY is required when -RequireUpdaterSignature is supplied."
    }
}

# Require both reviewed ZIPs before -Clean can remove a previous candidate.
# Recheck the bytes at each import, even if the cache changes after preflight.
$pluginArgs = @()
if ($OfflinePlugins) {
    Invoke-Native node @("scripts/check-plugin-archives.mjs", "--archives-only")
    $pluginArgs = @("--offline")
}

if ($Clean -and (Test-Path -LiteralPath $distRoot)) {
    Write-Step "Cleaning $distRoot"
    Remove-PathWithRetry -Path $distRoot -Recurse -Context "WinUI dist directory"
}

New-Item -ItemType Directory -Force -Path $distRoot | Out-Null

if (-not $SkipChecks) {
    Invoke-Native node @("scripts/check-winui-packaging.mjs")
}

Write-Step "Build simplefile-service"
$serviceExe = Build-ServiceExecutable

if (-not $SkipChecks) {
    # check:winui runs the C# tests, whose fixtures the test project copies after its build: the Hello plugin
    # (build-fixture-plugin.ps1), the SFTP test server and staged plugins with their bundled.json
    # (the Debug plugin archive). CI prepares these same inputs before check:winui.
    Invoke-Native powershell @("-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "scripts\build-fixture-plugin.ps1")
    Invoke-Native node (@("scripts/prepare-plugins.mjs", "--configuration", "Debug") + $pluginArgs)
    # Test the exact executable that goes into the payload. In particular,
    # ignore a newer timestamp on a stale Debug service or a local override.
    $previousServicePath = $env:SIMPLEFILE_SERVICE_PATH
    $previousProtocol = $env:GIT_ALLOW_PROTOCOL
    $previousLazyFetch = $env:GIT_NO_LAZY_FETCH
    try {
        if ($OfflinePlugins) {
            # check:winui also needs the pinned source checkout. Allow local
            # Git objects only, including for the SDK and partial clones.
            $env:GIT_ALLOW_PROTOCOL = "file"
            $env:GIT_NO_LAZY_FETCH = "1"
        }
        $env:SIMPLEFILE_SERVICE_PATH = $serviceExe
        Write-Step "Run WinUI tests against $serviceExe"
        Invoke-Native node @("scripts/check-winui.mjs")
    }
    finally {
        $env:SIMPLEFILE_SERVICE_PATH = $previousServicePath
        if ($OfflinePlugins) {
            $env:GIT_ALLOW_PROTOCOL = $previousProtocol
            $env:GIT_NO_LAZY_FETCH = $previousLazyFetch
        }
    }
}

Invoke-Native cargo @("build", "-p", "sumafile-media", "--bin", "sumafile-media", "--locked", "--release")
Invoke-Native cargo @("build", "-p", "sumafile-video", "--bin", "sumafile-video", "--locked", "--release")
Write-Step "Import pinned Release plugins and offline marketplace"
Invoke-Native node (@("scripts/prepare-plugins.mjs", "--configuration", "Release") + $pluginArgs)

Write-Step "Publish WinUI unpackaged host"
Invoke-Native dotnet @(
    "publish", $appProject,
    "-c", $Configuration,
    "-r", "win-x64",
    "--self-contained", "true",
    "--nologo"
)

$publishDir = Find-PublishDirectory
if (-not $publishDir) {
    throw "dotnet publish did not produce SumaFile.exe under src-winui\\SimpleFile.App\\bin\\**\\publish."
}

New-WinUIPayload -PublishDir $publishDir -ServiceExe $serviceExe -Destination $payloadDir
Assert-WinUIPayloadOwnership -Path $payloadDir

$portableZip = Join-Path $distRoot "SumaFile_${version}_x64-winui-portable.zip"
$setupName = "SumaFile_${version}_x64-winui-setup.exe"
$setupPath = Join-Path $distRoot $setupName
$msiPath = Join-Path $distRoot "SumaFile_${version}_x64-winui.msi"
$builtSetup = $false
$builtMsi = $false

# A local rebuild can reuse a version and omit the signing keys. Invalidate
# the last setup's metadata before any installer bytes can change.
Remove-PathWithRetry -Path "$setupPath.sig" -Context "previous updater signature"
Remove-PathWithRetry -Path (Join-Path $distRoot "latest-winui.json") -Context "previous updater manifest"

# The setup, the portable ZIP and the MSI are three packagings of the same payload, and each only reads it. The
# setup is the slowest (about a minute of compression on one processor), so it is started first and runs while the
# ZIP and the MSI are made. One after the other they took the sum of the three; this way they take the longest.
$setupJob = $null
try {
if (-not $SkipInstaller) {
    $wixOut = Join-Path $distRoot "wix"
    $setupPlugins = Join-Path $wixOut 'setup-plugins'
    New-SetupPluginStage -Marketplace (Join-Path $payloadDir 'marketplace') -Destination $setupPlugins
    $makensis = Resolve-Tool "makensis.exe" @(
        "C:\Program Files (x86)\NSIS",
        "C:\Program Files\NSIS"
    )
    if ($makensis) {
        $nsi = Join-Path $root "packaging\winui\sumafile-winui.nsi"
        $payloadNsis = $payloadDir.Replace('\', '/')
        $setupNsis = $setupPath.Replace('\', '/')
        $iconNsis = $iconPath.Replace('\', '/')
        $setupJob = Start-BackgroundNative -Title "Build NSIS WinUI setup" -FilePath $makensis -ArgumentList @(
            "/DVERSION=$version",
            "/DNUMERIC_VERSION=$numericVersion",
            "/DPAYLOAD=$payloadNsis",
            "/DSETUP_PLUGINS=$($setupPlugins.Replace('\', '/'))",
            "/DOUTFILE=$setupNsis",
            "/DICON=$iconNsis",
            $nsi
        )
    }
    else {
        $message = "makensis.exe was not found; skipped NSIS WinUI setup."
        if ($RequireInstaller) { throw $message }
        Write-Warning $message
    }
}

Write-Step "Write the portable ZIP"
if (Test-Path -LiteralPath $portableZip) {
    Remove-PathWithRetry -Path $portableZip -Context "existing portable ZIP"
}
# The same entries as Compress-Archive wrote, in about half the time.
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $payloadDir, $portableZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)
Write-Host "Wrote $portableZip"

if (-not $SkipInstaller) {
    # WiX v3 with WixUtilExtension (Product.wxs purges the app-owned plugin items on uninstall); New-WinUIMsi in
    # scripts\lib\wix-msi.ps1 is shared with the MSI lifecycle smoke.
    $wixBin = Resolve-WixBin
    if ($wixBin) {
        Write-Step "Build WiX WinUI MSI"
        $harvested = Join-Path $wixOut "harvested.wxs"
        Invoke-Native (Join-Path $wixBin "heat.exe") @(
            "dir", $payloadDir,
            "-nologo",
            "-cg", "SimpleFileWinUIFiles",
            "-gg",
            "-sfrag",
            "-srd",
            "-sreg",
            "-dr", "INSTALLDIR",
            "-var", "var.PayloadDir",
            "-out", $harvested
        )
        Set-WixPluginGroups -Path $harvested
        $setupHarvest = Join-Path $wixOut 'setup-plugins.wxs'
        Invoke-Native (Join-Path $wixBin 'heat.exe') @(
            'dir', $setupPlugins, '-nologo', '-cg', 'SetupPluginFiles',
            '-gg', '-sfrag', '-srd', '-sreg', '-dr', 'SetupPluginRoot',
            '-var', 'var.SetupPluginsDir', '-out', $setupHarvest
        )
        Set-WixPluginGroups -Path $setupHarvest -SetupPlugins
        $msiBuildPath = Join-Path $distRoot (
            "{0}.tmp-{1}.msi" -f
                [System.IO.Path]::GetFileNameWithoutExtension($msiPath),
                [System.Guid]::NewGuid().ToString("N")
        )
        try {
            New-WinUIMsi -WixBin $wixBin -PayloadDir $payloadDir -HarvestedWxs $harvested -IconPath $iconPath `
                -ProductVersion $numericVersion -WorkDir $wixOut -MsiPath $msiBuildPath
            if (Test-Path -LiteralPath $msiPath) {
                try {
                    Remove-PathWithRetry -Path $msiPath -Context "existing WinUI MSI"
                }
                catch {
                    throw "Could not replace existing WinUI MSI at ${msiPath}. Close any installer or smoke-test process using it, then rerun. Original error: $($_.Exception.Message)"
                }
            }
            Move-Item -LiteralPath $msiBuildPath -Destination $msiPath -Force
        }
        finally {
            if (Test-Path -LiteralPath $msiBuildPath) {
                Remove-Item -LiteralPath $msiBuildPath -Force -ErrorAction SilentlyContinue
            }
        }
        $builtMsi = Test-Path -LiteralPath $msiPath
    }
    else {
        $message = "WiX v3.14.1 or later (candle/heat/light with WixUtilExtension.dll) was not found; skipped WinUI MSI."
        if ($RequireInstaller) { throw $message }
        Write-Warning $message
    }
}

if ($setupJob) {
    $finished = $setupJob
    $setupJob = $null
    Wait-BackgroundNative -Job $finished
    $builtSetup = Test-Path -LiteralPath $setupPath
}
}
finally {
    # Something above failed while the setup was still being built.
    Stop-BackgroundNative -Job $setupJob
}

$signature = ""
$setupSha256 = ""
$setupSize = 0
if ($builtSetup) {
    $setupItem = Get-Item -LiteralPath $setupPath
    $setupSize = $setupItem.Length
    $setupSha256 = Get-Sha256Hash -Path $setupPath
}
$signingKey = $env:SIMPLEFILE_SIGNING_PRIVATE_KEY
$requireUpdaterSignatureValue = if ($RequireUpdaterSignature) { "true" } else { "false" }
if ($builtSetup -and $signingKey) {
    Write-Step "Sign WinUI setup for latest-winui.json"
    try {
        $sigPath = "$setupPath.sig"
        $signArgs = @(
            "scripts/sign-update-payload.mjs",
            "--file=$setupPath",
            "--out=$sigPath",
            "--require-public-key=$requireUpdaterSignatureValue"
        )
        Invoke-Native node $signArgs
        $signature = (Get-Content -LiteralPath $sigPath -Raw).Trim()
    }
    catch {
        Write-Warning "WinUI updater signing failed: $($_.Exception.Message)"
        if ($RequireInstaller -or $RequireUpdaterSignature) { throw }
    }
}
elseif ($RequireUpdaterSignature) {
    throw "NSIS setup was built but could not be signed because SIMPLEFILE_SIGNING_PRIVATE_KEY is not set."
}

$latestArgs = @(
    "scripts/write-latest-winui.mjs",
    "--version=$version",
    "--setup=$setupName",
    "--out=$distRoot",
    "--signature=$signature",
    "--sha256=$setupSha256",
    "--size=$setupSize",
    "--require-installable=$requireUpdaterSignatureValue"
)
Invoke-Native node $latestArgs
if ($RequireUpdaterSignature) {
    Invoke-Native node @("scripts/check-winui-updater.mjs", "--require-signature")
}

if (-not $SkipSmoke) {
    Invoke-Native powershell @("-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "scripts\smoke-winui-startup.ps1")
    Invoke-Native powershell @("-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "scripts\smoke-winui-file-ops.ps1")
    if ($builtMsi) {
        Invoke-Native powershell @("-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "scripts\smoke-winui-msi.ps1")
    }
}

Write-Step "WinUI artifacts"
Get-ChildItem -LiteralPath $distRoot -File | Sort-Object Name | ForEach-Object {
    "{0}`t{1:N1} MB" -f $_.Name, ($_.Length / 1MB)
}

if ($RequireInstaller -and -not $builtSetup) {
    throw "NSIS WinUI setup was required but not produced."
}
if ($RequireInstaller -and -not $builtMsi) {
    throw "WinUI MSI was required but not produced."
}
