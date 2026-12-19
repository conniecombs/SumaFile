namespace SimpleFile.Core;

public sealed class EmptyPaneState
{
    public bool Visible { get; init; }
    public string Title { get; init; } = "";
    public string Hint { get; init; } = "";

    public static EmptyPaneState Hidden { get; } = new();

    public static EmptyPaneState Resolve(
        int visibleCount,
        int rawCount,
        bool listingInProgress,
        bool searching,
        string? errorMessage,
        string? filterQuery,
        bool showHidden,
        string? path,
        string newFolderShortcut = "Ctrl+Shift+N",
        string toggleHiddenShortcut = "Ctrl+H",
        string? activeLabelFilter = null,
        SearchViewModel? resultView = null)
    {
        if (visibleCount > 0)
        {
            return Hidden;
        }

        // The folder can keep loading behind a search, Flat view or collection.
        if (searching)
        {
            return EmptyResults(resultView);
        }

        if (listingInProgress)
        {
            return VisibleState("Loading…", "Reading this folder");
        }

        if (!string.IsNullOrWhiteSpace(errorMessage))
        {
            return VisibleState("Can't open this folder", errorMessage.Trim());
        }

        if (!string.IsNullOrWhiteSpace(filterQuery))
        {
            return VisibleState("No items match this filter", "Clear the filter or try another name");
        }

        if (!string.IsNullOrWhiteSpace(activeLabelFilter))
        {
            return VisibleState(
                $"No items labeled \"{activeLabelFilter}\"",
                "Clear the label filter or choose another label in the sidebar");
        }

        if (string.IsNullOrEmpty(path))
        {
            return VisibleState("Select a folder", "Choose a location from the sidebar or path bar");
        }

        if (rawCount > 0 && !showHidden)
        {
            return VisibleState(
                "Only hidden items here",
                string.IsNullOrWhiteSpace(toggleHiddenShortcut)
                    ? "Use View to show hidden files"
                    : $"Press {toggleHiddenShortcut} to show hidden files");
        }

        if (PathRules.IsRecycleBinPath(path))
        {
            return VisibleState("The Recycle Bin is empty", "");
        }

        return VisibleState(
            "This folder is empty",
            string.IsNullOrWhiteSpace(newFolderShortcut)
                ? "Drop files here, or use New to create a folder"
                : $"Drop files here, or press {newFolderShortcut} to create a folder");
    }

    private static EmptyPaneState EmptyResults(SearchViewModel? view)
    {
        if (view?.CanCancel == true)
        {
            return VisibleState(view.Source switch
            {
                ResultSource.Collection => "Opening collection…",
                ResultSource.FlatView => "Reading subfolders…",
                _ => "Searching…",
            }, "");
        }

        if (view is { SourceCount: > 0, ResultCount: 0 })
        {
            return VisibleState("No items match these filters", "Clear the result filter and choose All items");
        }

        return view?.Source switch
        {
            ResultSource.Collection => VisibleState("No items to show in this collection", "Refresh to check the files again"),
            ResultSource.FlatView => VisibleState("No items in Flat view", "Try another folder"),
            _ => VisibleState("No search results", "Try a different query or path"),
        };
    }

    private static EmptyPaneState VisibleState(string title, string hint)
    {
        return new EmptyPaneState
        {
            Visible = true,
            Title = title,
            Hint = hint,
        };
    }
}
