using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private void InitializePaneContextBars()
    {
        WireProjection(PrimaryPane.ContextBar, PaneId.Primary);
        WireProjection(SecondaryPane.ContextBar, PaneId.Secondary);
        PrimaryPane.ContextBar.Refine += async (_, _) => await RunUiActionAsync("Adjust search", RefineSearchAsync);
        SecondaryPane.ContextBar.Refine += async (_, _) => await RunUiActionAsync("Adjust search", RefineSearchAsync);
        PrimaryPane.ContextBar.ClearFilter += (_, _) => ClearPaneFilter(PaneId.Primary);
        SecondaryPane.ContextBar.ClearFilter += (_, _) => ClearPaneFilter(PaneId.Secondary);
        PrimaryPane.ContextBar.ReturnToFolder += async (_, _) => await ReturnToFolderAsync(PaneId.Primary);
        SecondaryPane.ContextBar.ReturnToFolder += async (_, _) => await ReturnToFolderAsync(PaneId.Secondary);
    }

    private void UpdatePaneContextBars()
    {
        if (_workspace is null) return;
        UpdatePaneContextBar(PrimaryPane.ContextBar, PaneId.Primary, PrimaryFiles.Count);
        UpdatePaneContextBar(SecondaryPane.ContextBar, PaneId.Secondary, SecondaryFiles.Count);
    }

    private void UpdatePaneContextBar(PaneContextBar bar, PaneId pane, int count)
    {
        var searching = _search?.IsActiveForPane(pane) == true;
        var activeLabel = ActiveLabelName();
        if (searching) bar.SetCoverage(_search!.ResultNotice, _search.UseIndex, _search.CanCancel);
        bar.Update(
            _workspace!.FilterQueryFor(pane),
            searching ? _search!.ResultCount : _workspace.WindowFor(pane)?.Total ?? count,
            // A service view counts rows after filtering. A second identical number would be misleading.
            _workspace.Pane(pane).Listing is null ? _workspace.Pane(pane).TotalEntryCount : null,
            searching,
            _search?.SearchSummary ?? "",
            _search?.Root ?? "",
            searching && _search!.CanCancel,
            activeLabel);
        bar.ShowView(searching ? _search : null);
        bar.ShowMatch(searching && SelectedRowsForPane(pane) is [var row] ? row : null);
    }

    private void WireProjection(PaneContextBar bar, PaneId pane)
    {
        bar.ViewMatch.Click += async (_, _) =>
        {
            if (_workspace is null || _search?.IsActiveForPane(pane) != true) return;
            _workspace.ActivatePane(pane);
            await RunUiActionAsync("View match", InspectFileAsync);
        };
        bar.Collections.Click += async (_, _) =>
        {
            if (_workspace is null || _search?.IsActiveForPane(pane) != true) return;
            _workspace.ActivatePane(pane);
            await RunUiActionAsync("File collections", () => ManageCollectionsAsync(useResults: _search.Source != ResultSource.Collection));
        };
        bar.RemoveReferences.Click += async (_, _) =>
        {
            if (_workspace is null || ActiveCollection(pane) == Guid.Empty) return;
            _workspace.ActivatePane(pane);
            await RunUiActionAsync("Remove from collection", RemoveFromCollectionAsync);
        };
        bar.ProjectionRequested += async (kind, filter) =>
        {
            if (_search is { } view && view.IsActiveForPane(pane))
                await RunUiActionAsync("Filter results", () => view.ApplyProjectionAsync(view.RequestedProjection with { Kind = kind, Filter = filter }));
        };
        bar.OrderRequested += async column =>
        {
            if (_search is { } view && view.IsActiveForPane(pane))
                await RunUiActionAsync("Sort results", () => view.ApplyProjectionAsync(bar.ForSort(view, column)));
        };
    }

    private async Task ToggleFlatViewAsync()
    {
        if (_search is not { } search || _workspace is not { } workspace) return;
        var pane = workspace.ActivePane;
        if (search.Source == ResultSource.FlatView && search.IsActiveForPane(pane))
        {
            await ReturnToFolderAsync(pane);
            return;
        }
        if (!CanShowTree(workspace.Active.Path))
        {
            SetStatusText("Choose a folder on a drive or share to use Flat view.");
            return;
        }
        await search.StartFlatViewAsync(pane, DispatchToUi);
    }

    private string? ActiveLabelName()
    {
        if (_workspace?.ActiveTagFilter is not long tagId)
        {
            return null;
        }

        return _workspace.AllTags.FirstOrDefault(tag => tag.Id == tagId)?.Name ?? "Selected label";
    }

    private void ClearPaneFilter(PaneId pane)
    {
        _workspace?.SetFilterQuery(pane, "");
        if (_workspace?.ActiveTagFilter is not null)
        {
            _workspace.SetTagFilter(null);
        }

        SyncFromWorkspace();
    }

    private async Task ReturnToFolderAsync(PaneId pane)
    {
        await RunUiActionAsync("Return to folder", async () =>
        {
            if (_search?.IsActiveForPane(pane) != true) return;
            await _search.CancelActiveAsync();
            _search.ClearState();
            SyncFromWorkspace();
        });
    }
}
