#requires -Version 5.1
[CmdletBinding()]
param([switch]$Run)
Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
. "$PSScriptRoot\lib\smoke-common.ps1"
. "$PSScriptRoot\lib\transfer-runtime.ps1"

Invoke-Native node @('scripts/prepare-plugins.mjs', '--configuration', 'Debug')
$service = Build-ServiceExecutable -Configuration Debug
$engine = Build-ServiceExecutable -Configuration Debug -Engine
$supervisor = Build-TransferSupervisor -Configuration Debug
$project = if ($Run) { 'src-winui/SimpleFile.App/SimpleFile.App.csproj' } else { 'src-winui/SimpleFile.sln' }
Invoke-Native dotnet @('build', $project, '-c', 'Debug')
$desktop = Get-DebugDesktopDirectory -SolutionDirectory (Join-Path $root 'src-winui') -ProjectBuild:$Run
if (!(Test-Path -LiteralPath "$desktop\SumaFile.exe" -PathType Leaf)) { throw 'Missing Debug desktop.' }
Copy-TransferRuntime -Destination $desktop -ServiceExe $service -EngineExe $engine -Supervisor $supervisor
if ($Run) { Invoke-Native dotnet @('run', '--no-build', '--project', $project, '-c', 'Debug') }
