#requires -Version 7
$ErrorActionPreference = "Stop"

$root = Resolve-Path (Join-Path $PSScriptRoot "..")
$bundleDir = Join-Path $root "dist\winui"

# Assert-BundledPlugins: the bundled plugin folders and bundled.json in the extracted image.
. (Join-Path $PSScriptRoot "lib\plugin-staging.ps1")
. (Join-Path $PSScriptRoot "lib\smoke-processes.ps1")
$msi = Get-ChildItem -Path $bundleDir -Filter "SumaFile_*_x64-winui.msi" -File |
    Sort-Object LastWriteTime -Descending |
    Select-Object -First 1

$expectedTitle = "SumaFile"
$timeoutSeconds = 25

if (-not $msi) {
    throw "No WinUI MSI found in $bundleDir. Run 'npm run build:winui:release' first."
}

# MSI administrative extraction still hits MAX_PATH for the setup-only
# plugin filenames. Keep the disposable prefix short, with the full nonce.
$smokeRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("sf-msi-" + [System.Guid]::NewGuid().ToString("N"))
$extractDir = Join-Path $smokeRoot "i"
$extractLog = Join-Path $smokeRoot "extract.log"
New-Item -ItemType Directory -Force -Path $extractDir | Out-Null

$process = $null
$extractedExeDir = $null

# The extracted app must never touch the user's data: it scans only the extracted plugins folder, keeps approvals,
# plugin data, the plugin log, metadata.db and app data under $smokeRoot, so the bundled remote plugin imports no
# real profiles and seeds nothing into the real settings. It starts the bundled Git backend, so git gets an empty
# global config under $smokeRoot and no system config: a developer's core.hooksPath, commit.gpgsign or
# init.defaultBranch can never run, prompt or change a result.
$smokeAppDataDir = Join-Path $smokeRoot "app-data"
$smokeGitConfig = Join-Path $smokeRoot "gitconfig"
[System.IO.File]::WriteAllText($smokeGitConfig, "")
$smokeEnvironment = [ordered]@{
    SUMAFILE_PLUGIN_ROOTS = $null
    SIMPLEFILE_SERVICE_PATH = $null
    SIMPLEFILE_UPDATE_MANIFEST_JSON = $null
    SIMPLEFILE_UPDATE_MANIFEST_PATH = Join-Path $smokeRoot 'offline.json'
    SUMAFILE_PLUGIN_APPROVALS_PATH = Join-Path $smokeRoot "plugin-approvals.json"
    SUMAFILE_PLUGIN_DATA_ROOT = Join-Path $smokeRoot "plugins-data"
    SUMAFILE_PLUGIN_LOG_PATH = Join-Path $smokeRoot "plugins.log"
    SIMPLEFILE_METADATA_DB = Join-Path $smokeAppDataDir "metadata.db"
    SIMPLEFILE_APP_DATA_DIR = $smokeAppDataDir
    GIT_CONFIG_GLOBAL = $smokeGitConfig
    GIT_CONFIG_NOSYSTEM = "1"
}
$previousEnvironment = @{}
foreach ($name in $smokeEnvironment.Keys) {
    $previousEnvironment[$name] = [System.Environment]::GetEnvironmentVariable($name, "Process")
}

try {
    $msiArgs = @("/a", ('"' + $msi.FullName + '"'), "/qn", "/norestart", ('TARGETDIR="' + $extractDir + '"'), '/l*v', ('"' + $extractLog + '"'))
    $msiexec = Start-Process -FilePath "$env:SystemRoot\System32\msiexec.exe" -WindowStyle Hidden -ArgumentList $msiArgs -Wait -PassThru
    if ($msiexec.ExitCode -ne 0) {
        $detail = if (Test-Path -LiteralPath $extractLog) {
            Select-String -LiteralPath $extractLog -Pattern '^Error [0-9]+' | Select-Object -First 1 -ExpandProperty Line
        }
        throw "WinUI MSI administrative extraction failed with exit code $($msiexec.ExitCode). $detail"
    }

    $exe = Get-ChildItem -Path $extractDir -Filter "SumaFile.exe" -Recurse -File |
        Select-Object -First 1
    if (-not $exe) {
        throw "WinUI MSI extraction did not contain SumaFile.exe under $extractDir."
    }

    $service = Get-ChildItem -Path $extractDir -Filter "simplefile-service.exe" -Recurse -File |
        Select-Object -First 1
    if (-not $service) {
        throw "WinUI MSI extraction did not contain simplefile-service.exe."
    }
    # The service's media process ships beside it; without it, formats such as PSD and camera RAW lose their thumbnails.
    if (-not (Test-Path -LiteralPath (Join-Path $service.DirectoryName "sumafile-media.exe"))) {
        throw "WinUI MSI extraction did not contain sumafile-media.exe beside simplefile-service.exe."
    }
    # The video process ships beside it too; without it, video thumbnails fall back to Windows' own.
    if (-not (Test-Path -LiteralPath (Join-Path $service.DirectoryName "sumafile-video.exe"))) {
        throw "WinUI MSI extraction did not contain sumafile-video.exe beside simplefile-service.exe."
    }

    Write-Host "Extracted $($msi.Name) to $extractDir."
    Write-Host "Extracted executable version: $($exe.VersionInfo.ProductVersion)."

    Assert-BundledPlugins -Root (Join-Path $exe.DirectoryName "plugins")
    Assert-MarketplacePackages -Root (Join-Path $exe.DirectoryName "marketplace")
    if (Test-Path -LiteralPath (Join-Path $exe.DirectoryName "tools\7zip")) {
        throw "WinUI MSI extraction must not contain tools\7zip; 7-Zip ships as the bundled plugin."
    }
    Write-Host "Extracted MSI carries the bundled plugins."

    $extractedExeDir = $exe.DirectoryName
    New-Item -ItemType Directory -Force -Path $smokeAppDataDir | Out-Null
    $smokeEnvironment["SIMPLEFILE_SERVICE_PATH"] = $service.FullName
    $smokeEnvironment["SUMAFILE_PLUGIN_ROOTS"] = Join-Path $extractedExeDir "plugins"
    foreach ($name in $smokeEnvironment.Keys) {
        [System.Environment]::SetEnvironmentVariable($name, $smokeEnvironment[$name], "Process")
    }
    $process = Start-Process -FilePath $exe.FullName -WorkingDirectory $exe.DirectoryName -PassThru
    $windowProcess = $null
    $deadline = (Get-Date).AddSeconds($timeoutSeconds)

    do {
        Start-Sleep -Milliseconds 500
        if ($process.HasExited) { break }
        $process.Refresh()
        if ($process.MainWindowTitle -eq $expectedTitle -and $process.Responding) {
            $windowProcess = $process
            break
        }
    } while ((Get-Date) -lt $deadline)

    if (-not $windowProcess) {
        $lastTitle = if (!$process.HasExited) { $process.MainWindowTitle } else { "<process exited>" }
        throw "Extracted WinUI executable did not expose '$expectedTitle' within $timeoutSeconds seconds. Last title: '$lastTitle'."
    }

    Write-Host "WinUI MSI artifact smoke passed: PID $($windowProcess.Id), title '$($windowProcess.MainWindowTitle)'."
}
finally {
    $children = @(Get-SumaFileSmokeChildren -Parent $process -Root $extractedExeDir)
    # Keep the original process handle through shutdown. Never reopen a
    # possibly recycled PID to close the test window.
    if ($process -and !$process.HasExited) {
        [void]$process.CloseMainWindow()
        if (!$process.WaitForExit(5000)) {
            $process.Kill()
            [void]$process.WaitForExit(5000)
        }
    }
    if ($process) { $process.Dispose() }

    foreach ($name in $smokeEnvironment.Keys) {
        [System.Environment]::SetEnvironmentVariable($name, $previousEnvironment[$name], "Process")
    }

    Stop-SumaFileSmokeChildren -Children $children
    $verified = (Resolve-Path -LiteralPath $smokeRoot).ProviderPath
    if ($verified -ine $smokeRoot -or [IO.Path]::GetDirectoryName($verified) -ine [IO.Path]::GetTempPath().TrimEnd('\') -or
        [IO.Path]::GetFileName($verified) -cnotmatch '^sf-msi-[a-f0-9]{32}$' -or
        (Get-Item -LiteralPath $verified -Force).Attributes -band [IO.FileAttributes]::ReparsePoint -or
        (Get-ChildItem -LiteralPath $verified -Recurse -Force -Attributes ReparsePoint | Select-Object -First 1)) {
        throw "Unexpected MSI extraction folder: $verified"
    }
    Remove-Item -LiteralPath $verified -Recurse -Force
}
