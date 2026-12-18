using SimpleFile.Ipc;

namespace SimpleFile.Core;

public sealed partial class SearchViewModel
{
    // An order vector of 250,000 rows is under 2 MiB. Paths are streamed in batches.
    public const int FlatViewLimit = 250_000;
    public ResultSource Source { get; private set; }
    public int ViewVersion { get; private set; }
    public ResultProjection Projection { get; private set; } = new();
    public int SourceCount { get; private set; }
    public string? CollectionId { get; private set; }
    public string? CollectionName { get; private set; }
    private CancellationTokenSource? _projecting;
    private ResultProjection? _requested;
    private string? _filterProblem;
    internal string ResultNotice => _filterProblem is null ? CoverageNote
        : CoverageNote.Length == 0 ? _filterProblem : $"{_filterProblem} · {CoverageNote}";
    internal ResultProjection RequestedProjection => _requested ?? Projection;

    public Task StartFlatViewAsync(PaneId pane, Action<Action> dispatchToUi)
    {
        if (_workspace.FileOps is null) return Task.CompletedTask;
        pane = _workspace.Normalize(pane);
        var root = _workspace.Pane(pane).Path;
        var id = NextSearchId("flat");
        var options = new SearchOptions
        {
            SearchId = id,
            Query = "*",
            SearchPath = root,
            IncludeHidden = _workspace.ShowHiddenFiles,
            MaxDepth = 1024,
            MaxResults = FlatViewLimit,
        };
        return RunAsync(_workspace, pane, id, root, options, "Flat view", "Reading subfolders…", dispatchToUi,
            allowIndex: false, flat: true);
    }

    private void ResetProjection(ResultSource source)
    {
        _projecting?.Cancel();
        _projecting = null;
        _requested = null;
        _filterProblem = null;
        _stream?.Close();
        _stream = null;
        _snapshot = [];
        Projection = source == ResultSource.FlatView ? new(ResultKind.Files) : new();
        Source = source;
        ViewVersion++;
        SourceCount = 0;
        CollectionId = null;
        CollectionRevision = Guid.Empty;
        CollectionName = null;
    }

    public async Task RefreshResultsAsync(Action<Action> dispatchToUi)
    {
        if (!IsActive || _executed is not { } template || CanCancel) return;
        var projection = RequestedProjection;
        var version = ViewVersion;
        var id = NextSearchId("rescan");
        var options = SearchOptionsFactory.ForRun(template, id, template.SearchPath);
        var flat = Source == ResultSource.FlatView;
        await RunAsync(_workspace, Pane, id, template.SearchPath, options, flat ? "Flat view" : "Search",
            "Refreshing…", dispatchToUi, allowIndex: _useIndex && !flat, flat: flat);
        if (version + 1 == ViewVersion && !CanCancel && projection != Projection)
        {
            ViewVersion++;
            await ApplyProjectionAsync(projection);
        }
    }

    /// <summary>Show an ordered snapshot in the pane without replacing its underlying folder.</summary>
    public Task OpenCollectionAsync(PaneId pane, FileCollection collection, ResultProjection? projection = null,
        CollectionReader? reader = null) =>
        ShowCollectionAsync(pane, collection.Id.ToString("N"), collection.Name, collection.Revision,
            projection ?? new(), (progress, token) => (reader ?? new()).ReadAsync(collection, progress, token));

    public Guid CollectionRevision { get; private set; }

    private async Task ShowCollectionAsync(PaneId pane, string id, string name, Guid revision, ResultProjection projection,
        Func<IProgress<int>, CancellationToken, Task<CollectionReport>> read)
    {
        var intent = ++_intent;
        pane = _workspace.Normalize(pane);
        var folder = _workspace.Pane(pane).Path;
        await CancelCurrentAsync();
        if (intent != _intent || folder != _workspace.Pane(pane).Path) return;
        using var source = new CancellationTokenSource();
        _searchCts = source;
        _activeSearchId = null;
        ResetProjection(ResultSource.Collection);
        Projection = projection;
        CollectionId = id;
        CollectionRevision = revision;
        CollectionName = name;
        Pane = pane;
        _paneAtStart = folder;
        _searchRoot = null;
        _useIndex = false;
        _executed = null;
        IsActive = true;
        CanCancel = true;
        CoverageNote = "";
        StatusText = $"Opening {name}…";
        RaiseResultsChanged();
        bool Current() => _searchCts == source && intent == _intent && !source.IsCancellationRequested
            && _workspace.Pane(pane).Path == folder;
        var progress = new Progress<int>(done =>
        {
            if (Current()) StatusText = $"{name} · Checked {done:N0} paths";
        });
        try
        {
            var found = await read(progress, source.Token);
            if (!Current()) return;
            var first = _workspace.Settings.KeepFoldersOnTop;
            var natural = _workspace.Settings.NaturalSort;
            var filtered = await Task.Run(() => projection.Apply(found.Available, first, natural, source.Token, _workspace.Annotations.Index, _workspace.FileTags), source.Token);
            if (!Current()) return;
            _snapshot = found.Available;
            SourceCount = _snapshot.Length;
            Results = filtered;
            _filterProblem = filtered.Length == 0 ? projection.FilterError : null;
            CoverageNote = found.Coverage;
            StatusText = $"{name} · {filtered.Length:N0} of {SourceCount:N0} available";
            ResultsChanged?.Invoke(this, new SearchResultsChangedEventArgs(Pane, Results));
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (Current())
            {
                CoverageNote = "Couldn’t check paths. Refresh to try again.";
                MessageRequested?.Invoke(this, new ViewModelMessageEventArgs("Open collection", error.Message));
            }
        }
        finally
        {
            if (_searchCts == source)
            {
                _searchCts = null;
                if (source.IsCancellationRequested)
                {
                    CoverageNote = "Cancelled. Refresh to try again.";
                    StatusText = "Collection cancelled";
                }
                CanCancel = false;
            }
        }
    }

    /// <summary>Never publish delayed work over a newer query, projection or navigation.</summary>
    public async Task ApplyProjectionAsync(ResultProjection next)
    {
        if (!IsActive || CanCancel) return;
        if (next.Sort.Length > 0 && !ResultProjection.Sortable(next.Sort))
        {
            StatusText = "Sort results by name, type, extension, size, date modified, parent, path, labels, rating or note.";
            return;
        }

        _projecting?.Cancel();
        using var source = new CancellationTokenSource();
        _projecting = source;
        var token = source.Token;
        _requested = next;
        var rows = _snapshot;
        var foldersFirst = _workspace.Settings.KeepFoldersOnTop;
        var natural = _workspace.Settings.NaturalSort;
        try
        {
            var filtered = await Task.Run(() => next.Apply(rows, foldersFirst, natural, token, _workspace.Annotations.Index, _workspace.FileTags), token);
            if (_projecting != source || token.IsCancellationRequested || !IsActive || CanCancel) return;
            Projection = next;
            _filterProblem = filtered.Length == 0 ? next.FilterError : null;
            Results = filtered;
            ResultsChanged?.Invoke(this, new SearchResultsChangedEventArgs(Pane, Results));
            StatusText = _filterProblem ?? $"{filtered.Length:N0} of {rows.Length:N0} item{(rows.Length == 1 ? "" : "s")}";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (_projecting == source)
            {
                _projecting = null;
                _requested = null;
            }
        }
    }
}
