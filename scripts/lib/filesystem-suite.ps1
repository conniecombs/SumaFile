# Says what happened, in the log and in the run summary.
function Write-Outcome([string]$Text) {
    Write-Host $Text
    if ($env:GITHUB_STEP_SUMMARY) { Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value "$Text`n" }
}

function Invoke-TestSuite {
    param(
        [Parameter(Mandatory)][ValidateSet('fat32','exfat','ntfs','refs')][string] $FileSystem,
        [Parameter(Mandatory)][string] $TestRoot
    )
    $root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
    $originalRoot = $env:SUMAFILE_TEST_ROOT
    $originalFormat = $env:SUMAFILE_TEST_FILESYSTEM
    $originalEfs = $env:SUMAFILE_EFS
    $originalSweeps = $env:SUMAFILE_CRASH_SWEEPS
    try {
        $env:SUMAFILE_TEST_ROOT = $TestRoot
        $env:SUMAFILE_TEST_FILESYSTEM = $FileSystem
        # An encrypted file goes there encrypted, or fails alone: the EFS tests run, and fail where EFS cannot.
        $env:SUMAFILE_EFS = 'required'
        $sweeps = 0
        if (-not [int]::TryParse($env:SUMAFILE_CRASH_SWEEPS, [ref]$sweeps) -or $sweeps -lt 1) {
            $sweeps = 1
        }
        $env:SUMAFILE_CRASH_SWEEPS = "$sweeps"
        Write-Outcome "Recovery, crash and metadata suite on $FileSystem with $sweeps crash sweep(s) per scenario."
        Push-Location -LiteralPath $root
        try {
            $filters = @('journal', 'crash', 'interrupted::', 'open_list::', 'on_the_test_drive::')
            if ($FileSystem -in 'fat32','exfat') { $filters += 'drive_without_streams_or_eas' }
            & cargo test --locked --all-features --no-fail-fast -- @filters
            $code = $LASTEXITCODE
        } finally {
            Pop-Location
        }
        if ($code -eq 0) {
            Write-Outcome "The recovery, crash and metadata tests pass on $FileSystem."
        } else {
            throw "The recovery, crash and metadata tests fail on $FileSystem (exit code $code). The step's log names the tests."
        }
    } finally {
        $env:SUMAFILE_CRASH_SWEEPS = $originalSweeps
        $env:SUMAFILE_TEST_ROOT = $originalRoot
        $env:SUMAFILE_TEST_FILESYSTEM = $originalFormat
        if ($null -eq $originalEfs) { Remove-Item Env:SUMAFILE_EFS -ErrorAction SilentlyContinue }
        else { $env:SUMAFILE_EFS = $originalEfs }
    }
}
