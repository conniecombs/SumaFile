#requires -Version 7.2
# Called by verify-winui-packages.ps1 after it has identified the extracted
# executable and its private profile. No keyboard or mouse injection.
function Test-SumaFileCommands([Diagnostics.Process]$Application, [string]$Project, [switch]$MissingService) {
    Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
    $element = [System.Windows.Automation.AutomationElement]
    $scope = [System.Windows.Automation.TreeScope]::Descendants
    $window = $element::FromHandle($Application.MainWindowHandle)
    if ($window.Current.ProcessId -ne $Application.Id) { throw 'Unexpected portable app window.' }

    function Find-ReleaseControl([string]$Name, [string]$Id = '') {
        $property = if ($Id) { $element::AutomationIdProperty } else { $element::NameProperty }
        $value = if ($Id) { $Id } else { $Name }
        $match = [System.Windows.Automation.PropertyCondition]::new($property, $value)
        $timer = [Diagnostics.Stopwatch]::StartNew()
        do {
            try {
                $control = $window.FindFirst($scope, $match)
                if ($null -ne $control -and $control.Current.ProcessId -eq $Application.Id -and
                    $control.Current.IsEnabled -and !$control.Current.IsOffscreen -and
                    (!$Name -or $control.Current.Name -ceq $Name)) { return $control }
            } catch [System.Windows.Automation.ElementNotAvailableException] {
                # The Home view and dialog template are replaced during navigation.
            }
            Start-Sleep -Milliseconds 80
        } while (!$Application.HasExited -and $timer.Elapsed.TotalSeconds -lt 10)
        throw "The portable app did not expose an enabled '$Name' control ($Id)."
    }

    function Invoke-ReleaseButton([string]$Name, [string]$Id = '') {
        $button = Find-ReleaseControl $Name $Id
        $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    }

    if ($MissingService) {
        $title = Find-ReleaseControl '' 'StartupFailureTitle'
        $advice = Find-ReleaseControl '' 'StartupFailureAdvice'
        $close = Find-ReleaseControl '' 'CloseStartupButton'
        if (!$title.Current.Name -or $advice.Current.Name -notmatch 'ZIP' -or
            $advice.Current.Name -notmatch 'MSI' -or !$close.Current.IsKeyboardFocusable) {
            throw 'Expected repair instructions and a keyboard-accessible way to close the window.'
        }
        $match = [System.Windows.Automation.PropertyCondition]::new($element::AutomationIdProperty, 'OmnibarBox')
        $address = $window.FindFirst($scope, $match)
        if ($address -and !$address.Current.IsOffscreen) { throw 'Workspace input available after failed startup.' }
        $expander = Find-ReleaseControl '' 'TechnicalDetails'
        $expander.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
        $details = (Find-ReleaseControl '' 'StartupFailureDetails').Current.Name
        if ($details -notmatch 'FileNotFoundException' -or $details -match '[\\/]|SIMPLEFILE_') {
            throw 'Expected a missing-file diagnostic without local paths or environment overrides.'
        }
        Invoke-ReleaseButton '' 'CloseStartupButton'
        return
    }

    function Set-ReleaseField([string]$Id, [string]$Text) {
        $box = Find-ReleaseControl '' $Id
        $pattern = $box.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
        $pattern.SetValue($Text)
        if ($pattern.Current.Value -cne $Text) { throw "Could not set '$Id'." }
    }

    function Wait-ReleaseDialogClosed([string]$Field) {
        $match = [System.Windows.Automation.PropertyCondition]::new($element::AutomationIdProperty, $Field)
        $timer = [Diagnostics.Stopwatch]::StartNew()
        do {
            if ($Application.HasExited) { throw "The portable app exited while waiting for '$Field' to close." }
            try {
                if ($null -eq $window.FindFirst($scope, $match)) { return }
            } catch [System.Windows.Automation.ElementNotAvailableException] {
                # The closing animation can remove a child during the search.
            }
            Start-Sleep -Milliseconds 80
        } while ($timer.Elapsed.TotalSeconds -lt 10)
        throw "The portable dialog containing '$Field' did not close."
    }

    function Get-ReleaseWindow([string]$Title) {
        $process = [System.Windows.Automation.PropertyCondition]::new($element::ProcessIdProperty, $Application.Id)
        $timer = [Diagnostics.Stopwatch]::StartNew()
        do {
            $result = $element::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children, $process) |
                Where-Object { $_.Current.Name -ceq $Title } | Select-Object -First 1
            if ($result) { return $result }
            Start-Sleep -Milliseconds 80
        } while (!$Application.HasExited -and $timer.Elapsed.TotalSeconds -lt 10)
        throw "The portable '$Title' window did not open."
    }

    Invoke-ReleaseButton 'Open Home dashboard'
    $main = $window
    Invoke-ReleaseButton 'SumaFile Help and task guide' 'HelpButton'
    $window = Get-ReleaseWindow 'SumaFile Help'
    try {
        Set-ReleaseField 'Search' 'numbered SHA-256'
        [void](Find-ReleaseControl 'Send a file in parts' 'TitleText')
        [void](Find-ReleaseControl 'Split or join files' 'OpenAction')
        Write-Host 'Portable offline help found the split and join task with its command.'
        Set-ReleaseField 'Search' 'saved filter library'
        [void](Find-ReleaseControl 'Filter a folder' 'TitleText')
        Invoke-ReleaseButton 'Filter this folder' 'OpenAction'
        Invoke-ReleaseButton 'Close' 'Done'
    } finally { $window = $main }
    # Work in the extracted copy's disposable profile. Reopening must recover
    # both the active mask and its persisted name without retyping anything.
    $mask = '*.txt;*.md;!draft*;size:>=1KiB'
    $filterName = 'Portable review'
    Invoke-ReleaseButton 'Folder filters' 'FolderFiltersButton'
    Set-ReleaseField 'Expression' $mask
    Set-ReleaseField 'FilterName' $filterName
    Invoke-ReleaseButton 'Add' 'Put'
    Invoke-ReleaseButton 'Save and apply' 'PrimaryButton'
    Wait-ReleaseDialogClosed 'Expression'
    # The editor leaves the automation tree before the close transition
    # completes. Wait for the applied value in the main window.
    $inputBox = Find-ReleaseControl '' 'OmnibarBox'
    $editor = $inputBox.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    $applyTimer = [Diagnostics.Stopwatch]::StartNew()
    while ($editor.Current.Value -cne $mask) {
        if ($Application.HasExited -or $applyTimer.Elapsed.TotalSeconds -ge 10) {
            throw 'The saved filter never reached the current pane.'
        }
        Start-Sleep -Milliseconds 80
    }
    Invoke-ReleaseButton 'Folder filters' 'FolderFiltersButton'
    [void](Find-ReleaseControl 'Remove' 'Remove')
    foreach ($field in @{Expression=$mask; FilterName=$filterName}.GetEnumerator()) {
        $control = Find-ReleaseControl '' $field.Key
        $value = $control.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value
        if ($value -cne $field.Value) { throw "The saved filter did not restore '$($field.Key)'." }
    }
    Invoke-ReleaseButton 'Remove' 'Remove'
    Invoke-ReleaseButton 'Save and apply' 'PrimaryButton'
    Wait-ReleaseDialogClosed 'Expression'
    Write-Host 'Portable Help opened folder filters. Saved, reopened, compared and removed a named filter.'
    Invoke-ReleaseButton 'Open Home dashboard'
    Invoke-ReleaseButton 'Search everywhere' 'Find'
    [void](Find-ReleaseControl 'Filename' 'Query')
    Invoke-ReleaseButton 'Close' 'CloseButton'
    Write-Host 'Portable Home and Search everywhere opened through Windows UI Automation.'

    $fixture = Join-Path $Project ('commands-' + [guid]::NewGuid().ToString('N'))
    Invoke-ReleaseButton 'Open Home dashboard'
    Invoke-ReleaseButton 'Find files'
    Set-ReleaseField 'Pattern' '*.txt; *.log'
    Set-ReleaseField 'ContainsText' 'Studio portrait'
    Invoke-ReleaseButton 'Cancel' 'CloseButton'
    Write-Host 'Portable Find files accepted name and content criteria.'

    $parts = [IO.Directory]::CreateDirectory("$fixture\File parts").FullName
    $source = Join-Path $parts 'Café.dat'
    $bytes = [byte[]]::new(2MB + 73)
    [Random]::new(1703).NextBytes($bytes)
    [IO.File]::WriteAllBytes($source, $bytes)
    $digest = Get-PackageDigest $source
    Invoke-ReleaseButton 'Open Home dashboard'
    Invoke-ReleaseButton 'Split or join files'
    $window = Get-ReleaseWindow 'Split or join files'
    try {
        Set-ReleaseField 'Folder' $parts
        Set-ReleaseField 'SourcePath' $source
        Set-ReleaseField 'PartSize' '1'
        Set-ReleaseField 'OutputName' 'Portable parts'
        [void](Find-ReleaseControl 'Split' 'Run')
        # Recheck all paths after the preview has settled, before any writing.
        foreach ($field in @{'Folder'=$parts; 'SourcePath'=$source; 'OutputName'='Portable parts'}.GetEnumerator()) {
            $box = Find-ReleaseControl '' $field.Key
            $value = $box.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value
            if ($value -cne $field.Value) { throw "Unexpected preview path in $($field.Key)." }
        }
        Invoke-ReleaseButton 'Split' 'Run'
        [void](Find-ReleaseControl 'Open folder' 'Reveal')
        $staged = "$parts\Portable parts\Café.dat"
        $manifest = Get-Content -Raw -LiteralPath "$staged.sfparts.json" | ConvertFrom-Json
        if ($manifest.sha256 -cne $digest -or $manifest.parts.Count -ne 3 -or $manifest.length -ne $bytes.Length -or
            (Get-PackageDigest $source) -cne $digest) { throw 'Incorrect combined digest, original or part count.' }
        for ($number = 1; $number -le 3; $number++) {
            $path = '{0}.{1:D3}' -f $staged, $number
            $offset = ($number - 1) * 1MB
            $slice = [byte[]]::new([Math]::Min(1MB, $bytes.Length - $offset))
            [Buffer]::BlockCopy($bytes, $offset, $slice, 0, $slice.Length)
            $expectedPart = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($slice)).ToLowerInvariant()
            if ($expectedPart -cne $manifest.parts[$number - 1] -or (Get-PackageDigest $path) -cne $expectedPart) {
                throw "Portable part $number differs from the source."
            }
        }
        Invoke-ReleaseButton 'Close' 'Dismiss'
        Write-Host 'Portable split preserved the original. Three part hashes matched their source ranges and manifest.'
    } finally { $window = $main }

    $left = [IO.Directory]::CreateDirectory("$fixture\Local photos").FullName
    $right = [IO.Directory]::CreateDirectory("$fixture\Backup").FullName
    [IO.File]::WriteAllText("$left\studio.txt", 'Studio portrait')
    [IO.File]::WriteAllText("$right\café.txt", 'Café at night')
    $fromLeft = Get-PackageDigest "$left\studio.txt"
    $fromRight = Get-PackageDigest "$right\café.txt"

    Invoke-ReleaseButton 'Open Home dashboard'
    Invoke-ReleaseButton 'Sync folders'
    [void](Find-ReleaseControl 'Saved pairs' 'Pairs')
    Set-ReleaseField 'PairName' 'Portable two-way check'
    Set-ReleaseField 'Left' $left
    Set-ReleaseField 'Right' $right
    Invoke-ReleaseButton 'Preview' 'PrimaryButton'
    # The dialog exposes the full absolute paths even in a compact window.
    # Verify both again in the actual reviewed plan before starting a copy.
    [void](Find-ReleaseControl "Left folder, $left" 'LeftSide')
    [void](Find-ReleaseControl "Right folder, $right" 'RightSide')
    Invoke-ReleaseButton 'Run sync' 'PrimaryButton'
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $journal = "$Project\.sumafile-local\profile\operations.jsonl"
    function Test-CompletedSync {
        if (!(Test-Path -LiteralPath $journal)) { return $false }
        foreach ($line in (Select-String -LiteralPath $journal -SimpleMatch 'Portable two-way check')) {
            try { $entry = $line.Line | ConvertFrom-Json -ErrorAction Stop }
            catch { continue }
            if ($entry.operation_type -eq 'Sync Portable two-way check' -and $entry.state -eq 'completed') {
                return $true
            }
        }
        return $false
    }
    while (!(Test-Path -LiteralPath "$left\café.txt") -or !(Test-Path -LiteralPath "$right\studio.txt") -or
        !(Test-CompletedSync)) {
        if ($Application.HasExited -or $timer.Elapsed.TotalSeconds -gt 20) {
            throw 'The portable two-way sync did not finish.'
        }
        Start-Sleep -Milliseconds 100
    }
    foreach ($side in @($left, $right)) {
        if ((Get-PackageDigest "$side\studio.txt") -cne $fromLeft -or
            (Get-PackageDigest "$side\café.txt") -cne $fromRight) {
            throw 'A file in the portable sync differs from the original.'
        }
    }
    Write-Host 'Portable two-way sync copied both files and logged the run. All four hashes matched.'
}
