#if DEBUG
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeRuleSelectionAsync(string root, List<object> results, bool large)
    {
        var workspace = _session.Workspace!;
        var before = _selection.ActiveSelectedRows.Select(item => item.Path).ToArray();
        var selecting = _commands.RunAppCommandAsync("select-by-rule");
        var dialog = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Select by rule");
        var mask = (TextBox)dialog.FindName("IncludeMask");
        var condition = (TextBox)dialog.FindName("Condition");
        mask.Text = large ? "*" : "*.md";
        condition.Text = large ? "index == 1 || index == 4096 || index == 4097 || index == 99999" : "size > 8KiB";
        if (!large)
        {
            var expander = (Expander)dialog.FindName("RuleLibrary");
            var name = (TextBox)dialog.FindName("PresetName");
            var save = (Button)dialog.FindName("SaveNewRule");
            var update = (Button)dialog.FindName("UpdateRule");
            var confirm = (Button)dialog.FindName("ConfirmRule");
            var status = (TextBlock)dialog.FindName("Status");
            expander.IsExpanded = true;
            name.Text = "Editorial review";
            await SmokeWaitAsync(() => save.IsEnabled && save.ActualWidth > 0, "save selection criteria");
            SmokeInvoke(save);
            await SmokeWaitWithinAsync(() => Task.FromResult(_searchUi.SelectionPresets is [{ Name: "Editorial review" }]
                && update.IsEnabled && dialog.IsPrimaryButtonEnabled), TimeSpan.FromSeconds(6), () => "Save rule. " + status.Text);
            name.Text = "Long articles";
            ((TextBox)dialog.FindName("ExcludeMask")).Text = "Draft*";
            SmokeInvoke(update);
            await SmokeWaitAsync(() => (string)confirm.Content == "Update rule" && confirm.ActualWidth > 0, "review an updated rule");
            SmokeInvoke(confirm);
            await SmokeWaitWithinAsync(() => Task.FromResult(_searchUi.SelectionPresets is [{ Name: "Long articles", Rule.Exclude: "Draft*" }]
                && dialog.IsPrimaryButtonEnabled), TimeSpan.FromSeconds(5), () => "Update rule. " + status.Text);
            await SmokeHoldDialogAsync(dialog);
            await SmokeCaptureAsync(dialog, Path.Combine(root, "saved-selection.png"));
            expander.IsExpanded = false;
            SmokeAssert(before.SequenceEqual(_selection.ActiveSelectedRows.Select(item => item.Path)), "Saving a rule changed the selection.");
        }
        var expected = large ? 4 : 3;
        var primary = SmokeDescendants<Button>(dialog).First(b => b.Name == "PrimaryButton");
        SmokeInvoke(primary);
        await SmokeWaitWithinAsync(() => Task.FromResult(dialog.PrimaryButtonText == $"Select {expected}" && dialog.IsPrimaryButtonEnabled),
            TimeSpan.FromSeconds(25), () => $"rule preview ({dialog.PrimaryButtonText}): {((TextBlock)dialog.FindName("Status")).Text}");
        SmokeAssert(before.SequenceEqual(_selection.ActiveSelectedRows.Select(item => item.Path)), "Preview changed the selection.");
        await Task.Delay(180);
        await SmokeCaptureAsync(dialog, Path.Combine(root, large ? "paged-selection.png" : "select-rule.png"));
        SmokeInvoke(primary);
        await SmokeWaitWithinAsync(() => Task.FromResult(selecting.IsCompleted), TimeSpan.FromSeconds(18),
            () => "rule selection to finish: " + ((TextBlock)dialog.FindName("Status")).Text);
        await selecting;
        string[] selected = [.. _selection.ActiveSelectedRows.Select(item => item.Name).Order()];
        SmokeAssert(selected.Length == expected, "Selection count did not match the preview.");
        if (large)
        {
            SmokeAssert(workspace.WindowFor(PaneId.Primary) is { Total: 100000 } window && window.Entries.Count <= 2304,
                "Sparse rule selection retained every row.");
            SmokeAssert(selected.SequenceEqual(["row-000000.txt", "row-004095.txt", "row-004096.txt", "row-099998.txt"]),
                "Selected the wrong files after paging.");
            results.Add(new { scenario = "paged-rule-selection", total = 100000, selected, resident = workspace.Primary.Entries.Count });
            await SmokePagedReportAsync(workspace, root, results);
            await SmokePagedPositionAsync(root, results);
        }
        else
        {
            SmokeAssert(selected.SequenceEqual(["Annual report.md", "Design notes.md", "Illustrations.md"]), "The wrong files were selected.");
            await _commands.RunAppCommandAsync("invert-selection");
            SmokeAssert(_selection.ActiveSelectedRows.Count == 13 && !_selection.ActiveSelectedRows.Any(item => selected.Contains(item.Name)),
                "Inverting a selection picked the wrong files.");
            results.Add(new { scenario = "select-by-rule", count = expected, inverted = _selection.ActiveSelectedRows.Count });
            await SmokeSavedSelectionAsync(root, results);
        }
        _selection.ClearSelectionForPane(PaneId.Primary);
    }

    private async Task SmokeSavedSelectionAsync(string root, List<object> results)
    {
        var current = _selection.ActiveSelectedRows.Select(item => item.Path).ToArray();
        var command = _searchUi.SelectionPresets.Single().CommandId;
        _commands.OpenCommandPalette("select articles");
        await SmokeWaitAsync(() => _commands.CommandPaletteList.SelectedItem is AppCommand selected && selected.Id == command,
            "choose a named selection rule");
        await SmokePressKeyAsync(_commands.CommandPaletteInput, SmokeVkEnter, "saved selection command");
        var dialog = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Select by rule");
        try
        {
            await SmokeWaitWithinAsync(() => Task.FromResult(dialog.PrimaryButtonText == "Select 3" && dialog.IsPrimaryButtonEnabled),
                TimeSpan.FromSeconds(8), () => "Saved rule preview. " + ((TextBlock)dialog.FindName("Status")).Text);
            SmokeAssert(((TextBox)dialog.FindName("ExcludeMask")).Text == "Draft*" &&
                ((TextBox)dialog.FindName("Condition")).Text == "size > 8KiB", "Saved criteria were lost.");
            await SmokeHoldDialogAsync(dialog);
            await SmokeCaptureAsync(dialog, Path.Combine(root, "saved-selection-preview.png"));
            ((Expander)dialog.FindName("RuleLibrary")).IsExpanded = true;
            var delete = (Button)dialog.FindName("DeleteRule");
            var confirm = (Button)dialog.FindName("ConfirmRule");
            await SmokeWaitAsync(() => delete.IsEnabled && delete.ActualWidth > 0, "manage a saved selection rule");
            SmokeInvoke(delete);
            await SmokeWaitAsync(() => (string)confirm.Content == "Delete rule" && confirm.ActualWidth > 0, "confirm rule deletion");
            SmokeAssert(_searchUi.SelectionPresets.Length == 1, "Deletion proceeded without confirmation.");
            SmokeInvoke(confirm);
            await SmokeWaitAsync(() => _searchUi.SelectionPresets.Length == 0 && dialog.IsPrimaryButtonEnabled, "delete saved rule");
        }
        finally { if (dialog.IsLoaded) SmokeCloseDialog(dialog); }
        await SmokeWaitAsync(() => !DialogHost.IsDialogOpen, "close saved selection preview");
        SmokeAssert(current.SequenceEqual(_selection.ActiveSelectedRows.Select(item => item.Path)), "An unapproved preview changed the selection.");
        _commands.OpenCommandPalette("select articles");
        SmokeAssert(!_commands.PaletteCommands.Any(item => item.Id == command), "A deleted selection command remained in the palette.");
        _commands.CloseCommandPalette();
        results.Add(new { scenario = "saved-selection", saved = true, updated = true, fromPalette = true, deleted = true });
    }
}
#endif
