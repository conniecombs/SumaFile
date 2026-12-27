#requires -Version 5.1
# Scope every action to a control in the exact disposable desktop process.
param(
    [Parameter(Mandatory)][int]$OwnerId,
    [Parameter(Mandatory)][long]$Created,
    [Parameter(Mandatory)][ValidateSet('Drain','Resume','Prepare','Install')][string]$Step,
    [ValidatePattern('^[0-9a-f]{32}$')][string]$Transaction
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$owner = Get-Process -Id $OwnerId
if (!$env:SUMAFILE_ENGINE_TEST_ROOT -or $env:SUMAFILE_ENGINE_DESKTOP_SMOKE -ne '1' -or
    $owner.Path -ine "$env:SUMAFILE_ENGINE_TEST_ROOT\desktop\SumaFile.exe" -or
    $owner.StartTime.ToFileTimeUtc() -ne $Created) { throw 'Unexpected Settings process.' }
$element = [System.Windows.Automation.AutomationElement]
$scope = [System.Windows.Automation.TreeScope]::Descendants
$watch = [Diagnostics.Stopwatch]::StartNew()
function Wait-UpdateControl([string]$Id, [string]$NamePattern = '.*') {
    $match = [System.Windows.Automation.PropertyCondition]::new($element::AutomationIdProperty, "Update.$Id")
    do {
        $owner.Refresh()
        if ($owner.HasExited) { throw "Settings exited with code $($owner.ExitCode)." }
        if ($owner.MainWindowHandle -ne [IntPtr]::Zero) {
            $view = $element::FromHandle($owner.MainWindowHandle)
            if ($view.Current.ProcessId -ne $OwnerId) { throw 'Window owner changed.' }
            $control = $view.FindFirst($scope, $match)
            if ($control -and $control.Current.ProcessId -eq $OwnerId -and $control.Current.IsEnabled -and
                $control.Current.Name -match $NamePattern) { return $control }
        }
        Start-Sleep -Milliseconds 75
    } while ($watch.Elapsed.TotalSeconds -lt 12)
    $note = $view.FindFirst($scope, [System.Windows.Automation.PropertyCondition]::new(
        $element::AutomationIdProperty, 'Update.Message'))
    throw "Missing or unavailable Settings control $Id. $($note.Current.Name)"
}
function Invoke-UpdateControl([string]$Id) {
    $button = Wait-UpdateControl $Id
    $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}
if ($Step -eq 'Prepare') {
    [void](Wait-UpdateControl Status '^Stable .*generation 2$')
    Invoke-UpdateControl Prepare
    [void](Wait-UpdateControl Detail '^Preparing the signed update')
} elseif ($Step -eq 'Install') {
    [void](Wait-UpdateControl Status '^Stable .*generation 2$')
    Invoke-UpdateControl Check
    [void](Wait-UpdateControl Review 'verified generation 5')
    Invoke-UpdateControl Confirm
    [void](Wait-UpdateControl Status '^Stable .*generation 5$')
} elseif ($Step -eq 'Drain') {
    [void](Wait-UpdateControl Status '^Stable .*generation 1$')
    Invoke-UpdateControl Check
    [void](Wait-UpdateControl Review 'verified generation 2')
    Invoke-UpdateControl Decline
    Invoke-UpdateControl Check
    Invoke-UpdateControl Confirm
    [void](Wait-UpdateControl Status '^Draining ')
} elseif ($Step -eq 'Resume' -and $Transaction) {
    [void](Wait-UpdateControl Status '^Draining ')
    [void](Wait-UpdateControl Detail "Transaction $Transaction")
    Invoke-UpdateControl Resume
    [void](Wait-UpdateControl Status '^Stable .*generation 2$')
    [void](Wait-UpdateControl Detail "Transaction $Transaction")
} else { throw 'Missing transaction for resume.' }
