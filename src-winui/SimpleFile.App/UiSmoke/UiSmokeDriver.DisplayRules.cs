#if DEBUG
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeDisplayRulesAsync(string root, List<object> results)
    {
        var workspace = _session.Workspace!;
        var folder = Directory.CreateDirectory(Path.Combine(root, "Publishing")).FullName;
        var names = new[] { "Annual report.md", "Checklist.txt", "Credits.txt", "Design notes.md",
            "Exhibitors.csv", "Final layout.txt", "Gallery.csv", "Illustrations.md", "Index.txt", "Labels.csv",
            "Magazine.md", "Newsletter.md", "Outline.txt", "Press.md", "Schedule.csv", "Timeline.txt" };
        for (var i = 0; i < names.Length; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(folder, names[i]), new string('x', (names.Length - i) * 1024));
        }
        workspace.SetFileListView(PaneId.Primary, "details");
        await workspace.NavigatePaneAsync(PaneId.Primary, folder);
        FileRowView? Row(int n) => n < _panes.PrimaryFiles.Count ? _panes.PrimaryDetailsFileList.RealizedRowView(_panes.PrimaryFiles[n]) : null;
        await SmokeWaitAsync(() => _panes.PrimaryFiles.Count == names.Length && Row(0) is { ActualHeight: > 0 }, "display samples");
        var regular = Row(0)!.ActualHeight;
        const string title = "Columns and highlights";
        var original = workspace.Settings.DisplayRules;
        try
        {
            var editing = _commands.RunAppCommandAsync("display-rules");
            var editor = await SmokeOpenDialogAsync(_window.Content.XamlRoot, title);
            var templates = (ComboBox)editor.FindName("Examples");
            var add = (Button)editor.FindName("Add");
            var name = (TextBox)editor.FindName("RuleName");
            var formula = (TextBox)editor.FindName("Formula");
            var spacing = (ComboBox)editor.FindName("Density");
            spacing.SelectedIndex = (int)RowSpacing.Compact;
            templates.SelectedIndex = 1;
            SmokeInvoke(add);
            await SmokeWaitAsync(() => name.Text == "Size (MiB)", "add example column");
            name.Text = "Size (KiB)";
            formula.Text = "bytes /";
            SmokeAssert(!editor.IsPrimaryButtonEnabled, "An incomplete formula was accepted.");
            formula.Text = "bytes / 1KiB";
            SmokeAssert(editor.IsPrimaryButtonEnabled, "A size column could not be previewed.");
            templates.SelectedIndex = 6;
            SmokeInvoke(add);
            await SmokeWaitAsync(() => name.Text == "Large files", "add highlight");
            name.Text = "Ready for review";
            formula.Text = "ext == \"md\" && size > 8KiB";
            await Task.Delay(210);
            await SmokeCaptureAsync(editor, Path.Combine(root, "display-rules.png"));
            SmokeInvoke(SmokeDescendants<Button>(editor).First(b => b.Name == "PrimaryButton"));
            await editing;
            var saved = workspace.Settings.DisplayRules;
            var column = saved.Rules.Single(x => x.Name == "Size (KiB)").ColumnId;
            SmokeAssert(saved.Rules.Count == 2 && saved.Spacing == RowSpacing.Compact &&
                workspace.PrimaryColumns.IsVisible(column) && !workspace.SecondaryColumns.IsVisible(column), "Display settings were not applied.");
            workspace.MoveColumn(PaneId.Primary, column, 1);
            _session.SyncFromWorkspace();
            await SmokeWaitAsync(() => Row(0) is { ActualHeight: > 0 } first && first.ActualHeight < regular
                && AutomationProperties.GetName(first).Contains("Ready for review", StringComparison.Ordinal)
                && SmokeDescendants<TextBlock>(first).Any(t => t.Text == "16"), "highlight and calculated value on a compact row");
            var compact = Row(0)!.ActualHeight;
            await Task.Delay(180);
            await SmokeCaptureAsync(_panes.PrimaryPaneRoot, Path.Combine(root, "display-list.png"));
            var header = SmokeDescendants<Button>(_panes.PrimaryColumnHeader).First(b => b.Content as string == "Size (KiB)");
            SmokeInvoke(header);
            await SmokeWaitAsync(() => _panes.PrimaryFiles[0].Name == names[^1] && _panes.PrimaryFiles[^1].Name == names[0]
                && Row(0) is { } first && !AutomationProperties.GetName(first).Contains("Ready for review", StringComparison.Ordinal)
                && SmokeDescendants<TextBlock>(first).Any(t => t.Text == "1"), "numeric sort and recycled row");
            SmokeAssert(_panes.PrimaryFiles.Select(f => f.Name).SequenceEqual(names.Reverse()), "The calculated column sorted as text.");
            results.Add(new { scenario = "display-rules", regular, compact, sorted = names.Length, highlights = 1 });
            var reopen = _commands.RunAppCommandAsync("display-rules");
            editor = await SmokeOpenDialogAsync(_window.Content.XamlRoot, title);
            SmokeAssert(((TextBox)editor.FindName("RuleName")).Text == "Size (KiB)", "Reopening changed the first rule.");
            SmokeInvoke((Button)editor.FindName("Remove"));
            await Task.Delay(200);
            SmokeCloseDialog(editor);
            await reopen;
            SmokeAssert(ReferenceEquals(saved, workspace.Settings.DisplayRules), "Cancelling still removed a column.");
            results.Add(new { scenario = "display-cancel", preserved = saved.Rules.Count });
        }
        finally
        {
            workspace.SetDisplayRules(PaneId.Primary, original);
            await workspace.SaveUiSettingsAsync();
            _session.SyncFromWorkspace();
        }
    }
}
#endif
