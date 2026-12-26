#Requires -Version 7
# Supervised, opt-in test. Only the helper manages the two new VHDX files.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('\A(?-i:[A-Z])\z')][string] $Letter,
    [Parameter(Mandatory)][string] $Stage,
    [Parameter(Mandatory)][string] $TestAssembly,
    [Parameter(Mandatory)][string] $WorkRoot
)
$ErrorActionPreference = 'Stop'
& "$PSScriptRoot\lib\assert-pilot-token.ps1"
. "$PSScriptRoot\lib\test-vhd.ps1"
. "$PSScriptRoot\lib\test-disk-guard.ps1"
Assert-FreeTestLetter
$stagePath = (Get-Item -LiteralPath $Stage).FullName
$service = (Get-Item -LiteralPath "$stagePath\simplefile-service.exe").FullName
$assembly = (Get-Item -LiteralPath $TestAssembly).FullName
$work = (Get-Item -LiteralPath $WorkRoot).FullName
$leaf = 'run-' + [guid]::NewGuid().ToString('N')
$run = Join-Path $work $leaf
$disk = [IO.DriveInfo]::new($work)
if ($disk.DriveType -ne 'Fixed' -or $disk.DriveFormat -ne 'NTFS' -or
    $run -cnotmatch '\A[A-Z]:\\[a-zA-Z0-9_ .\\-]+\z' -or $run.Length -gt 150) {
    throw 'Choose a short, local NTFS work directory.'
}
$test = 'SimpleFile.Tests.LocalCopyPilotTests.FixedNtfsPilotRemount'
$cases = & dotnet vstest $assembly --ListTests
if ($LASTEXITCODE -or @($cases | Where-Object { $_.Trim() -ceq $test }).Count -ne 1) {
    throw 'Build SumaFile.PilotTests with -p:SumaFileFixedRemount=true.'
}
if (![SumaFile.TestDiskGuard]::CreateDirectoryW($run, [IntPtr]::Zero)) { throw 'Cannot create a fresh run.' }
Write-Host "Fixed NTFS test evidence in $run"
$settings = @{
    SUMAFILE_ENGINE_TEST_ROOT = $stagePath
    SUMAFILE_COPY_TEST_SERVICE = $service
    SUMAFILE_TEST_FIXED_RUN = $run
    SUMAFILE_PILOT_MOVE_DRIVE = $Letter
    SUMAFILE_PILOT_MAINTENANCE_DRIVES = $null
    SUMAFILE_SMB_SHARE = $null
}
$previous = @{}
$locks = @()
$helper = "$PSScriptRoot\lib\fixed-remount-disks.ps1"
$child = $null
try {
    foreach ($file in $helper, "$PSScriptRoot\lib\test-vhd.ps1", "$PSScriptRoot\lib\test-disk-guard.ps1") {
        $locks += [IO.File]::OpenRead($file)
    }
    foreach ($key in $settings.Keys) {
        $previous[$key] = [Environment]::GetEnvironmentVariable($key)
        Set-Item -LiteralPath "Env:$key" -Value $settings[$key]
    }
    $child = Start-Process -FilePath "$PSHOME\pwsh.exe" -WindowStyle Hidden -Verb RunAs -PassThru `
        -WorkingDirectory $PSHOME -ArgumentList @('-NoProfile','-NonInteractive','-File',"`"$helper`"",
            '-Run',"`"$run`"",'-Letter',$Letter,'-Controller',"$PID")
    $deadline = [DateTime]::UtcNow.AddMinutes(2)
    while (![IO.File]::Exists("$run\ready")) {
        if ($child.HasExited -or [DateTime]::UtcNow -gt $deadline) { throw 'The test image is unavailable.' }
        Start-Sleep -Milliseconds 200
    }
    $current = @(Get-Volume -DriveLetter $Letter)
    if ($current.Count -ne 1 -or $current[0].UniqueId -ne [IO.File]::ReadAllText("$run\ready") -or
        $current[0].FileSystem -ne 'NTFS' -or $current[0].DriveType -ne 'Fixed') {
        throw 'The controller did not observe the expected fixed NTFS image.'
    }
    & dotnet vstest $assembly "--TestCaseFilter:FullyQualifiedName=$test" "--ResultsDirectory:$run" `
        '--Logger:trx;LogFileName=remount.trx'
    if ($LASTEXITCODE) { throw 'Pilot remount test failed.' }
    [xml]$report = Get-Content -LiteralPath "$run\remount.trx" -Raw
    $results = @($report.TestRun.Results.UnitTestResult)
    if ($results.Count -ne 1 -or $results[0].testName -cne $test -or $results[0].outcome -cne 'Passed') {
        throw 'Expected one passing remount case.'
    }
} finally {
    foreach ($key in $previous.Keys) { Set-Item -LiteralPath "Env:$key" -Value $previous[$key] }
    try {
        if ($child) {
            [IO.File]::WriteAllText("$run\finished.tmp", $leaf)
            [IO.File]::Move("$run\finished.tmp", "$run\finished")
            if (!$child.WaitForExit(90000)) { throw "Image cleanup timed out. Inspect $run." }
            if ([IO.File]::Exists("$run\failed")) { throw [IO.File]::ReadAllText("$run\failed") }
            if (![IO.File]::Exists("$run\detached") -or [Environment]::GetLogicalDrives() -contains ($Letter + ':\')) {
                throw "Image removal is unconfirmed. Inspect $run."
            }
        }
    } finally {
        foreach ($lock in $locks) { $lock.Dispose() }
    }
}
Write-Host "SUMAFILE_FIXED_REMOUNT_VERIFIED $run"
