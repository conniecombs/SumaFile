#if DEBUG
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeFindFilesAsync(string root, List<object> results)
    {
        var workspace = _session.Workspace!;
        var folder = Directory.CreateDirectory(Path.Combine(root, "Inspection logs")).FullName;
        var old = Directory.CreateDirectory(Path.Combine(folder, "archive")).FullName;
        var nested = Directory.CreateDirectory(Path.Combine(folder, "December")).FullName;
        for (var i = 0; i < 80; i++)
        {
            var path = Path.Combine(i < 40 ? folder : nested, $"Review-{i:000}.log");
            var content = $"Report {i}\r\nShift A\r\nStation {i:000}   ·   Completed with error {i:000} on channel B\r\n";
            await File.WriteAllTextAsync(path, content, i % 2 == 0 ? System.Text.Encoding.UTF8 : System.Text.Encoding.Unicode);
        }
        await File.WriteAllTextAsync(Path.Combine(old, "Review-099.log"), "error 099");
        const string logLine = "All checks passed.\r\n";
        const int logLines = 120_000;
        var largeLog = Path.Combine(folder, "Review-101.log");
        await File.WriteAllTextAsync(largeLog, string.Concat(Enumerable.Repeat(logLine, logLines)) + "error 901");
        await File.WriteAllTextAsync(Path.Combine(folder, "Review-102.txt"), "error 102");
        var search = _searchUi.Search!;
        await workspace.NavigatePaneAsync(PaneId.Primary, folder);
        await SmokeWaitAsync(() => !workspace.Primary.ListingInProgress && _panes.PrimaryFiles.Count == 44, "find files sample");
        var opening = _commands.RunAppCommandAsync("find-files");
        var dialog = (FindFilesDialog)await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Find files");
        try
        {
            var submit = SmokeDialogButton(dialog, "PrimaryButton");
            var name = (TextBox)dialog.FindName("Pattern");
            var text = (TextBox)dialog.FindName("ContainsText");
            var problem = (TextBlock)dialog.FindName("Problem");
            name.Text = "Review-*.log";
            ((TextBox)dialog.FindName("Exclude")).Text = "archive/; *.tmp";
            ((CheckBox)dialog.FindName("Expression")).IsChecked = true;
            text.Text = "(";
            SmokeInvoke(submit);
            await SmokeWaitAsync(() => problem.Visibility == Visibility.Visible, "invalid expression inline");
            SmokeAssert(!search.IsActive && problem.Text.Contains("expression"), "Validation started a search or lost the reason.");
            text.Text = @"error \d{3}";
            SmokeInvoke(submit);
            await opening;
        }
        finally { if (dialog.IsLoaded) SmokeCloseDialog(dialog); }
        var label = "Review errors";
        string? id = null;
        try
        {
            await SmokeWaitAsync(() => search.ResultCount == 80 && !search.CanCancel && _panes.PrimaryFiles.Count == 80,
                "80 matching log files in two batches");
            SmokeAssert(!search.UseIndex && search.Results.All(r => r.Hit?.Line == 3) &&
                _panes.PrimaryFiles[41].Hit?.Matched == "error 041", "Text matches lost during the final sort.");
            var bar = _panes.PrimaryPane.ContextBar;
            SmokeAssert(((TextBlock)bar.FindName("CoverageText")).Text == "Skipped text in 1 file" &&
                ((TextBlock)bar.FindName("SearchText")).Text.Contains(@"Text pattern “error \d{3}”"),
                "Find results should distinguish patterns and explain a skipped file.");
            var row = _panes.PrimaryFiles[3];
            _panes.PrimaryDetailsFileList.SelectRows(new HashSet<FileRow> { row });
            var line = (TextBlock)_panes.PrimaryPane.ContextBar.FindName("LineNumber");
            await SmokeWaitAsync(() => line.Text == "Line 3" && SmokeShown(line, _layout.RootGrid), "first match context");
            await Task.Delay(180);
            await SmokeCaptureAsync(_layout.RootGrid, Path.Combine(root, "find-results.png"));
            SmokeInvoke(_panes.PrimaryPane.ContextBar.ViewMatch);
            await SmokeWaitAsync(() => _tools.Viewers.Count == 1, "open viewer from a search result");
            var viewer = _tools.Viewers.Single();
            try
            {
                await SmokeWaitAsync(() => viewer.Page?.Match is not null, "verified UTF-16 highlight");
                var page = viewer.Page!;
                var mark = page.Highlights.Single();
                SmokeAssert(page.Mode == InspectMode.Utf16Le && page.Display.Substring(mark.Start, mark.Length) == "error 003"
                    && page.Match!.Value.Offset == row.Hit!.ByteOffset, "Wrong location for the matching line");
                await Task.Delay(180);
                await SmokeCaptureAsync((FrameworkElement)viewer.Content, Path.Combine(root, "find-match.png"));
            }
            finally { viewer.Close(); }

            var saving = _searchUi.SaveSearchAsSmartFolderAsync();
            var prompt = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Save as smart folder");
            ((TextBox)prompt.Content).Text = label;
            SmokeInvoke(SmokeDialogButton(prompt, "PrimaryButton"));
            await saving;
            var stored = (await workspace.FileOps!.LoadSmartFoldersAsync()).Single(item => item.Name == label);
            id = stored.Id;
            SmokeAssert(stored.SearchOptions.Rules == search.OptionsToSave().Rules, "Smart folder forgot search criteria.");
            var refining = _searchUi.RefineSearchAsync();
            var revise = (FindFilesDialog)await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Find files");
            try
            {
                var text = (TextBox)revise.FindName("ContainsText");
                SmokeAssert(text.Text == @"error \d{3}" && ((TextBox)revise.FindName("Pattern")).Text == "Review-*.log",
                    "Adjust search lost the active query.");
                await Task.Delay(250);
                await SmokeCaptureAsync(revise, Path.Combine(root, "find-files.png"));
                text.Text = "^error 901$";
                ((CheckBox)revise.FindName("LineSearch")).IsChecked = true;
                SmokeInvoke(SmokeDialogButton(revise, "PrimaryButton"));
                await refining;
            }
            finally { if (revise.IsLoaded) SmokeCloseDialog(revise); }
            await SmokeWaitAsync(() => _panes.PrimaryFiles.Count == 1 && _panes.PrimaryFiles[0].Hit?.Matched == "error 901",
                "line search in a large log");
            var largeHit = _panes.PrimaryFiles[0].Hit!;
            var inspected = await FileInspector.ReadAsync(largeLog, InspectMode.Auto, 0, default, origin: largeHit);
            SmokeAssert(largeHit.Line == logLines + 1 && inspected.Match?.Offset == logLines * logLine.Length
                && inspected.Highlights.Length == 1, "A large log match did not survive verification.");
            SmokeAssert(((TextBlock)bar.FindName("SearchScope")).Text.StartsWith("1 result ·", StringComparison.Ordinal),
                "A single result should have a singular count.");
            var literal = new FindCriteria { Text = "ERROR 901", WholeWords = true, LineSearch = true }.Build(folder);
            await search.FindFilesAsync(literal, PaneId.Primary, _session.DispatchToUi);
            await SmokeWaitAsync(() => _panes.PrimaryFiles.Count == 1 && !search.CanCancel, "literal log search");
            var fromText = _panes.PrimaryFiles[0].Hit;
            SmokeAssert(fromText?.Sha256 == largeHit.Sha256 && fromText?.ByteOffset == largeHit.ByteOffset &&
                fromText?.Line == largeHit.Line && search.SearchSummary == "Line contains “ERROR 901”",
                "The literal and anchored searches should open the same line in the same file.");
            results.Add(new { scenario = "find-large-log", largeHit.Line, largeHit.ByteOffset, literalAndRegexAgree = true });
            await search.StartSmartFolderAsync(stored, _session.DispatchToUi);
            await SmokeWaitAsync(() => _panes.PrimaryFiles.Count == 80 && !search.CanCancel, "rerun saved advanced search");
            results.Add(new { scenario = "find-files", saved = true, adjusted = true, validatedBeforeScan = true,
                textMatches = 80, encodings = 2, line = 3, excludedSubtree = true });
        }
        finally
        {
            await _navigation.ReturnToFolderAsync(PaneId.Primary);
            if (id != null) await workspace.DeleteSmartFolderAsync(id);
        }
    }
}
#endif
