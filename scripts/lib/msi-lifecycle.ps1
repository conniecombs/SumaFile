#requires -Version 5.1
# Helpers for two disposable per-user products built from the release payload.
$script:LifecycleUpgradeCode = '{187C13BB-A9BA-4FD5-A6BA-9EBC2F99B3EE}'
$script:LifecycleRegistryKey = 'HKCU:\Software\SumaFile\WinUI-LifecycleSmoke'

function Assert-LifecycleDirectory([string]$Path) {
    if ($Path -notmatch '^[A-Za-z]:\\' -or [IO.Path]::GetFullPath($Path) -cne $Path -or
        [IO.DriveInfo]::new([IO.Path]::GetPathRoot($Path)).DriveType -ne 'Fixed') {
        throw "Expected a local, absolute MSI test path: $Path"
    }
    for ($dir = [IO.DirectoryInfo]::new($Path); $dir; $dir = $dir.Parent) {
        if (!$dir.Exists -or $dir.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Missing or linked MSI test directory: $dir"
        }
    }
}

function Assert-LifecycleRoot([string]$Path) {
    Assert-LifecycleDirectory $Path
    if ([IO.Path]::GetDirectoryName($Path) -ine [IO.Path]::GetTempPath().TrimEnd('\') -or
        [IO.Path]::GetFileName($Path) -cnotmatch '^sumafile-msi-lifecycle-[a-f0-9]{32}$' -or
        (Resolve-Path -LiteralPath $Path).ProviderPath -ine $Path) {
        throw "Unexpected MSI test root: $Path"
    }
}

# A separate NSIS entry is allowed only when the installed application is
# never launched. Require the known owner and capture its registration and
# files for comparison. Unknown installs still block the test.
function Get-LifecycleNeighbor([object[]]$Entries, [switch]$InstallerOnly) {
    if (!$Entries.Count) { return }
    $entry = $Entries[0]
    if (!$InstallerOnly -or $Entries.Count -ne 1 -or $entry.KeyName -ine 'SumaFile-WinUI') {
        throw 'An existing per-user SumaFile installation blocks the lifecycle test.'
    }
    $folder = $entry.InstallLocation
    Assert-LifecycleDirectory $folder
    if ($entry.Values.UninstallString -ine ('"' + $folder + '\uninstall.exe"') -or
        $entry.Values.DisplayIcon -ine "$folder\SumaFile.exe" -or
        $entry.Values.Publisher -ne 'SumaFile Team' -or
        (Test-PathUnderFolder ([IO.Path]::GetTempPath()) $folder) -or
        (Test-PathUnderFolder $folder ([IO.Path]::GetTempPath()))) {
        throw 'Unrecognized or overlapping NSIS installation.'
    }
    foreach ($name in 'uninstall.exe','SumaFile.exe','simplefile-service.exe') {
        Assert-MsiPluginItem (Join-Path $folder $name) $false
    }
    $snapshot = @{}
    $key = Get-Item -LiteralPath $entry.Key
    foreach ($name in $key.GetValueNames()) {
        $snapshot["registry:$name"] = $key.GetValue($name) | ConvertTo-Json -Compress
    }
    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push($folder)
    while ($pending.Count) {
        foreach ($item in Get-ChildItem -LiteralPath $pending.Pop() -Force -ErrorAction Stop) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked NSIS item.' }
            if ($item.PSIsContainer) {
                $pending.Push($item.FullName)
                $snapshot[$item.FullName] = '<dir>'
            } else {
                $snapshot[$item.FullName] = Get-PluginStagingSha256Shared $item.FullName
            }
        }
    }
    $snapshot
}

function New-LifecycleHarvest([string]$Source, [string]$Destination) {
    # Heat emits explicit component GUIDs. Product.wxs changes only the two
    # authored ones. Rotate the component GUIDs once and use the same pair of
    # fragments for both versions so repair and migration remain meaningful.
    New-Item -ItemType Directory -Path $Destination -ErrorAction Stop | Out-Null
    $setup = Join-Path $Source 'setup-plugins'
    Assert-LifecycleDirectory $setup
    if (Get-ChildItem -LiteralPath $setup -Recurse -Force -Attributes ReparsePoint | Select-Object -First 1) {
        throw 'Unexpected link in the installer plugin source.'
    }
    Copy-Item -LiteralPath $setup -Destination $Destination -Recurse
    $seen = [Collections.Generic.HashSet[guid]]::new()
    foreach ($file in 'harvested.wxs','setup-plugins.wxs') {
        $doc = [xml]::new()
        $doc.XmlResolver = $null
        $doc.Load((Join-Path $Source $file))
        $components = $doc.GetElementsByTagName('Component', 'http://schemas.microsoft.com/wix/2006/wi')
        if (!$components.Count) { throw "No harvested MSI components in $file." }
        foreach ($component in $components) {
            $guid = [guid]$component.GetAttribute('Guid')
            if ($guid -eq [guid]::Empty -or !$seen.Add($guid)) { throw "Invalid component GUID in $file." }
            $component.SetAttribute('Guid', [guid]::NewGuid().ToString('B'))
        }
        $doc.Save((Join-Path $Destination $file))
    }
    Write-Host "Isolated $($seen.Count) file components for this pair of MSI packages."
    Join-Path $Destination 'harvested.wxs'
}

function Assert-LifecycleOwner([string]$Root, [string]$ProductCode) {
    Assert-LifecycleRoot $Root
    $folder = Join-Path $Root 'SumaFile Custom'
    Assert-LifecycleDirectory $folder
    $related = @(Get-MsiRelatedProductCodes -UpgradeCode $script:LifecycleUpgradeCode)
    $remembered = Get-ItemProperty -LiteralPath $script:LifecycleRegistryKey -Name InstallDir -ErrorAction Stop
    if ($related.Count -ne 1 -or $related[0] -ine $ProductCode -or
        !(Test-MsiProductRegistered -ProductCode $ProductCode) -or $remembered.InstallDir -ine "$folder\") {
        throw "Cannot confirm the disposable MSI owner of $folder. Preserve the logs for inspection."
    }
}

function Invoke-LifecycleInstaller([string]$Root, [string]$Step, [string]$Arguments, [string]$ExpectNewerProduct) {
    Assert-LifecycleRoot $Root
    $log = Join-Path $Root "$Step.log"
    $options = $Arguments + ' /qn /norestart MSIRESTARTMANAGERCONTROL=Disable /l*v "' + $log + '"'
    Write-Host "MSI $Step - $log"
    $run = Start-Process -FilePath "$env:SystemRoot\System32\msiexec.exe" -ArgumentList $options -Wait -PassThru -WindowStyle Hidden
    if ($ExpectNewerProduct) {
        # A sharing failure, policy denial or busy installer is not evidence
        # that the linked WiX downgrade condition refused this package.
        if ($run.ExitCode -ne 1603 -or
            !(Select-String -LiteralPath $log -SimpleMatch 'A newer version of SumaFile is already installed.' -Quiet) -or
            !(Select-String -LiteralPath $log -SimpleMatch "WIX_DOWNGRADE_DETECTED = $ExpectNewerProduct" -Quiet)) {
            throw "Expected a downgrade refusal for $ExpectNewerProduct. See $log."
        }
        Write-Host 'Windows Installer refused the earlier version.'
        return
    }
    if ($run.ExitCode -ne 0) { throw "MSI $Step returned $($run.ExitCode). See $log." }
}

function Assert-LifecycleFile([string]$Source, [string]$Installed) {
    Assert-LifecycleDirectory (Split-Path -Parent $Installed)
    Assert-MsiPluginItem $Installed $false
    if ((Get-PluginStagingSha256 $Source) -cne (Get-PluginStagingSha256 $Installed)) {
        throw "Installed file differs from its original payload: $Installed"
    }
}


function Test-LifecycleSetupCollision([string]$Root, [string]$InstallDir) {
    # Compile the same read-only decision as Setup. The probe has no install
    # section, shutdown logic or registry writes. Use the test MSI registration.
    $compiler = @(${env:ProgramFiles(x86)}, $env:ProgramFiles) | ForEach-Object { Join-Path $_ 'NSIS\makensis.exe' } |
        Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    if (!$compiler) { throw 'NSIS is required for the Setup collision probe.' }
    $probe = Join-Path $Root 'setup-check.exe'
    & $compiler /V2 /WX /NOCONFIG "/DPROBE=$probe" "$PSScriptRoot\..\tests\msi-path-probe.nsi"
    if ($LASTEXITCODE) { throw 'Could not compile the read-only Setup path check.' }
    $paths = [ordered]@{
        (Join-Path $Root 'Fresh') = 20
        $InstallDir = 22
        (Join-Path $InstallDir 'Fresh') = 22
        $Root = 22
    }
    foreach ($path in $paths.Keys) {
        $check = Start-Process -FilePath $probe -ArgumentList "/D=$path" -WindowStyle Hidden -PassThru -Wait
        if ($check.ExitCode -ne $paths[$path]) { throw "Unexpected Setup result $($check.ExitCode) for $path." }
    }
    Write-Host 'Setup accepted a fresh sibling and refused the MSI folder, child and parent.'
}
