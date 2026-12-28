#requires -Version 5.1
# Operate only on windows of the precise disposable test process.
param([Parameter(Mandatory)][int]$OwnerId, [switch]$Open, [switch]$Restored, [switch]$Safe, [switch]$Conflict,
    [switch]$ExplorerReady, [switch]$Reconnected, [switch]$Frozen, [switch]$ResumeFrozen, [switch]$SavedMove,
    [switch]$HistoryPages)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$process = Get-Process -Id $OwnerId
if ($process.Path -ine "$PSScriptRoot\SumaFile.exe" -or
    $PSScriptRoot -ine "$env:SUMAFILE_BACKGROUND_TEST_ROOT\app") { throw 'Unexpected test window.' }
$element = [System.Windows.Automation.AutomationElement]
$scope = [System.Windows.Automation.TreeScope]::Descendants
function Find-BackgroundControl([string]$Id) {
    $match = [System.Windows.Automation.PropertyCondition]::new($element::AutomationIdProperty, $Id)
    return $window.FindFirst($scope, $match)
}
function Invoke-WindowButton([string]$Caption) {
    $match = [System.Windows.Automation.PropertyCondition]::new($element::NameProperty, $Caption)
    do {
        $button = $window.FindFirst($scope, $match)
        if ($button -and $button.Current.IsEnabled -and $button.Current.ProcessId -eq $OwnerId) {
            $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
            return
        }
        Start-Sleep -Milliseconds 100
    } while (!$process.HasExited -and $watch.Elapsed.TotalSeconds -lt 25)
    throw "The window did not offer $Caption."
}
function Invoke-SavedMove {
    $import = Find-BackgroundControl 'BackgroundImport'
    if (!$import -or !$import.Current.IsEnabled -or $import.Current.ProcessId -ne $OwnerId) {
        throw 'Saved transfers is unavailable in the staged monitor.'
    }
    $import.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $item = [System.Windows.Automation.PropertyCondition]::new($element::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::ListItem)
    do {
        $list = Find-BackgroundControl 'BackgroundSavedJobs'
        if ($list -and $list.Current.ProcessId -eq $OwnerId) {
            $rows = $list.FindAll($scope, $item)
            if ($rows.Count -gt 1) { throw 'Unexpected extra saved jobs in the test profile.' }
            if ($rows.Count -eq 1 -and $rows[0].Current.IsEnabled) {
                $rows[0].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
                Invoke-WindowButton 'Review'
                Invoke-WindowButton 'Start move'
                return
            }
        }
        Start-Sleep -Milliseconds 100
    } while (!$process.HasExited -and $watch.Elapsed.TotalSeconds -lt 25)
    throw 'The unaccepted move was missing from the saved transfer list.'
}
function Wait-HistoryPage([string]$Caption, [string]$Enabled) {
    do {
        $page = Find-BackgroundControl 'BackgroundPage'
        $button = Find-BackgroundControl $Enabled
        if ($page -and $page.Current.Name -like $Caption -and $button -and
            $button.Current.ProcessId -eq $OwnerId -and $button.Current.IsEnabled) { return }
        Start-Sleep -Milliseconds 100
    } while (!$process.HasExited -and $watch.Elapsed.TotalSeconds -lt 25)
    throw "The monitor did not reach $Caption."
}
$watch = [Diagnostics.Stopwatch]::StartNew()
if ($ExplorerReady -or $Reconnected) {
    $owner = [System.Windows.Automation.PropertyCondition]::new($element::ProcessIdProperty, $OwnerId)
    $message = ''
    do {
        if ($process.HasExited) { throw 'The desktop exited during Explorer recovery.' }
        foreach ($window in $element::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children, $owner)) {
            $field = Find-BackgroundControl 'StatusBar.Message'
            if (!$field -or $field.Current.ProcessId -ne $OwnerId) { continue }
            $message = $field.Current.Name
            if ($ExplorerReady -and $message -match '^(Select up to |Reconnected to the copy engine)') { return }
            if ($Reconnected -and $message -like 'Both folders reconnected.*') { return }
        }
        Start-Sleep -Milliseconds 100
    } while ($watch.Elapsed.TotalSeconds -lt 20)
    throw "The staged Explorer did not reach the expected state. Last message was '$message'."
}
do {
    $process.Refresh()
    if ($process.HasExited) { throw "The test window exited ($($process.ExitCode))." }
    if ($process.MainWindowHandle -ne [IntPtr]::Zero) {
        $window = $element::FromHandle($process.MainWindowHandle)
        if ($window.Current.ProcessId -ne $OwnerId) { throw 'The test window changed owner.' }
        $control = Find-BackgroundControl 'BackgroundOpen'
        if ($Frozen -or $ResumeFrozen) {
            $resume = Find-BackgroundControl 'BackgroundPause'
            $cancel = Find-BackgroundControl 'BackgroundCancel'
            $admission = Find-BackgroundControl 'BackgroundRecover'
            $history = Find-BackgroundControl 'BackgroundHistory'
            $import = Find-BackgroundControl 'BackgroundImport'
            if ($admission -and $admission.Current.IsEnabled -and $admission.Current.Name -eq 'Resume accepting transfers' -and
                $control -and !$control.Current.IsEnabled -and $import -and !$import.Current.IsEnabled -and
                $history -and !$history.Current.IsEnabled -and $cancel -and $cancel.Current.IsEnabled -and
                $resume -and $resume.Current.ProcessId -eq $OwnerId -and $resume.Current.Name -eq 'Resume' -and
                $resume.Current.IsEnabled) {
                if ($ResumeFrozen) {
                    $resume.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                }
                return
            }
            Start-Sleep -Milliseconds 100
            continue
        }
        if ($Safe -and $control -and !$control.Current.IsEnabled) {
            $recover = Find-BackgroundControl 'BackgroundRecover'
            if ($recover -and $recover.Current.IsEnabled -and $recover.Current.Name -eq 'Enable transfer controls') { return }
        }
        if ($control -and $control.Current.IsEnabled -and $control.Current.ProcessId -eq $OwnerId) {
            if ($Safe) { throw 'Safe mode unexpectedly enabled the transfer controls.' }
            if ($SavedMove) { Invoke-SavedMove; return }
            if ($HistoryPages) {
                Invoke-WindowButton 'Show older transfers'
                Wait-HistoryPage '*Page 2' 'BackgroundNewer'
                Invoke-WindowButton 'Show newer transfers'
                Wait-HistoryPage '*Page 1' 'BackgroundLatest'
                Invoke-WindowButton 'Show latest transfers'
                Wait-HistoryPage 'Latest transfers' 'BackgroundOlder'
                return
            }
            if ($Conflict) {
                $resume = Find-BackgroundControl 'BackgroundInterrupted'
                if ($resume -and $resume.Current.IsEnabled -and $resume.Current.ProcessId -eq $OwnerId) {
                    $resume.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                    Invoke-WindowButton 'Recheck'
                    Invoke-WindowButton 'Keep both'
                    do {
                        Start-Sleep -Milliseconds 100
                        $stop = Find-BackgroundControl 'BackgroundStop'
                        if ($stop -and $stop.Current.IsEnabled -and !(Find-BackgroundControl 'BackgroundInterrupted')) { return }
                    } while (!$process.HasExited -and $watch.Elapsed.TotalSeconds -lt 25)
                    throw 'The reviewed copies did not finish.'
                }
                Start-Sleep -Milliseconds 100
                continue
            }
            if ($Restored) {
                $note = Find-BackgroundControl 'BackgroundRecoveryNote'
                if ($note.Current.Name -notmatch 'from backup' -or $control.Current.Name -ne 'Open Explorer') {
                    throw 'The previous folder selection was not restored passively.'
                }
                foreach ($box in @('BackgroundInput','BackgroundOutput')) {
                    $field = Find-BackgroundControl $box
                    $value = $field.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value
                    $expected = if ($box -eq 'BackgroundInput') { 'original files' } else { 'archive' }
                    if ($value -cne "$env:SUMAFILE_BACKGROUND_TEST_ROOT\$expected") { throw "Unexpected restored $box." }
                }
                return
            }
            if ($Open) {
                $control.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                do {
                    if ($control.Current.Name -eq 'Show Explorer') { return }
                    Start-Sleep -Milliseconds 100
                } while ($watch.Elapsed.TotalSeconds -lt 25)
            } else { return }
        }
    }
    Start-Sleep -Milliseconds 100
} while ($watch.Elapsed.TotalSeconds -lt 25)
throw 'The background transfer controls did not reach the expected ready state.'
