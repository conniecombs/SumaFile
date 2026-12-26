#requires -Version 7.2
# Build two read-only test inputs with the current WiX product and its
# disposable identity. The linked fragment prevents installation.
[CmdletBinding()]
param([Parameter(Mandatory)][string] $Stage)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib\wix-msi.ps1')
if (!$IsWindows -or $Stage -notmatch '^[A-Za-z]:\\' -or $Stage.Substring(2).Contains(':')) {
    throw 'Use a local Windows pilot stage.'
}
$dir = [IO.DirectoryInfo]::new($Stage)
if ($Stage -cne $dir.FullName) { throw 'Use the exact stage path.' }
$drive = [IO.DriveInfo]::new($dir.Root.FullName)
if ($drive.DriveType -ne 'Fixed' -or $drive.DriveFormat -ne 'NTFS' -or
    $dir.Name -notmatch '^stage-[0-9a-f]{32}$') {
    throw 'Choose a fresh stage on fixed NTFS storage.'
}
$parents = [Collections.Generic.Stack[IO.DirectoryInfo]]::new()
for ($d = $dir; $d; $d = $d.Parent) { $parents.Push($d) }
foreach ($d in $parents) {
    if (!$d.Exists -or $d.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Invalid pilot stage.' }
}
$wix = Resolve-WixBin
if (!$wix) { throw 'The MSI pilot requires the local WiX 3.14.1 toolset.' }
$out = (New-Item -ItemType Directory -Path (Join-Path $Stage 'msi-source')).FullName
$work = (New-Item -ItemType Directory -Path (Join-Path $dir.Parent.FullName "wix-$($dir.Name)")).FullName
$payload = Join-Path $work 'inert.txt'
Set-Content -LiteralPath $payload -Value 'Local test data only.'

# Preserve feature/component relationships without copying any real application
# or plugin files. WiX assigns product codes independently for the two packages.
$groups = foreach ($group in 'SimpleFileWinUIFiles','SetupPluginFiles','SevenZipPluginFiles',
    'RemotePluginFiles','GitPluginFiles','TextInspectorPluginFiles','FileMixPluginFiles','IntelligentAutoTaggerPluginFiles') {
    @'
    <ComponentGroup Id="{0}" Directory="INSTALLDIR">
      <Component Id="Fixture_{0}" Guid="*">
        <File Id="File_{0}" Name="{0}.txt" Source="$(var.PayloadDir)\inert.txt" KeyPath="yes"/>
      </Component>
    </ComponentGroup>
'@ -f $group
}
$harvest = Join-Path $work 'harvested.wxs'
@"
<Wix xmlns="http://schemas.microsoft.com/wix/2006/wi">
  <Fragment>
    <Condition Message="The SumaFile test database cannot be installed.">0</Condition>
    $($groups -join [Environment]::NewLine)
  </Fragment>
</Wix>
"@ | Set-Content -LiteralPath $harvest
# New-WinUIMsi compiles this second fragment alongside the harvested group.
Set-Content -LiteralPath "$work\setup-plugins.wxs" -Value '<Wix xmlns="http://schemas.microsoft.com/wix/2006/wi"><Fragment/></Wix>'
foreach ($version in '0.8.6','0.8.7') {
    New-WinUIMsi -LifecycleSmoke -WixBin $wix -PayloadDir $work -HarvestedWxs $harvest -IconPath "$PSScriptRoot\..\packaging\winui\icon.ico" `
        -ProductVersion $version -WorkDir "$work\$version" -MsiPath "$out\SumaFile_${version}_x64-winui.msi"
}
