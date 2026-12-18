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
    private int _intent;
    private readonly SearchProvider _provider = new();
    private SearchResultStream? _stream;
    internal TimeSpan ScopeTimeout { get => _provider.ScopeTimeout; set => _provider.ScopeTimeout = value; }
    internal TimeSpan ProviderTimeout { get => _provider.ProviderTimeout; set => _provider.ProviderTimeout = value; }
    private bool _useIndex;
    // Filters and sorts share the last published array, including folders hidden by Flat view.
    private SearchResult[] _snapshot = [];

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
    public IReadOnlyList<SearchResult> Results { get; private set; } = [];

    public string? Root => _searchRoot;
    // Private copy of the submitted criteria. Consumers get another copy, never the mutable run object.
    private SearchOptions? _executed;
    public string ExecutedQuery => _executed?.Query ?? "";
    internal bool IsAdvanced => _executed?.Rules != null;
    internal string SearchSummary
    {
        get
        {
            if (_executed?.Rules is not { Text.Length: > 0 } rules) return ExecutedQuery;
            var label = (rules.LineSearch, rules.TextRegex) switch
            {
                (true, true) => "Line pattern",
                (false, true) => "Text pattern",
                (true, false) => "Line contains",
                _ => "Contains",
            };
            var text = $"{label} “{rules.Text}”";
            return ExecutedQuery == "*" && rules.Mode == "wildcard" ? text : $"{ExecutedQuery} · {text}";
        }
    }

    internal static string FormatResultCount(int count) => count == 1 ? "1 result" : $"{count:N0} results";

    internal Task FindFilesAsync(SearchOptions criteria, PaneId pane, Action<Action> dispatchToUi)
    {
        var id = NextSearchId("find");
        var options = SearchOptionsFactory.ForRun(criteria, id, _workspace.Pane(pane).Path);
        return RunAsync(_workspace, pane, id, options.SearchPath, options, "Find files", "Searching…", dispatchToUi, allowIndex: false);
    }

    public SearchOptions OptionsToSave() => Source == ResultSource.Collection ? new SearchOptions { Query = "" }
        : _executed is { } options
        ? SearchOptionsFactory.ForRun(options, null, options.SearchPath)
        : FolderOptions(_workspace.Active.Path, null);

    private SearchOptions FolderOptions(string root, string? searchId) => new()
    {
        Query = Query.Trim(),
        SearchPath = root,
        CaseSensitive = false,
        IncludeHidden = _workspace.ShowHiddenFiles,
        MaxResults = 1000,
        MaxDepth = 10,
        SearchId = searchId,
        ContentSearch = ContentSearch,
    };

    /// <summary>
    /// True when the last search was served by the Windows Search Index
    /// rather than the Rust backend filesystem traversal.
    /// </summary>
    public bool UseIndex => _useIndex;

    public int ResultCount => Results.Count;

    public string CoverageNote { get; private set; } = "";

    internal static string CoverageText(SearchOptions options, int count, bool indexed)
    {
        var information = new List<string>();
        var report = options.Coverage;
        if (count >= (options.MaxResults ?? 1000) || report?.Limited == true)
            information.Add(indexed ? "Index limit reached" : "Result limit reached");
        if (report?.DepthExcluded > 0)
            information.Add(indexed
                ? report.DepthExcluded == 1 ? "1 deeper result excluded" : $"{report.DepthExcluded:N0} deeper results excluded"
                : report.DepthExcluded == 1 ? "1 deeper folder skipped" : $"{report.DepthExcluded:N0} deeper folders skipped");
        if (report?.Unreadable > 0) information.Add($"{report.Unreadable:N0} unreadable");
        if (report?.ContentSkipped > 0)
            information.Add(report.ContentSkipped == 1 ? "Skipped text in 1 file" : $"Skipped text in {report.ContentSkipped:N0} files");
        return string.Join(" · ", information);
    }

    /// <summary>Rerun the exact displayed search with revised bounds, even for a saved search in another folder.</summary>
    public Task RefineAsync(SearchOptions criteria, bool walk, Action<Action> dispatchToUi)
    {
        if (_executed is null || !IsActive || _workspace.FileOps is null) return Task.CompletedTask;
        var id = NextSearchId("refine");
        var options = SearchOptionsFactory.ForRun(criteria, id, _executed.SearchPath);
        options.SearchPath = _executed.SearchPath;
        options.Query = _executed.Query;
        return RunAsync(_workspace, Pane, id, options.SearchPath, options, "Search", "Searching…", dispatchToUi,
            allowIndex: !walk && Source != ResultSource.FlatView, flat: Source == ResultSource.FlatView);
    }

    public SearchViewModel(ExplorerWorkspace workspace)
    {
        _workspace = workspace;
    }

    /// <summary>
    /// Overridable delegate for checking whether a path is indexed by the
    /// Windows Search Indexer. Defaults to <see cref="FileOperationService.IsPathIndexed"/>.
    /// Tests can replace this to control index routing.
    /// </summary>
    internal Func<string, bool> IsPathIndexedCheck
    {
        get => _provider.IsPathIndexed;
        set => _provider.IsPathIndexed = value;
    }

    /// <summary>
    /// Asks the Windows Search index. Null asks it through the workspace's file operations; tests replace it.
    /// </summary>
    internal Func<SearchOptions, Action<SearchResult[]>?, Action<int>?, CancellationToken, Task<SearchResult[]>>? IndexSearch
    {
        get => _provider.IndexSearch;
        set => _provider.IndexSearch = value;
    }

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
            var intent = ++_intent;
            await CancelCurrentAsync();
            if (intent == _intent) ClearState();
            return;
        }

        var root = workspace.Pane(pane).Path;
        var searchId = NextSearchId("search");
        var options = FolderOptions(root, searchId);

        await RunAsync(
            workspace,
            pane,
            searchId,
            root,
            options,
            "Search",
            $"Searching {root}…",
            dispatchToUi);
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
        await RunAsync(
            workspace,
            pane,
            searchId,
            options.SearchPath,
            options,
            "Smart folder",
            "Searching smart folder…",
            dispatchToUi);
    }

    /// <summary>
    /// Cancels any running search by its backend search ID.
    /// </summary>
    public Task CancelActiveAsync()
    {
        _intent++;
        return CancelCurrentAsync();
    }

    private async Task CancelCurrentAsync()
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
            if (_activeSearchId == searchId) StatusText = "Search cancelled";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            if (_activeSearchId == searchId)
                MessageRequested?.Invoke(this, new ViewModelMessageEventArgs("Cancel search", exception.Message));
        }
        finally
        {
            // A search started while the backend answered is not this one's to clear: its results would be dropped.
            if (_activeSearchId == searchId)
            {
                FinishRun(searchId);
            }
        }
    }

    /// <summary>
    /// Resets all search state. A search that is still running is also stopped in the file service, without
    /// waiting for its answer: cancelling the wait here does not stop the walk there.
    /// </summary>
    public void ClearState(bool notifyHost = true)
    {
        _intent++;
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
        _executed = null;
        ResetProjection(ResultSource.Search);
        CoverageNote = "";
        _searchCts?.Cancel();
        _searchCts = null;
        _activeSearchId = null;
        _useIndex = false;
        Results = [];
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
        bool allowIndex = true,
        bool flat = false)
    {
        var intent = ++_intent;
        // A smart folder can target a different root. Track the pane itself while the previous run stops.
        var folder = workspace.Pane(pane).Path;
        await CancelCurrentAsync();
        if (intent != _intent || !ReferenceEquals(_workspace, workspace) || workspace.FileOps is null
            || folder != workspace.Pane(pane).Path)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _searchCts = cts;
        ResetProjection(flat ? ResultSource.FlatView : ResultSource.Search);
        _useIndex = false;
        CoverageNote = "";
        _activeSearchId = searchId;
        IsActive = true;
        Pane = pane;
        _searchRoot = root;
        _paneAtStart = folder;
        _executed = SearchOptionsFactory.ForRun(options, null, root);
        CanCancel = true;
        StatusText = initialStatus;
        RaiseResultsChanged();

        bool Current() => intent == _intent && _activeSearchId == searchId && !cts.IsCancellationRequested;

        SearchResultStream BeginAttempt(bool indexed)
        {
            if (!Current()) throw new OperationCanceledException(cts.Token);
            var fallback = _stream is not null;
            _stream?.Close();
            var label = flat ? "Reading subfolders…" : indexed ? "Searching index…" : "Searching…";
            var stream = new SearchResultStream(dispatchToUi,
                attempt => ReferenceEquals(_stream, attempt) && Current(),
                count => StatusText = $"{label} {FormatResultCount(count)}",
                RaiseResultsChanged, cts.Token);
            _stream = stream;
            _useIndex = indexed;
            StatusText = label;
            if (fallback && Current()) RaiseResultsChanged();
            return stream;
        }

        try
        {
            var results = await _provider.RunAsync(workspace.FileOps, options, allowIndex, BeginAttempt, cts.Token);
            if (!Current()) return;
            _stream?.Close();
            CoverageNote = CoverageText(options, results.Length, _useIndex);
            var completeLabel = flat ? "Flat view" : _useIndex ? "Index search complete" : "Search complete";
            StatusText = CoverageNote.Length == 0
                ? $"{completeLabel} · {FormatResultCount(results.Length)}"
                : $"{FormatResultCount(results.Length)} · {CoverageNote} · Adjust search to rescan";
            if (Current()) RaiseResultsChanged(results);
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
            if (Current())
            {
                StatusText = "Search failed";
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

        var intent = _intent;
        var partial = _stream?.Close(keepPartial: true);
        _stream = null;
        _activeSearchId = null;
        CanCancel = false;
        // Property change handlers can start another search or clear the pane.
        if (partial is not null && intent == _intent) RaiseResultsChanged(partial);
    }

    private string NextSearchId(string prefix) =>
        $"{prefix}_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}_{Interlocked.Increment(ref _searchCounter)}";

    private void RaiseResultsChanged(SearchResult[]? completed = null)
    {
        _snapshot = completed ?? [];
        SourceCount = _snapshot.Length;
        Results = Source == ResultSource.FlatView && Array.Exists(_snapshot, static row => row.IsDir)
            ? _snapshot.Where(static row => !row.IsDir).ToArray()
            : _snapshot;
        ResultsChanged?.Invoke(this, new SearchResultsChangedEventArgs(Pane, Results));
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
