#requires -Version 5.1
# The desktop and supervisor embed this inventory. Keep its order stable
# because each file name participates in the generation digest.
function Get-TransferRuntimeFiles {
    $path = Join-Path $PSScriptRoot '..\..\src-winui\SimpleFile.Core\BackgroundRuntime.files'
    $names = @(Get-Content -LiteralPath $path -Encoding UTF8 -ErrorAction Stop)
    $seen = @{}
    foreach ($name in $names) {
        if ($name -cnotmatch '^[A-Za-z0-9][A-Za-z0-9._-]*\.(exe|dll|json|xbf|pri)$' -or $seen.ContainsKey($name)) {
            throw "Invalid or repeated transfer runtime file: $name"
        }
        $seen[$name] = $true
    }
    if (!$names.Count) { throw 'Missing transfer runtime inventory.' }
    $names
}

# A solution build maps the app to x64. A project build (dotnet run)
# has no platform segment. Both directories may exist after a rebuild.
function Get-DebugDesktopDirectory {
    param([Parameter(Mandatory)][string]$SolutionDirectory, [switch]$ProjectBuild)
    $bin = Join-Path $SolutionDirectory 'SimpleFile.App\bin'
    if (!$ProjectBuild) { $bin = Join-Path $bin 'x64' }
    return Join-Path $bin 'Debug\net10.0-windows10.0.19041.0\win-x64'
}

# Invoke-Native and $root are supplied by the calling build. Build each
# binary separately so Cargo feature unification never enables the adapter.
function Build-ServiceExecutable {
    param([switch]$Engine, [ValidateSet('Debug','Release')][string]$Configuration = 'Release')
    $binary = if ($Engine) { 'sumafile-engine' } else { 'simplefile-service' }
    $options = @('build', '-p', 'simplefile-service', '--bin', $binary, '--locked', '--message-format=json-render-diagnostics')
    if ($Configuration -eq 'Release') { $options += '--release' }
    if ($Engine) { $options += @('--features', 'engine') }
    $artifacts = @(Invoke-Native cargo $options | ForEach-Object {
        if ($_ -like "*$binary.exe*") {
            $message = $_ | ConvertFrom-Json
            if ($message.reason -eq 'compiler-artifact' -and $message.target.name -eq $binary -and $message.executable) {
                $features = @($message.features | Sort-Object) -join ','
                $expected = if ($Engine) { 'durable-transfers,engine' } else { '' }
                if ($features -cne $expected) { throw "Unexpected features for $binary ($features)." }
                $message.executable
            }
        }
    })
    if ($artifacts.Count -ne 1 -or !(Test-Path -LiteralPath $artifacts[0] -PathType Leaf)) {
        throw "Cargo did not report one $binary.exe."
    }
    return (Resolve-Path -LiteralPath $artifacts[0]).Path
}

function Build-TransferSupervisor {
    param([ValidateSet('Debug','Release')][string]$Configuration = 'Release')
    $project = Join-Path $root 'src-winui\SumaFile.Supervisor\SumaFile.Supervisor.csproj'
    $bin = Join-Path (Split-Path -Parent $project) "bin\$Configuration\net10.0-windows"
    if ($Configuration -eq 'Release') {
        Invoke-Native dotnet @('publish', $project, '--nologo', '-c', 'Release', '-r', 'win-x64',
            '--self-contained', 'true') | Out-Host
        $bin = Join-Path $bin 'win-x64\publish'
    } else {
        Invoke-Native dotnet @('build', $project, '--nologo', '-c', 'Debug') | Out-Host
    }
    return $bin
}

function Copy-TransferRuntime {
    param([string]$Destination, [string]$ServiceExe, [string]$EngineExe, [string]$Supervisor)
    # The desktop already supplies the matching .NET runtime, Core and IPC.
    # Copy the supervisor apphost and its own manifests only.
    foreach ($suffix in 'exe','dll','runtimeconfig.json','deps.json') {
        Copy-Item -LiteralPath "$Supervisor\SumaFile.Supervisor.$suffix" -Destination $Destination -Force
    }
    Copy-Item -LiteralPath $ServiceExe -Destination (Join-Path $Destination 'simplefile-service.exe') -Force
    Copy-Item -LiteralPath $EngineExe -Destination (Join-Path $Destination 'sumafile-engine.exe') -Force
}
