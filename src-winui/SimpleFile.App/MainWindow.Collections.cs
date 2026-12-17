using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed record CollectionShortcut(Guid Id, string Name, string Count);

public sealed partial class MainWindow
{
    private int _libraryVersion;

    private Guid ActiveCollection(PaneId pane) => _search is { Source: ResultSource.Collection } search &&
        search.IsActiveForPane(pane) && Guid.TryParse(search.CollectionId, out var id) ? id : Guid.Empty;

    private void SetCollectionShortcuts(FileCollection[] library)
    {
        ++_libraryVersion;
        // Only names and counts live in the sidebar. Opening resolves the current revision from storage.
        SidebarPanel.SavedCollections.ItemsSource = library.Select(item =>
            new CollectionShortcut(item.Id, item.Name, item.Paths.Length.ToString("N0"))).ToArray();
        ApplySidebarSectionVisibility();
    }

    private async Task ReloadCollectionsAsync(FileOperationService service)
    {
        var version = ++_libraryVersion;
        try
        {
            var library = await new CollectionStore(service).LoadAsync();
            if (version == _libraryVersion && _workspace?.FileOps == service) SetCollectionShortcuts(library);
        }
        catch (Exception e) { App.LogCrash("Loading file collections", e); }
    }

    private async Task RefreshCurrentViewAsync(PaneId? requested = null)
    {
        if (_workspace is not { } workspace) return;
        var pane = requested ?? workspace.ActivePane;
        if (_search is not { } view || !view.IsActiveForPane(pane))
        {
            await workspace.RefreshAsync(pane);
            return;
        }
        if (view.CanCancel) return;
        var version = view.ViewVersion;
        await workspace.RefreshPersonalMetadataAsync();
        if (_workspace != workspace || _search != view || version != view.ViewVersion || !view.IsActiveForPane(pane)) return;
        if (ActiveCollection(pane) is var id && id != Guid.Empty)
            await OpenCollectionShortcutAsync(id, pane, view.Projection);
        else await view.RefreshResultsAsync(DispatchToUi);
    }

    private async Task OpenCollectionShortcutAsync(Guid id, PaneId? requested = null, ResultProjection? projection = null)
    {
        if (_workspace is not { FileOps: { } operations } workspace || _search is not { } view) return;
        var pane = requested ?? workspace.ActivePane;
        var origin = workspace.Pane(pane).Path;
        if (!CanShowTree(origin))
        {
            SetStatusText("Choose a folder on a drive or share to open a collection.");
            return;
        }
        var version = ++_libraryVersion;
        var previous = view.ViewVersion;
        var library = await new CollectionStore(operations).LoadAsync();
        if (version != _libraryVersion || _workspace != workspace || previous != view.ViewVersion
            || origin != workspace.Pane(pane).Path || workspace.Normalize(pane) != pane) return;
        SetCollectionShortcuts(library);
        if (library.FirstOrDefault(item => item.Id == id) is { } selected)
            await view.OpenCollectionAsync(pane, selected, projection);
        else
        {
            if (ActiveCollection(pane) == id) view.ClearState();
            SetStatusText("This collection was removed in another window.");
        }
    }

    private async Task ManageCollectionsAsync(bool addSelection = false, bool useResults = false, string[]? reviewed = null)
    {
        if (_workspace is not { FileOps: { } operations } workspace || _search is not { } view) return;
        var pane = workspace.ActivePane;
        var origin = workspace.Active.Path;
        var currentId = ActiveCollection(pane);
        var previous = view.ViewVersion;
        string[] input = reviewed ?? [];
        if (addSelection)
        {
            input = SelectedPaths ?? [];
            if (input.Length == 0 || !CanShowTree(origin))
            {
                SetStatusText("Select files or folders on a drive or share to add to a collection.");
                return;
            }
        }
        if (useResults)
        {
            if (!view.IsActiveForPane(pane) || view.CanCancel || view.ResultCount == 0)
            {
                SetStatusText("Run a search or open Flat view, then collect the results.");
                return;
            }
            input = view.Results.Select(row => row.Path).ToArray();
        }

        var store = new CollectionStore(operations);
        var library = await store.LoadAsync();
        bool Current() => _workspace == workspace && view.ViewVersion == previous && workspace.ActivePane == pane
            && workspace.Active.Path == origin;
        if (!Current()) return;
        var dialog = new CollectionsDialog(Content.XamlRoot, store, library,
            input.Length > 0 ? Guid.Empty : currentId, input, PickFileAsync, PickFolderAsync);
        var result = await DialogHost.ShowAsync(dialog);
        if (_workspace != workspace) return;
        SetCollectionShortcuts(dialog.LibraryItems);
        if (!Current()) return;
        if (result == ContentDialogResult.Primary && dialog.Selected is { } chosen)
        {
            if (CanShowTree(origin)) await view.OpenCollectionAsync(pane, chosen);
            else SetStatusText("Open a folder on a drive or share first.");
            return;
        }
        if (currentId == Guid.Empty) return;
        var active = dialog.LibraryItems.FirstOrDefault(item => item.Id == currentId);
        if (active is null) view.ClearState();
        else if (view.CollectionRevision != active.Revision)
            await view.OpenCollectionAsync(pane, active, view.Projection);
    }

    private async Task RemoveFromCollectionAsync() => await ConfirmCollectionRemovalAsync();

    // A collection appears in the file pane. Delete defaults to removing a reference.
    // An explicit second choice routes through the normal Recycle Bin or permanent delete review.
    private async Task<bool> ConfirmCollectionRemovalAsync(bool? deleteOriginals = null)
    {
        if (_workspace is not { FileOps: { } operations } workspace || _search is not { } view) return false;
        var pane = workspace.ActivePane;
        var current = ActiveCollection(pane);
        if (current == Guid.Empty)
        {
            if (deleteOriginals is null) SetStatusText("Open a collection and select paths to remove.");
            return deleteOriginals is not null;
        }
        if (SelectedPaths is not { Length: > 0 } paths)
        {
            SetStatusText("Select the items to remove from this collection.");
            return false;
        }
        var revision = view.CollectionRevision;
        var prompt = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = $"Remove from {view.CollectionName}?",
            Content = paths.Length == 1 ? $"Keep the original on disk and remove this reference?\n\n{paths[0]}"
                : $"Keep all originals on disk and remove {paths.Length:N0} references from this collection?",
            PrimaryButtonText = "Remove from list",
            SecondaryButtonText = deleteOriginals switch { true => "Delete originals permanently…", false => "Recycle originals…", null => "" },
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        var answer = await DialogHost.ShowAsync(prompt);
        if (answer == ContentDialogResult.None || _workspace != workspace || workspace.ActivePane != pane ||
            current != ActiveCollection(pane) || revision != view.CollectionRevision) return false;
        if (answer == ContentDialogResult.Secondary)
            return deleteOriginals != null && SelectedPaths is { } selection && selection.SequenceEqual(paths, StringComparer.Ordinal);
        var store = new CollectionStore(operations);
        var library = await store.LoadAsync();
        var prior = library.FirstOrDefault(item => item.Id == current);
        if (prior is null || prior.Revision != revision)
        {
            SetStatusText("The collection changed in another window. Refresh and try again.");
            return false;
        }
        var updated = await Task.Run(() => prior.Remove(paths));
        var saved = await store.SaveAsync(updated);
        if (_workspace != workspace) return false;
        SetCollectionShortcuts(saved);
        if (ActiveCollection(pane) == current && view.CollectionRevision == revision)
        {
            await view.OpenCollectionAsync(pane, saved.Single(item => item.Id == current), view.Projection);
            SetStatusText($"Removed {paths.Length:N0} from the list. All originals are unchanged.");
        }
        return false;
    }
}
