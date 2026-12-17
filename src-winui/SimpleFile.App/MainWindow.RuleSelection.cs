using System.Collections;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private SelectionPreset[] _selectionPresets = [];
    private int _selectionPresetVersion;

    private Task ReloadSavedCommandsAsync(FileOperationService service) =>
        Task.WhenAll(ReloadWorkflowsAsync(service), ReadSelectionPresetsAsync(service), ReadFolderFiltersAsync(service));

    private void SetSelectionPresets(SelectionPreset[] rules)
    {
        ++_selectionPresetVersion;
        _selectionPresets = rules;
        if (_commandPaletteOpen) RefreshCommandPalette(CommandPaletteInput.Text);
    }

    private async Task<SelectionPreset[]?> ReadSelectionPresetsAsync(FileOperationService service)
    {
        var version = ++_selectionPresetVersion;
        try
        {
            var rules = await new SelectionPresets(service).LoadAsync();
            if (_workspace?.FileOps != service) return null;
            if (version == _selectionPresetVersion) SetSelectionPresets(rules);
            return rules;
        }
        catch (Exception error)
        {
            if (_workspace?.FileOps == service && version == _selectionPresetVersion) SetSelectionPresets([]);
            App.LogCrash("Loading selection rules", error);
            return null;
        }
    }

    private async Task SelectByRuleAsync(bool invert = false, string? presetCommand = null)
    {
        if (_workspace is not { FileOps: { } service } workspace || DialogHost.IsDialogOpen) return;
        if (ProviderFocused())
        {
            ShowMessage("Select by rule", "Choose a local folder or search result first.", InfoBarSeverity.Informational);
            return;
        }
        var pane = workspace.ActivePane;
        var list = MarqueeParts(pane).List;
        var searching = _search?.IsActiveForPane(pane) == true;
        if (searching && _search!.CanCancel || _rangeLoads.ContainsKey(pane))
        {
            ShowMessage("Select by rule", "Wait for the results and current selection to finish loading.", InfoBarSeverity.Informational);
            return;
        }
        var hits = searching ? _search!.Results : null;
        var source = hits == null ? workspace.CaptureSelectionSource(pane)
            : SelectionSource.FromSearch(hits.ToArray(), () => ReferenceEquals(hits, _search?.Results) && _search!.IsActiveForPane(pane))
                .WithAnnotations(workspace.Annotations, workspace);
        if (source.Count == 0)
        {
            SetStatusText("There are no items to select.");
            return;
        }

        IndexRanges Selection() => IndexRanges.FromRuns(list.SelectedRanges.Select(
            run => new IndexRange(run.FirstIndex, checked((int)run.Length))));
        var before = Selection();
        void CheckView()
        {
            source.EnsureCurrent();
            if (_workspace != workspace || workspace.ActivePane != pane || (_search?.IsActiveForPane(pane) == true) != searching
                || !ReferenceEquals(list, MarqueeParts(pane).List) || list.Items.Count != source.Count
                || !Selection().Equals(before) || _rangeLoads.ContainsKey(pane)) throw SelectionSource.Changed();
        }
        CheckView();

        async Task ApplyAsync(SelectionPreview review, CancellationToken token)
        {
            CheckView();
            token.ThrowIfCancellationRequested();
            var desired = review.Ranges;
            if (source.WindowIdentity != null)
            {
                // Pin both sets until the last validation. Cancelled previews keep the old selection.
                if (!await workspace.LoadSelectionAsync(pane, desired.Union(before), token))
                    throw SelectionSource.Changed();
                SyncFromWorkspace();
            }
            bool committed = false;
            try
            {
                token.ThrowIfCancellationRequested();
                CheckView();
                if (list.ItemsSource is not IList rows || rows.Count != source.Count) throw SelectionSource.Changed();
                if (source.WindowIdentity != null && (rows is not VirtualFileRows virtualRows
                    || !ReferenceEquals(virtualRows.Identity, source.WindowIdentity) || !virtualRows.Covers(desired)))
                    throw SelectionSource.Changed();

                int cursor = 0;
                FileRow? last = null;
                foreach (var range in desired.Runs)
                    for (int i = range.Start; i < range.End; i++)
                    {
                        if (rows[i] is not FileRow { IsPending: false } file
                            || !string.Equals(file.Path, review.Paths[cursor++], StringComparison.Ordinal))
                            throw SelectionSource.Changed();
                        last = file;
                    }
                if (cursor != review.Paths.Length) throw SelectionSource.Changed();
                CheckView();
                var (select, deselect) = MarqueeSelection.Change(before, desired);
                _applyingWorkspace = true;
                try
                {
                    if (MarqueeDetails(pane) is { } details)
                        details.ChangeSelection(deselect.Runs, select.Runs, null);
                    else
                    {
                        foreach (var range in deselect.Runs) list.DeselectRange(new ItemIndexRange(range.Start, (uint)range.Length));
                        foreach (var range in select.Runs) list.SelectRange(new ItemIndexRange(range.Start, (uint)range.Length));
                    }
                    if (!Selection().Equals(desired))
                        throw new IOException("The file list could not select all the requested rows.");
                    committed = true;
                }
                catch
                {
                    // Never leave part of a requested selection active for a following command.
                    list.SelectedItems.Clear();
                    workspace.SelectPath(null, pane);
                    throw;
                }
                finally { _applyingWorkspace = false; }
                SelectionChangedTo(pane, last, activeList: true);
            }
            finally
            {
                if (source.WindowIdentity != null && ReferenceEquals(workspace.WindowFor(pane)?.Identity, source.WindowIdentity))
                    workspace.KeepSelectedRows(pane, committed ? desired : Selection());
            }
        }

        if (invert && source.Count <= 4096)
        {
            var result = await source.PreviewAsync(new("*", Mode: SelectionModeKind.Toggle), before);
            await ApplyAsync(result, CancellationToken.None);
            return;
        }
        var presets = await ReadSelectionPresetsAsync(service);
        if (DialogHost.IsDialogOpen || _workspace != workspace || _workspace.FileOps != service) return;
        CheckView();
        var requested = presetCommand == null ? null : presets?.FirstOrDefault(p => p.CommandId == presetCommand);
        if (presetCommand != null && requested == null)
        {
            ShowMessage("Select by rule", "That saved rule is unavailable. Reopen the palette or choose Select by rule.", InfoBarSeverity.Warning);
            return;
        }
        var dialog = new SelectionRuleDialog(Content.XamlRoot, source, before, workspace.Settings.DisplayRules,
            searching, ApplyAsync, invert, new SelectionPresets(service), presets, requested);
        dialog.PresetsChanged = saved =>
        {
            if (_workspace?.FileOps == service) SetSelectionPresets(saved);
        };
        await DialogHost.ShowAsync(dialog);
    }
}
