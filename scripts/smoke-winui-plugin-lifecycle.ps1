#requires -Version 7.2
# Rehearse an upgrade from a pre-Auto-Tagger build without opening any windows,
# changing the product registration, starting SumaFile or creating user shortcuts.
# Both checkouts must be trusted and contain their matching dist\winui\payload.
# Example: .\scripts\smoke-winui-plugin-lifecycle.ps1 -PreviousRoot D:\Builds\before
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PreviousRoot,
    [ValidateSet('Both','NSIS','MSI')][string]$Type = 'Both',
    [string]$MakeNsis = "${env:ProgramFiles(x86)}\NSIS\makensis.exe"
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Windows is required.' }
$current = (Resolve-Path -LiteralPath "$PSScriptRoot\..").Path
$previous = (Resolve-Path -LiteralPath $PreviousRoot).Path
if ($current -eq $previous) { throw 'Supply two distinct releases.' }
$tagger = 'com.sumafile.intelligentautotagger'
$archive = 'marketplace\SumaFile.IntelligentAutoTagger.sfplugin'
if ((Test-Path -LiteralPath "$previous\dist\winui\payload\$archive") -or
    !(Test-Path -LiteralPath "$current\dist\winui\payload\$archive")) {
    throw 'Build a pre-tagger payload and a current payload first.'
}
. "$PSScriptRoot\lib\wix-msi.ps1"
$nonce = [guid]::NewGuid().ToString('N')
$parent = (Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).Path.TrimEnd('\')
# The temporary directory will be a literal in the private NSIS definition.
if ($parent -notmatch '^[A-Za-z]:\\[-a-zA-Z0-9 _().\\]+$') { throw 'Use a simple local TEMP path.' }
$run = "$parent\sf-lifecycle-$nonce"
$nsis = "$run\nsis"
$msi = "$run\msi"
$nsisKey = "Software\SumaFile-NSIS-$nonce"
$msiKey = "Software\SumaFile-MSI-$nonce"
$upgradeCode = [guid]::NewGuid().ToString('D').ToUpperInvariant()
$memoryGuid = [guid]::NewGuid().ToString('D').ToUpperInvariant()
New-Item -ItemType Directory -Path $run | Out-Null
Write-Host "Lifecycle evidence in $run"
$checks = [Collections.Generic.List[string]]::new()

function Confirm-Stage([string]$Message) {
    Write-Host "PASS  $Message"
    $checks.Add($Message)
    $checks | Set-Content -LiteralPath "$run\passed.txt"
}

function Invoke-SilentSetup([string]$Program, [string[]]$Options) {
    $info = [Diagnostics.ProcessStartInfo]::new($Program)
    $info.CreateNoWindow = $true
    $info.WindowStyle = 'Hidden'
    $info.UseShellExecute = $false
    $info.WorkingDirectory = $run
    foreach ($option in $Options) { $info.ArgumentList.Add($option) }
    $proc = [Diagnostics.Process]::Start($info)
    try {
        if (!$proc.WaitForExit(180000)) { throw "Setup timed out. See $run." }
        if ($proc.ExitCode) { throw "$Program $Options failed, code $($proc.ExitCode). See $run." }
    } finally { $proc.Dispose() }
}

function New-Fixture([string]$Source, [string]$Label, [string]$Version) {
    $payload = "$Source\dist\winui\payload"
    $dir = "$run\$Label"
    $icon = "$Source\packaging\winui\icon.ico"
    $stage = "$dir\setup-plugins"
    $definition = "$dir\packaging\winui"
    $lib = "$dir\scripts\lib"
    New-Item -ItemType Directory -Path $definition,$lib | Out-Null
    # Use each build's own package allowlist and heat group rules.
    . "$Source\scripts\lib\plugin-staging.ps1"
    New-SetupPluginStage -Marketplace "$payload\marketplace" -Destination $stage

    if ($Type -ne 'MSI') {
        # Relocate the default and registry key. Omit shell links and the process
        # stopper so the fixture can neither affect another copy nor relaunch.
        $sourceText = [IO.File]::ReadAllText("$Source\packaging\winui\sumafile-winui.nsi")
        $text = $sourceText.Replace('Software\Microsoft\Windows\CurrentVersion\Uninstall\SumaFile-WinUI', $nsisKey).
            Replace('$LOCALAPPDATA\Programs\SumaFile-WinUI', $nsis).
            Replace('!define MsiKey "Software\SumaFile\WinUI"', '!define MsiKey "' + $msiKey + '"').
            Replace('SetCompressor /SOLID lzma', 'SetCompressor zlib')
        if ($text.Contains('!include "SetupOwnership.nsh"') -and !$text.Contains('!define MsiKey "' + $msiKey + '"')) {
            throw 'Unexpected MSI ownership key.'
        }
        foreach ($header in 'SetupOwnership.nsh','InstallationGate.nsh','UpdateHandoff.nsh','SetupHost.nsh') {
            if ($text.Contains('!include "' + $header + '"')) {
                Copy-Item -LiteralPath "$Source\packaging\winui\$header" -Destination $dir
            }
        }
        $text = $text -replace '(?m)^.*\$(?:SMPROGRAMS|DESKTOP).*$',''
        $text = $text -replace '(?ms)^Function \.onInstSuccess.*?^FunctionEnd',''
        # This is a manual component test. Do not compile a service launcher
        # or allow a checked handoff into the isolated registration fixture.
        $text = $text -replace '(?m)^.*!insertmacro VerifyUpdate(?:Checkpoint|Source)\b.*$','      Abort'
        $text = $text -replace '(?m)^.*(?:InstalledProcesses\.nsh|UpdateCheckpoint\.nsh|DefineProcessScan|DefineStopInstalledProcesses|Call (?:un\.)?(?:WaitFor|Stop)InstalledProcesses|Var WasRunning).*$',''
        if (!$text.Contains('InstallDir "' + $nsis + '"') -or !$text.Contains('!define PluginKey "' + $nsisKey + '"') -or
            $text -match 'SumaFile-WinUI|CreateShortCut|InstalledProcesses|VerifyUpdate(?:Checkpoint|Source)|\$LOCALAPPDATA|\$DESKTOP|\$SMPROGRAMS|\bExec(?:Wait|ToStack)?\b') {
            throw 'Unexpected NSIS definition. Review fixture isolation before running.'
        }
        [IO.File]::WriteAllText("$dir\fixture.nsi", $text)
        & $MakeNsis /V2 "/DVERSION=$Version" "/DNUMERIC_VERSION=$Version" "/DPAYLOAD=$payload" "/DSETUP_PLUGINS=$stage" "/DOUTFILE=$dir\setup.exe" "/DICON=$icon" "$dir\fixture.nsi"
        if ($LASTEXITCODE) { throw "NSIS compilation failed for $Label." }
    }

    if ($Type -ne 'NSIS') {
        Copy-Item -LiteralPath "$Source\scripts\lib\wix-msi.ps1" -Destination $lib
        Copy-Item -LiteralPath "$Source\LICENSE" -Destination $dir
        . "$lib\wix-msi.ps1"
        $bin = Resolve-WixBin
        if (!$bin) { throw 'WiX 3.14.1 or later is required.' }
        # Keep the lifecycle product, install-directory memory, feature tree,
        # major upgrade and uninstall purge. Remove the Start menu component.
        $xml = [IO.File]::ReadAllText("$Source\packaging\winui\Product.wxs")
        $xml = $xml.Replace('187C13BB-A9BA-4FD5-A6BA-9EBC2F99B3EE', $upgradeCode).
            Replace('DC3A2594-BB18-4FA4-87D6-2E500438BA5A', $memoryGuid).
            Replace('Software\SumaFile\WinUI-LifecycleSmoke', $msiKey).
            Replace('Name="SumaFile"', 'Name="SumaFile isolated lifecycle"').
            Replace('CompressionLevel="high"', 'CompressionLevel="low"')
        $xml = $xml -replace '(?s)<Directory Id="ProgramMenuFolder">.*?</Directory>', ''
        $xml = $xml -replace '(?s)<DirectoryRef Id="ApplicationProgramsFolder">.*?</DirectoryRef>', ''
        $xml = $xml.Replace('<ComponentRef Id="ApplicationShortcut" />', '')
        if (!$xml.Contains($msiKey) -or !$xml.Contains($memoryGuid) -or $xml -match '<Shortcut\b|<DirectoryRef Id="ApplicationProgramsFolder"') {
            throw 'Unexpected MSI definition. Review fixture isolation before running.'
        }
        [IO.File]::WriteAllText("$definition\Product.wxs", $xml)
        Invoke-WixTool "$bin\heat.exe" @('dir',$payload,'-nologo','-cg','SimpleFileWinUIFiles','-gg','-sfrag','-srd','-sreg','-dr','INSTALLDIR','-var','var.PayloadDir','-out',"$dir\harvested.wxs")
        Set-WixPluginGroups -Path "$dir\harvested.wxs"
        Invoke-WixTool "$bin\heat.exe" @('dir',$stage,'-nologo','-cg','SetupPluginFiles','-gg','-sfrag','-srd','-sreg','-dr','SetupPluginRoot','-var','var.SetupPluginsDir','-out',"$dir\setup-plugins.wxs")
        Set-WixPluginGroups -Path "$dir\setup-plugins.wxs" -SetupPlugins
        New-WinUIMsi -WixBin $bin -PayloadDir $payload -HarvestedWxs "$dir\harvested.wxs" -IconPath $icon -ProductVersion $Version -WorkDir "$dir\obj" -MsiPath "$dir\fixture.msi" -LifecycleSmoke
    }
}

function Assert-Install([string]$Path, [bool]$IsCurrent, [bool]$Custom, [bool]$Selected) {
    $pluginRoot = "$Path\plugins\.sumafile-setup"
    $payload = if ($IsCurrent) { "$current\dist\winui\payload" } else { "$previous\dist\winui\payload" }
    foreach ($file in 'SumaFile.exe','SumaFile.dll','simplefile-service.exe','plugins\bundled.json') {
        if ((Get-FileHash -LiteralPath "$Path\$file").Hash -ne (Get-FileHash -LiteralPath "$payload\$file").Hash) {
            throw "Wrong installed file $Path\$file."
        }
    }
    foreach ($id in 'sevenzip','git') {
        if (!(Test-Path -LiteralPath "$Path\plugins\com.sumafile.$id\plugin.json")) { throw "Missing $id." }
    }
    if ((Test-Path -LiteralPath "$Path\plugins\com.sumafile.remote\plugin.json") -eq $Custom -or
        (Test-Path -LiteralPath "$pluginRoot\com.sumafile.textinspector\plugin.json") -ne $Custom -or
        (Test-Path -LiteralPath "$pluginRoot\com.sumafile.filemix\plugin.json")) {
        throw "Existing component selections changed in $Path."
    }
    if ((Test-Path -LiteralPath "$Path\$archive") -ne $IsCurrent -or
        (Test-Path -LiteralPath "$pluginRoot\$tagger\plugin.json") -ne $Selected) {
        throw "Unexpected Auto-Tagger marketplace or setup selection in $Path."
    }
    if ($IsCurrent -and (Get-FileHash -LiteralPath "$Path\$archive").Hash -ne (Get-FileHash -LiteralPath "$payload\$archive").Hash) {
        throw 'Installed marketplace package differs from the candidate.'
    }
    if ($Selected) {
        $source = "$run\after\setup-plugins\$tagger"
        foreach ($file in Get-ChildItem -LiteralPath $source -File) {
            if ((Get-FileHash -LiteralPath "$pluginRoot\$tagger\$($file.Name)").Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash) {
                throw "Auto-Tagger setup file mismatch for $($file.Name)."
            }
        }
    }
}

function Assert-PrivateFiles([string]$Path, [switch]$Seed) {
    foreach ($file in 'plugins\com.example.mine\plugin.json','plugins-data\mine\state.txt','plugin-approvals.json','plugins.log') {
        if ($Seed) {
            New-Item -ItemType Directory -Force -Path (Split-Path -Parent "$Path\$file") | Out-Null
            [IO.File]::WriteAllText("$Path\$file", $nonce)
        }
        if ([IO.File]::ReadAllText("$Path\$file") -cne $nonce) { throw "Damaged private file $file." }
    }
}

$features = 'SevenZip','Remote','Git','TextInspector','FileMix','IntelligentAutoTagger'
function Assert-Selection([string]$Path, [string[]]$Selected) {
    $payload = "$current\dist\winui\payload"
    $setup = "$run\after\setup-plugins"
    foreach ($source in "$payload\plugins", $setup) {
        $target = if ($source -eq $setup) { "$Path\plugins\.sumafile-setup" } else { "$Path\plugins" }
        if ((Get-FileHash -LiteralPath "$target\bundled.json").Hash -ne (Get-FileHash -LiteralPath "$source\bundled.json").Hash) {
            throw "Incorrect bundled.json in $target."
        }
    }
    foreach ($feature in $features) {
        $id = 'com.sumafile.' + $feature.ToLowerInvariant()
        $bundled = $feature -in 'SevenZip','Remote','Git'
        $source = if ($bundled) { "$payload\plugins\$id" } else { "$setup\$id" }
        $target = if ($bundled) { "$Path\plugins\$id" } else { "$Path\plugins\.sumafile-setup\$id" }
        if ($feature -notin $Selected) {
            if ((Test-Path -LiteralPath $target) -and (Get-ChildItem -LiteralPath $target -File -Recurse -Force)) {
                throw "Unselected $feature left files in $target."
            }
            continue
        }
        if (!(Test-Path -LiteralPath "$target\plugin.json" -PathType Leaf)) { throw "Missing $feature in $Path." }
        foreach ($file in Get-ChildItem -LiteralPath $source -Recurse -File -Force) {
            $relative = [IO.Path]::GetRelativePath($source, $file.FullName)
            if ((Get-FileHash -LiteralPath "$target\$relative").Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash) {
                throw "Incorrect installed $feature file $relative."
            }
        }
    }
    foreach ($file in Get-ChildItem -LiteralPath "$payload\marketplace" -File) {
        if ((Get-FileHash "$Path\marketplace\$($file.Name)").Hash -ne (Get-FileHash $file.FullName).Hash) {
            throw "Incorrect offline marketplace package $($file.Name)."
        }
    }
    Assert-PrivateFiles $Path
}

function Assert-Removed([string]$Path, [string]$Key) {
    $end = [datetime]::UtcNow.AddSeconds(30)
    while ((Test-Path -LiteralPath $Path) -or (Test-Path -LiteralPath "HKCU:\$Key")) {
        if ([datetime]::UtcNow -ge $end) { throw "Leftovers at $Path or HKCU:\$Key." }
        Start-Sleep -Milliseconds 200
    }
}

function Uninstall-NsisFixture {
    $registered = Get-ItemPropertyValue -LiteralPath "HKCU:\$nsisKey" -Name InstallLocation
    if ($registered -ne $nsis -or (Resolve-Path -LiteralPath $nsis).Path -ne $nsis -or
        (Get-Item -LiteralPath $nsis).LinkType) { throw 'Unexpected NSIS fixture location.' }
    Invoke-SilentSetup "$nsis\uninstall.exe" @('/S')
    Assert-Removed $nsis $nsisKey
}

function Test-NsisFixture {
    Assert-Removed $nsis $nsisKey
    try {
        Invoke-SilentSetup "$run\after\setup.exe" @('/S')
        Assert-Install $nsis $true $false $false
        Uninstall-NsisFixture
        Confirm-Stage 'NSIS clean install leaves Auto-Tagger optional and uninstalls cleanly'
        Invoke-SilentSetup "$run\before\setup.exe" @('/S','/TextInspector=1','/Remote=0')
        Assert-Install $nsis $false $true $false
        Assert-PrivateFiles $nsis -Seed
        Invoke-SilentSetup "$run\after\setup.exe" @('/S')
        Assert-Install $nsis $true $true $false
        Assert-PrivateFiles $nsis
        Confirm-Stage 'NSIS upgrade preserves choices and user data, new feature off'
        Invoke-SilentSetup "$run\after\setup.exe" @('/S','/IntelligentAutoTagger=1')
        Assert-Install $nsis $true $true $true
        Invoke-SilentSetup "$run\after\setup.exe" @('/S')
        Assert-Install $nsis $true $true $true
        Invoke-SilentSetup "$run\after\setup.exe" @('/S','/IntelligentAutoTagger=0')
        Assert-Install $nsis $true $true $false
        Assert-PrivateFiles $nsis
        Confirm-Stage 'NSIS opt-in, remembered selection and opt-out'
        foreach ($selected in @('None') + $features) {
            $options = foreach ($feature in $features) { "/$feature=$([int]($feature -eq $selected))" }
            Invoke-SilentSetup "$run\after\setup.exe" (@('/S') + $options)
            Assert-Selection $nsis $selected
        }
        Confirm-Stage 'NSIS no plugins and each independent selection'
        $all = foreach ($feature in $features) { "/$feature=1" }
        foreach ($removed in $features) {
            Invoke-SilentSetup "$run\after\setup.exe" (@('/S') + $all)
            Assert-Selection $nsis $features
            Invoke-SilentSetup "$run\after\setup.exe" @('/S',"/$removed=0")
            Assert-Selection $nsis ($features -ne $removed)
        }
        Confirm-Stage 'NSIS removing each plugin preserves the other five and private files'
    } finally {
        if (Test-Path -LiteralPath "HKCU:\$nsisKey") { Uninstall-NsisFixture }
    }
    Assert-Removed $nsis $nsisKey
    Confirm-Stage 'NSIS removal after upgrade'
}

function Invoke-MsiFixture([string]$Label, [string[]]$Options) {
    Invoke-SilentSetup "$env:SystemRoot\System32\msiexec.exe" ($Options + @('/qn','/norestart','ARPSYSTEMCOMPONENT=1',"/l*v","$run\$Label.log"))
}

function Test-MsiFixture {
    $v1 = "$run\before\fixture.msi"
    $v2 = "$run\after\fixture.msi"
    $one = Get-MsiPropertyValue $v1 'ProductCode'
    $two = Get-MsiPropertyValue $v2 'ProductCode'
    if (!$one -or !$two -or $one -eq $two -or (Test-MsiProductRegistered $one) -or (Test-MsiProductRegistered $two)) {
        throw 'MSI fixtures must use two new ProductCodes.'
    }
    foreach ($package in $v1,$v2) {
        $code = Get-MsiPropertyValue $package 'UpgradeCode'
        if ($code -ne "{$upgradeCode}" -or @(Get-MsiRelatedProductCodes $code).Count) { throw 'Unsafe UpgradeCode.' }
    }
    Assert-Removed $msi $msiKey
    $destination = "INSTALLDIR=$msi"
    try {
        Invoke-MsiFixture 'clean' @('/i',$v2,$destination)
        Assert-Install $msi $true $false $false
        Invoke-MsiFixture 'remove-clean' @('/x',$two)
        Assert-Removed $msi $msiKey
        Confirm-Stage 'MSI clean install leaves Auto-Tagger optional and uninstalls cleanly'
        Invoke-MsiFixture 'prior' @('/i',$v1,$destination,'ADDLOCAL=MainFeature,SevenZip,Git,TextInspector')
        Assert-Install $msi $false $true $false
        Assert-PrivateFiles $msi -Seed
        Invoke-MsiFixture 'upgrade' @('/i',$v2,$destination)
        if ((Test-MsiProductRegistered $one) -or !(Test-MsiProductRegistered $two)) { throw 'Major upgrade failed.' }
        Assert-Install $msi $true $true $false
        Assert-PrivateFiles $msi
        Confirm-Stage 'MSI upgrade preserves choices and user data, new feature off'
        Invoke-MsiFixture 'enable' @('/i',$v2,$destination,'ADDLOCAL=IntelligentAutoTagger')
        Assert-Install $msi $true $true $true
        Invoke-MsiFixture 'disable' @('/i',$v2,$destination,'REMOVE=IntelligentAutoTagger')
        Assert-Install $msi $true $true $false
        Assert-PrivateFiles $msi
        Confirm-Stage 'MSI opt-in and opt-out'
        foreach ($selected in @('None') + $features) {
            $add = if ($selected -eq 'None') { 'MainFeature' } else { "MainFeature,$selected" }
            $remove = ($features | Where-Object { $_ -ne $selected }) -join ','
            Invoke-MsiFixture "only-$selected" @('/i',$v2,$destination,"ADDLOCAL=$add","REMOVE=$remove")
            Assert-Selection $msi $selected
        }
        Confirm-Stage 'MSI no plugins and each independent selection'
        foreach ($removed in $features) {
            Invoke-MsiFixture "all-before-$removed" @('/i',$v2,$destination,"ADDLOCAL=MainFeature,$($features -join ',')")
            Assert-Selection $msi $features
            Invoke-MsiFixture "without-$removed" @('/i',$v2,$destination,"REMOVE=$removed")
            Assert-Selection $msi ($features -ne $removed)
        }
        Confirm-Stage 'MSI removing each plugin preserves the other five and private files'
    } finally {
        foreach ($product in $two,$one) {
            if (Test-MsiProductRegistered $product) {
                $location = Get-ItemPropertyValue -LiteralPath "HKCU:\$msiKey" -Name InstallDir
                if ($location.TrimEnd('\') -ne $msi) { throw 'Unexpected MSI fixture location.' }
                Invoke-MsiFixture "remove-$product" @('/x',$product)
            }
        }
    }
    Assert-Removed $msi $msiKey
    if (@(Get-MsiRelatedProductCodes "{$upgradeCode}").Count) { throw 'Fixture still registered.' }
    Confirm-Stage 'MSI removal after upgrade'
}

# Numeric versions ensure a real major upgrade even for two local snapshots
# that share the same development version. The payload files are unmodified.
New-Fixture $previous 'before' '1.0.0'
New-Fixture $current 'after' '1.0.1'
if ($Type -ne 'MSI') { Test-NsisFixture }
if ($Type -ne 'NSIS') { Test-MsiFixture }
