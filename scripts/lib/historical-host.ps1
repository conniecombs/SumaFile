#requires -Version 7.2
# Host side only. Read package metadata without registering, extracting or
# invoking either product. The guest writes exclusively to one case folder.
. "$PSScriptRoot\historical-msi-payload.ps1"

function Assert-HistoricalDirectory([string]$Path) {
    if ($Path -notmatch '^[A-Za-z]:\\[^:]+$' -or [IO.Path]::GetFullPath($Path) -cne $Path -or
        [IO.DriveInfo]::new($Path.Substring(0,3)).DriveType -ne 'Fixed') {
        throw "Expected an absolute local fixed-drive path: $Path"
    }
    # Walk from the drive root so a junction cannot redirect later probes.
    $current = $Path.Substring(0,3)
    foreach ($part in $Path.Substring(3).TrimEnd('\').Split('\')) {
        $current = [IO.Path]::Combine($current, $part)
        $dir = [IO.DirectoryInfo]::new($current)
        if (!$dir.Exists -or $dir.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Missing or linked directory: $current"
        }
    }
}

function Get-HistoricalPowerShellDigest([string]$Directory) {
    Assert-HistoricalDirectory $Directory
    if (!(Test-Path -LiteralPath "$Directory\pwsh.exe" -PathType Leaf)) { throw 'Missing guest PowerShell 7.' }
    [string[]]$entries = foreach ($item in Get-ChildItem -LiteralPath $Directory -Recurse -Force -ErrorAction Stop) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked guest PowerShell input.' }
        if (!$item.PSIsContainer) {
            $name = [IO.Path]::GetRelativePath($Directory, $item.FullName)
            "$name $(Get-HistoricalDigest $item.FullName)"
        }
    }
    # Bind both names and contents, independent of enumeration order and locale.
    [Array]::Sort($entries, [StringComparer]::Ordinal)
    $bytes = [Text.Encoding]::UTF8.GetBytes($entries -join [char]10)
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
}

function Get-HistoricalPackage([string]$Path, [string]$Sha256, [string]$Role) {
    if ($Path -notmatch '^[A-Za-z]:\\[^:]+\.(msi|exe)$' -or [IO.Path]::GetFullPath($Path) -cne $Path) {
        throw "Expected a local MSI or Setup file: $Path"
    }
    Assert-HistoricalDirectory ([IO.Path]::GetDirectoryName($Path))
    Assert-HistoricalDigest $Path $Sha256
    $extension = [IO.Path]::GetExtension($Path).ToLowerInvariant()
    $identity = Get-HistoricalIdentity $Path
    [pscustomobject]@{
        File = $Role + $extension; Version = $identity.Version; ProductCode = $identity.ProductCode; Sha256 = $Sha256.ToLowerInvariant()
    }
}

function New-HistoricalSandboxXml([string]$Run, [string]$Case, [string]$PlanSha256) {
    $inputs = [Security.SecurityElement]::Escape((Join-Path $Run inputs))
    $results = [Security.SecurityElement]::Escape((Join-Path $Run "results\$Case"))
    $entryHash = Get-HistoricalDigest "$Run\inputs\lib\historical-guest.ps1"
    $command = '$ErrorActionPreference = ''Stop''; $entry = ''C:\SumaIn\lib\historical-guest.ps1''; ' +
        'if ((Get-FileHash -LiteralPath $entry).Hash -ne ''' + $entryHash + ''') { throw ''Changed guest script'' }; ' +
        '& $entry -Case ' + $Case + ' -PlanSha256 ' + $PlanSha256
    $encoded = [Security.SecurityElement]::Escape($command)
    @"
<Configuration>
  <Networking>Disable</Networking>
  <ClipboardRedirection>Disable</ClipboardRedirection>
  <PrinterRedirection>Disable</PrinterRedirection>
  <AudioInput>Disable</AudioInput>
  <VideoInput>Disable</VideoInput>
  <vGPU>Disable</vGPU>
  <MappedFolders>
    <MappedFolder><HostFolder>$inputs</HostFolder><SandboxFolder>C:\SumaIn</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$results</HostFolder><SandboxFolder>C:\SumaOut</SandboxFolder><ReadOnly>false</ReadOnly></MappedFolder>
  </MappedFolders>
  <LogonCommand>
    <Command>C:\SumaIn\pwsh\pwsh.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "$encoded"</Command>
  </LogonCommand>
</Configuration>
"@
}

function Assert-HistoricalTextFields($Record, [string[]]$Fields) {
    # PowerShell comparisons coerce the right operand to the left operand's
    # type. A JSON boolean true could otherwise compare equal to 'Passed'.
    if ($Record -isnot [System.Management.Automation.PSCustomObject]) {
        throw 'Expected a JSON object for historical evidence.'
    }
    foreach ($field in $Fields) {
        $property = $Record.PSObject.Properties[$field]
        if (!$property -or $property.Value -isnot [string] -or [string]::IsNullOrWhiteSpace($property.Value)) {
            throw "Expected a nonempty string for evidence field $field."
        }
    }
}

function Read-HistoricalRunPlan([string]$CheckRun, [string]$PlanSha256, [switch]$VerifyInputsOnly) {
    Assert-HistoricalDirectory $CheckRun
    $inputs = Join-Path $CheckRun 'inputs'
    Assert-HistoricalDirectory "$inputs\lib"
    $file = Join-Path $inputs plan.json
    Assert-HistoricalDigest $file $PlanSha256
    $plan = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json -NoEnumerate
    Assert-HistoricalTextFields $plan @('Id','Kind','Source','HostName')
    if ($plan.HostName -ine [Environment]::MachineName) { throw 'Run prepared for a different host.' }
    foreach ($package in $plan.Previous, $plan.Candidate) {
        Assert-HistoricalTextFields $package @('File','Version','Sha256')
        if ($plan.Kind -ceq 'MSI') {
            foreach ($set in @('Image') + @(Get-HistoricalCases 'MSI')) {
                $membership = $package.Payload.$set
                Assert-HistoricalDigestFields $membership @('PathsSha256')
                if ($membership.FileCount -isnot [long] -or $membership.FileCount -le 0) {
                    throw "Invalid MSI file count for $set."
                }
            }
        }
    }
    Assert-HistoricalInputs $inputs $plan
    Assert-HistoricalDigestFields $plan @('PowerShellSha256')
    if ((Get-HistoricalPowerShellDigest "$inputs\pwsh") -cne $plan.PowerShellSha256) {
        throw 'Changed guest PowerShell runtime.'
    }
    if ([IO.Path]::GetFileName($CheckRun) -cne "run-$($plan.Id)") { throw 'Run directory mismatch.' }
    # Bind both preflight and result checks to the current guest helpers.
    foreach ($name in Get-HistoricalHelpers $plan.Kind) {
        Assert-HistoricalDigest "$PSScriptRoot\$name" $plan.Helpers.$name
    }
    foreach ($case in Get-HistoricalCases $plan.Kind) {
        $folder = "$CheckRun\results\$case"
        Assert-HistoricalDirectory $folder
        if ($VerifyInputsOnly -and (Get-ChildItem -LiteralPath $folder -Force)) {
            throw "Expected empty output at $folder. Prepare a fresh run."
        }
        $config = Join-Path $CheckRun "$case.wsb"
        $null = Get-HistoricalDigest $config
        $expected = New-HistoricalSandboxXml $CheckRun $case $PlanSha256.ToLowerInvariant()
        if ((Get-Content -LiteralPath $config -Raw).TrimEnd() -cne $expected) {
            throw "Changed Sandbox configuration for $case."
        }
    }
    return $plan
}

function Assert-HistoricalDigestFields($Record, [string[]]$Fields) {
    Assert-HistoricalTextFields $Record $Fields
    foreach ($field in $Fields) {
        if ($Record.$field -notmatch '^[0-9a-f]{64}\z') { throw "Invalid digest for $field." }
    }
}

function Assert-HistoricalInstallationEvidence($Detail, [string]$Kind) {
    # Guest paths are evidence only. Never open them on the host.
    Assert-HistoricalTextFields $Detail @('InstallDir')
    $path = $Detail.InstallDir
    $custom = if ($Kind -eq 'MSI') { 'Historical MSI' } else { 'Historical SumaFile' }
    if ($Detail.Location -eq 'Default') {
        if ($path -notmatch '^[a-z]:\\[^:]+\\Programs\\SumaFile-WinUI\z' -or [IO.Path]::GetFullPath($path) -cne $path) {
            throw 'Incorrect default installation path.'
        }
    } elseif ($path -ine "C:\SumaTest\work\$custom") {
        throw 'Incorrect custom installation path.'
    }

    # Both guests snapshot New-UserPluginSeed. Only the MSI guest also seeds a log.
    $plugin = 'plugins\com.example.smoke-user'
    $data = 'plugins-data\com.example.smoke-user'
    $files = @('plugin-approvals.json', "$plugin\plugin.json", "$plugin\payload.txt", "$data\data.txt")
    if ($Kind -eq 'MSI') { $files += 'plugins.log' }
    $state = $Detail.PreservedPluginState
    Assert-HistoricalDigestFields $state $files
    $directories = @($plugin, 'plugins-data', $data)
    Assert-HistoricalTextFields $state $directories
    foreach ($directory in $directories) {
        if ($state.$directory -cne '<dir>') { throw "Missing preserved directory $directory." }
    }
}

function Assert-HistoricalSetupEvidence($Detail, [string]$Route) {
    Assert-HistoricalTextFields $Detail @('Route','RegistryKey')
    if ($Detail.Route -cne $Route) { throw 'Incorrect Setup route.' }
    if ($Detail.RegistryKey -ine 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\SumaFile-WinUI') {
        throw 'Incorrect Setup owner.'
    }
    Assert-HistoricalDigestFields $Detail @('SettingsSha256')
    $files = @('SumaFile.exe','simplefile-service.exe','uninstall.exe')
    Assert-HistoricalDigestFields $Detail.Before $files
    Assert-HistoricalDigestFields $Detail.After $files
    if ($Detail.Before.'SumaFile.exe' -ieq $Detail.After.'SumaFile.exe') {
        throw 'Setup reported unchanged application bytes.'
    }
}

function Assert-HistoricalMsiReceipts($Receipts, $Plan, [string]$Location) {
    foreach ($step in 'Install','Repair','Upgrade','DowngradeRefused') {
        $record = if ($step -in 'Install','Repair') { $Plan.Previous } else { $Plan.Candidate }
        $receipt = $Receipts.$step
        Assert-HistoricalDigestFields $receipt @('PathsSha256','ContentSha256','DesktopSha256')
        Assert-HistoricalMsiMembership $receipt $record.Payload.$Location $step
    }
    foreach ($hash in 'ContentSha256','DesktopSha256') {
        if ($Receipts.Install.$hash -ine $Receipts.Repair.$hash -or
            $Receipts.Upgrade.$hash -ine $Receipts.DowngradeRefused.$hash -or
            $Receipts.Install.$hash -ieq $Receipts.Upgrade.$hash) {
            throw "Inconsistent MSI repair or upgrade payload for $hash."
        }
    }
}

function Read-HistoricalResult([string]$Folder, $Plan, [string]$Case, [string]$PlanSha256) {
    Assert-HistoricalDirectory $Folder
    $expected = @(Get-HistoricalEvidence $Plan.Kind $Case)
    $proof = Join-Path $Folder 'result.json'
    if (!(Test-Path -LiteralPath $proof)) { throw "Missing sandbox result for $Case." }
    $null = Get-HistoricalDigest $proof
    $result = Get-Content -LiteralPath $proof -Raw | ConvertFrom-Json -NoEnumerate
    Assert-HistoricalTextFields $result @('Status','RunId','Case','PlanSha256','Guest')
    if ($result.Status -cne 'Passed' -or $result.RunId -cne $Plan.Id -or
        $result.Case -cne $Case -or $result.PlanSha256 -ne $PlanSha256 -or
        $result.Guest -eq $Plan.HostName) {
        throw "Failed or mismatched sandbox result for $Case."
    }
    Assert-HistoricalTextFields $result.Evidence $expected
    foreach ($name in $expected) {
        Assert-HistoricalDigest (Join-Path $Folder $name) $result.Evidence.$name
    }
    $detail = Get-Content -LiteralPath (Join-Path $Folder $expected[0]) -Raw | ConvertFrom-Json -NoEnumerate
    Assert-HistoricalTextFields $detail @('Status','Location','FromVersion','ToVersion','PreviousSha256','CandidateSha256')
    $location, $route = $Case.Split('-')
    if ($detail.Status -cne 'Passed' -or $detail.Location -cne $location -or
        $detail.FromVersion -cne $Plan.Previous.Version -or $detail.ToVersion -cne $Plan.Candidate.Version -or
        $detail.PreviousSha256 -ne $Plan.Previous.Sha256 -or $detail.CandidateSha256 -ne $Plan.Candidate.Sha256 -or
        $detail.CleanupVerified -isnot [bool] -or !$detail.CleanupVerified -or
        $detail.Uninstalled -isnot [bool] -or !$detail.Uninstalled) {
        throw "Incomplete upgrade or cleanup evidence for $Case."
    }
    Assert-HistoricalInstallationEvidence $detail $Plan.Kind
    if ($Plan.Kind -ceq 'MSI') {
        Assert-HistoricalTextFields $detail @('UpgradeCode','PreviousProductCode','CandidateProductCode')
        if ($detail.UpgradeCode -ne $script:HistoricalUpgradeCode -or
            $detail.PreviousProductCode -ne $Plan.Previous.ProductCode -or
            $detail.CandidateProductCode -ne $Plan.Candidate.ProductCode -or
            $detail.SelectedFeatures -isnot [array] -or
            @($detail.SelectedFeatures | Where-Object { $_ -isnot [string] }).Count -or
            (Compare-Object @(Get-LifecycleFeatures $location) @($detail.SelectedFeatures) -CaseSensitive)) {
            throw "Incorrect MSI products or features for $Case."
        }
        Assert-HistoricalMsiReceipts $detail.Payload $Plan $location
    } else {
        Assert-HistoricalSetupEvidence $detail $route
    }
    [pscustomobject]@{
        Source = $Plan.Source; Kind = $Plan.Kind; From = $detail.FromVersion; To = $detail.ToVersion
        Case = $Case; Result = 'Passed'; Directory = $Folder
    }
}
