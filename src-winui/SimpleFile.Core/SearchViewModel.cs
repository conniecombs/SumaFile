using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// ViewModel encapsulating all search-related state and logic previously scattered
/// across MainWindow.xaml.cs, MainWindow.Commands.cs, and the workspace sync loop.
/// Exposes observable properties that can be data-bound from XAML via {x:Bind}.
/// </summary>
public sealed partial class SearchViewModel : ObservableObject
{
    private readonly ExplorerWorkspace _workspace;

    [ObservableProperty]
    private bool _isActive;

    [ObservableProperty]
    private string _query = "";

    [ObservableProperty]
    private string _statusText = "";

    [ObservableProperty]
    private bool _canCancel;

    [ObservableProperty]
    private PaneId _pane = PaneId.Primary;

    [ObservableProperty]
    private bool _contentSearch;

    private string? _activeSearchId;
    private string? _searchRoot;
    // The folder the pane showed when the search started: the search goes when the pane moves away.
    private string? _paneAtStart;
    private CancellationTokenSource? _searchCts;
    private int _searchCounter;
    private bool _useIndex;
    private readonly List<SearchResult> _results = [];

    /// <summary>
    /// Raised when search results change and the host should update its file list.
    /// The event provides the current results snapshot for the active search pane.
    /// </summary>
    public event EventHandler<SearchResultsChangedEventArgs>? ResultsChanged;

    /// <summary>
    /// Raised when the search mode is cleared and the host should restore normal
    /// directory listing for the affected pane.
    /// </summary>
    public event EventHandler? Cleared;

    /// <summary>
    /// Raised when search work needs the host to surface a user-visible message.
    /// </summary>
    public event EventHandler<ViewModelMessageEventArgs>? MessageRequested;

    /// <summary>
    /// Current search results. Read-only snapshot for the host to render.
    /// </summary>
    public IReadOnlyList<SearchResult> Results => _results;

    public string? Root => _searchRoot;
    public string ExecutedQuery { get; private set; } = "";

    /// <summary>
    /// True when the last search was served by the Windows Search Index
    /// rather than the Rust backend filesystem traversal.
    /// </summary>
    public bool UseIndex => _useIndex;

    public int ResultCount => _results.Count;

    public SearchViewModel(ExplorerWorkspace workspace)
    {
        _workspace = workspace;
    }

    /// <summary>
    /// Overridable delegate for checking whether a path is indexed by the
    /// Windows Search Indexer. Defaults to <see cref="FileOperationService.IsPathIndexed"/>.
    /// Tests can replace this to control index routing.
    /// </summary>
    internal Func<string, bool> IsPathIndexedCheck { get; set; } = FileOperationService.IsPathIndexed;

    /// <summary>
    /// Asks the Windows Search index. Null asks it through the workspace's file operations; tests replace it.
    /// </summary>
    internal Func<SearchOptions, Action<SearchResult[]>?, Action<int>?, CancellationToken, Task<SearchResult[]>>? IndexSearch { get; set; }

    /// <summary>
    /// Returns true if the search is active on the given pane.
    /// Used by the sync loop to decide whether to show search results or directory entries.
    /// </summary>
    public bool IsActiveForPane(PaneId pane) => IsActive && Pane == pane;

    /// <summary>
    /// Checks whether the pane has moved away from the folder it showed when the search started, and clears search
    /// state if so. Called during workspace sync. Not the search's own folder: a smart folder searches its saved
    /// folder from wherever the pane is, and compared with that, its results went at the next sync.
    /// </summary>
    public bool CheckSearchRootDrift()
    {
        if (!IsActive || _paneAtStart is null)
        {
            return false;
        }

        var currentPath = _workspace.Pane(Pane).Path;
        if (!string.Equals(currentPath, _paneAtStart, StringComparison.OrdinalIgnoreCase))
        {
            ClearState();
            return true;
        }

        return false;
    }

    /// <summary>
    /// Starts a search with the current query text. If the query is empty,
    /// cancels any active search and clears state.
    ///
    /// When the target folder is included in the Windows Search Index crawl scope,
    /// the search runs against the indexer via OLE DB for near-instant results.
    /// Otherwise, it falls back to the Rust backend BFS traversal.
    /// </summary>
    /// <param name="requestedPane">Which pane to search in; defaults to active pane.</param>
    /// <param name="dispatchToUi">Callback to dispatch batch updates to the UI thread.</param>
    public async Task StartAsync(
        PaneId? requestedPane,
        Action<Action> dispatchToUi)
    {
        var workspace = _workspace;
        if (workspace.FileOps is null)
        {
            return;
        }

        var pane = workspace.Normalize(requestedPane ?? workspace.ActivePane);
        workspace.ActivatePane(pane);

        if (string.IsNullOrWhiteSpace(Query))
        {
            await CancelActiveAsync();
            ClearState();
            return;
        }

        var root = workspace.Pane(pane).Path;
        var searchId = NextSearchId("search");
        var options = new SearchOptions
        {
            Query = Query.Trim(),
            SearchPath = root,
            CaseSensitive = false,
            IncludeHidden = workspace.ShowHiddenFiles,
            MaxResults = 1000,
            MaxDepth = 10,
            SearchId = searchId,
            ContentSearch = ContentSearch,
        };

        // Check if the target path is in the Windows Search Index crawl scope.
        // If so, use the fast OLE DB index query; otherwise, fall back to
        // the Rust backend BFS traversal.
        var useIndex = !ContentSearch && IsPathIndexedCheck(root);
        _useIndex = useIndex;

        var statusPrefix = useIndex ? "Searching index" : "Searching";

        await RunAsync(
            workspace,
            pane,
            searchId,
            root,
            options,
            "Search",
            $"{statusPrefix} {root}...",
            dispatchToUi,
            useIndex);
    }

    /// <summary>
    /// Runs a smart folder search with pre-built options.
    /// </summary>
    public Task StartSmartFolderAsync(
        SmartFolder folder,
        Action<Action> dispatchToUi)
    {
        var pane = _workspace.ActivePane;
        return StartSmartFolderAsync(folder.SearchOptions, pane, dispatchToUi);
    }

    /// <summary>
    /// Runs a smart folder search with pre-built options.
    /// </summary>
    public async Task StartSmartFolderAsync(
        SearchOptions? template,
        PaneId pane,
        Action<Action> dispatchToUi)
    {
        var workspace = _workspace;
        if (workspace.FileOps is null)
        {
            return;
        }

        var root = template?.SearchPath;
        if (string.IsNullOrWhiteSpace(root))
        {
            root = workspace.Active.Path;
        }

        var searchId = NextSearchId("search");
        var options = SearchOptionsFactory.ForRun(template, searchId, root);
        var useIndex = !options.ContentSearch && IsPathIndexedCheck(options.SearchPath);
        _useIndex = useIndex;
        var statusPrefix = useIndex ? "Searching index" : "Searching";
        await RunAsync(
            workspace,
            pane,
            searchId,
            options.SearchPath,
            options,
            "Smart folder",
            $"{statusPrefix} smart folder...",
            dispatchToUi,
            useIndex);
    }

    /// <summary>
    /// Cancels any running search by its backend search ID.
    /// </summary>
    public async Task CancelActiveAsync()
    {
        var searchId = _activeSearchId;
        _searchCts?.Cancel();
        if (string.IsNullOrEmpty(searchId) || _workspace.FileOps is null)
        {
            CanCancel = false;
            return;
        }

        try
        {
            await _workspace.FileOps.CancelSearchAsync(searchId);
            StatusText = "Search cancelled";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            MessageRequested?.Invoke(this, new ViewModelMessageEventArgs("Cancel search", exception.Message));
        }
        finally
        {
            // A search started while the backend answered is not this one's to clear: its results would be dropped.
            if (_activeSearchId == searchId)
            {
                _activeSearchId = null;
                CanCancel = false;
            }
        }
    }

    /// <summary>
    /// Resets all search state. A search that is still running is also stopped in the file service, without
    /// waiting for its answer: cancelling the wait here does not stop the walk there.
    /// </summary>
    public void ClearState(bool notifyHost = true)
    {
        var running = _activeSearchId;
        if (!string.IsNullOrEmpty(running) && _workspace.FileOps is { } fileOps)
        {
            _ = StopInServiceAsync(fileOps, running);
        }

        IsActive = false;
        _searchRoot = null;
        _paneAtStart = null;
        // No search is shown any more, so none was run: "Save as smart folder" must not save this one's query
        // for whatever folder is shown next.
        ExecutedQuery = "";
        _searchCts?.Cancel();
        _searchCts = null;
        _activeSearchId = null;
        _useIndex = false;
        _results.Clear();
        CanCancel = false;
        if (notifyHost)
        {
            Cleared?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Tells the service to stop a search nobody waits for any more. A failure has no one to report to.</summary>
    private static async Task StopInServiceAsync(FileOperationService fileOps, string searchId)
    {
        try
        {
            await fileOps.CancelSearchAsync(searchId).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The search ends by itself at its result limit, or with the session.
        }
    }

    private async Task RunAsync(
        ExplorerWorkspace workspace,
        PaneId pane,
        string searchId,
        string root,
        SearchOptions options,
        string errorTitle,
        string initialStatus,
        Action<Action> dispatchToUi,
        bool useIndex = false)
    {
        await CancelActiveAsync();
        if (!ReferenceEquals(_workspace, workspace) || workspace.FileOps is null)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _searchCts = cts;
        _activeSearchId = searchId;
        IsActive = true;
        Pane = pane;
        _searchRoot = root;
        _paneAtStart = workspace.Pane(pane).Path;
        ExecutedQuery = options.Query ?? "";
        _results.Clear();
        CanCancel = true;
        StatusText = initialStatus;
        RaiseResultsChanged();

        var searchingLabel = useIndex ? "Searching index..." : "Searching...";
        var completeLabel = useIndex ? "Index search complete" : "Search complete";

        try
        {
            SearchResult[] results;

            if (useIndex)
            {
                try
                {
                    results = await SearchIndexAsync().ConfigureAwait(true);
                }
                catch (IndexSearchUnavailableException)
                {
                    // Nothing is known about what the index holds: walk the folder, as for one not indexed.
                    useIndex = false;
                    _useIndex = false;
                    searchingLabel = "Searching...";
                    completeLabel = "Search complete";
                    if (string.Equals(_activeSearchId, searchId, StringComparison.Ordinal))
                    {
                        _results.Clear();
                        StatusText = searchingLabel;
                        RaiseResultsChanged();
                    }

                    results = await SearchByWalkingAsync().ConfigureAwait(true);
                }
            }
            else
            {
                results = await SearchByWalkingAsync().ConfigureAwait(true);
            }

            Task<SearchResult[]> SearchIndexAsync()
            {
                var ask = IndexSearch ?? workspace.FileOps.SearchIndexAsync;
                // Fast path: query the Windows Search Indexer via OLE DB.
                // This bypasses the Rust backend IPC and returns near-instant
                // results for indexed locations.
                return ask(
                    options,
                    batch => dispatchToUi(() =>
                    {
                        if (!string.Equals(_activeSearchId, searchId, StringComparison.Ordinal))
                        {
                            return;
                        }

                        _results.AddRange(batch);
                        StatusText = $"{searchingLabel} {_results.Count} result(s)";
                        RaiseResultsChanged();
                    }),
                    count => dispatchToUi(() =>
                    {
                        if (string.Equals(_activeSearchId, searchId, StringComparison.Ordinal))
                        {
                            StatusText = $"{completeLabel}: {count} result(s)";
                        }
                    }),
                    cts.Token);
            }

            // Standard path: Rust backend BFS traversal via IPC.
            Task<SearchResult[]> SearchByWalkingAsync()
            {
                return workspace.FileOps.SearchAsync(
                    options,
                    batch => dispatchToUi(() =>
                    {
                        if (!string.Equals(_activeSearchId, searchId, StringComparison.Ordinal))
                        {
                            return;
                        }

                        _results.AddRange(batch);
                        StatusText = $"{searchingLabel} {_results.Count} result(s)";
                        RaiseResultsChanged();
                    }),
                    count => dispatchToUi(() =>
                    {
                        if (string.Equals(_activeSearchId, searchId, StringComparison.Ordinal))
                        {
                            StatusText = $"{completeLabel}: {count} result(s)";
                        }
                    }),
                    cts.Token);
            }

            if (string.Equals(_activeSearchId, searchId, StringComparison.Ordinal))
            {
                _results.Clear();
                _results.AddRange(results);
                StatusText = $"{completeLabel}: {results.Length} result(s)";
                RaiseResultsChanged();
            }
        }
        catch (OperationCanceledException)
        {
            if (string.Equals(_activeSearchId, searchId, StringComparison.Ordinal))
            {
                StatusText = "Search cancelled";
            }
        }
        catch (Exception exception)
        {
            if (string.Equals(_activeSearchId, searchId, StringComparison.Ordinal))
            {
                MessageRequested?.Invoke(this, new ViewModelMessageEventArgs(errorTitle, exception.Message));
            }
        }
        finally
        {
            if (ReferenceEquals(_searchCts, cts))
            {
                _searchCts = null;
            }

            cts.Dispose();
            FinishRun(searchId);
        }
    }

    private void FinishRun(string searchId)
    {
        if (!string.Equals(_activeSearchId, searchId, StringComparison.Ordinal))
        {
            return;
        }

        _activeSearchId = null;
        CanCancel = false;
    }

    private string NextSearchId(string prefix) =>
        $"{prefix}_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}_{Interlocked.Increment(ref _searchCounter)}";

    private void RaiseResultsChanged()
    {
        ResultsChanged?.Invoke(this, new SearchResultsChangedEventArgs(Pane, _results.ToArray()));
    }
}

public sealed class ViewModelMessageEventArgs : EventArgs
{
    public string Title { get; }

    public string Message { get; }

    public ViewModelMessageEventArgs(string title, string message)
    {
        Title = title;
        Message = message;
    }
}

/// <summary>
/// Event args carrying updated search results and the pane they belong to.
/// </summary>
public sealed class SearchResultsChangedEventArgs : EventArgs
{
    public PaneId Pane { get; }
    public IReadOnlyList<SearchResult> Results { get; }

    public SearchResultsChangedEventArgs(PaneId pane, IReadOnlyList<SearchResult> results)
    {
        Pane = pane;
        Results = results;
    }
}
