# An incomplete filter or a lost test can still give dotnet a successful exit code.
function Assert-WindowsSearchEvidence([xml] $Report) {
    $expected = @(
        'SearchIndexAsync_IndexedPath_ReturnsResults_WithCorrectMatchType'
        'SearchIndexAsync_BatchCallback_IsInvoked'
        'SearchIndexAsync_FileTypeFilter_OnlyReturnsMatchingExtensions'
        'LiteralFilenameSearch_DoesNotReturnContentOnlyMatches'
    )
    $rows = @($Report.TestRun.Results.UnitTestResult)
    $summary = $Report.TestRun.ResultSummary
    $counts = $summary.Counters
    if ($summary.outcome -cne 'Completed' -or $rows.Count -ne $expected.Count -or
        $counts.total -ne $expected.Count -or $counts.executed -ne $expected.Count -or
        $counts.passed -ne $expected.Count -or $counts.failed -ne 0 -or $counts.notExecuted -ne 0) {
        throw 'Expected a complete Windows Search report with four passing results.'
    }
    foreach ($name in $expected) {
        $match = @($rows | Where-Object testName -CEQ "SimpleFile.Tests.LiveWindowsSearchTests.$name")
        if ($match.Count -ne 1 -or $match[0].outcome -cne 'Passed') {
            throw "Expected exactly one passing Windows Search result for $name."
        }
    }
}
