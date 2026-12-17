using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// Per-pane listing, history, and tabs. Mirrors primary vs secondary fields
/// in frontend/src/lib/app/core.ts.
/// </summary>
public sealed class ExplorerPane
{
    public ExplorerPane(PaneId id)
    {
        Id = id;
    }

    public PaneId Id { get; }

    public string Path { get; set; } = "";
    public List<FileEntry> Entries { get; set; } = [];
    public List<string> History { get; } = [];
    public int HistoryIndex { get; set; } = -1;
    public List<FileTab> Tabs { get; } = [];
    public string? ActiveTabId { get; set; }
    public string? SelectedPath { get; set; }
    public bool IsNavigating { get; set; }
    public bool ListingInProgress { get; set; }
    internal FolderOpen? Opening { get; set; }
    internal FolderVisit? Visit { get; set; }
    internal FolderOpenProblem? OpenProblem { get; set; }
    internal string? RefreshError { get; set; }
    internal bool HasCompleteSnapshot => OpenProblem is null && RefreshError is null && !ListingInProgress && !IsNavigating;
    public bool CanStopOpening => Opening is not null;

    internal string? ReturnFolder =>
        (Opening?.HistoryMode ?? OpenProblem?.HistoryMode) == HistoryMode.Push
        && HistoryIndex >= 0 && HistoryIndex < History.Count && !PathRules.SameListedPath(Path, History[HistoryIndex])
            ? History[HistoryIndex] : null;

    internal string RetireListingView()
    {
        var old = ListingViewId;
        ListingViewId = "pane-" + Guid.NewGuid().ToString("N");
        ListingViewController.DetachLocked(this);
        return old;
    }
    public bool PathIsNetwork { get; set; }
    public string View { get; set; } = "details";
    public int IconSize { get; set; } = 16;
    public string SortBy { get; set; } = "name";

    internal FileAnnotations? Annotations { get; init; }
    internal WorkspaceTagController? Tags { get; init; }
    private Dictionary<string, Tag[]>? _cachedTags;

    internal DisplayRules Rules { get; private set; } = DisplayRules.Empty;

    internal void SetRules(DisplayRules rules)
    {
        if (!ReferenceEquals(Rules, rules))
        {
            Rules = rules;
            _cachedVisibleEntries = null;
        }
        if (DisplayRule.IsColumn(SortBy) && !rules.HasColumn(SortBy))
        {
            SortBy = "name";
            SortAscending = true;
        }
    }
    public bool SortAscending { get; set; } = true;

    /// <summary>
    /// The plugin decorations of the folder shown, set under the workspace gate together with
    /// <see cref="BumpContentVersion"/>. The navigation publish sets them with the listing; late results and
    /// invalidations replace them later (<see cref="ExplorerWorkspace.ApplyLateDecorations"/>).
    /// </summary>
    public PaneDecorations Decorations { get; set; } = PaneDecorations.Empty;

    /// <summary>The name of this pane's view in the service: one view per pane, replaced on each navigation.</summary>
    internal string ListingViewId { get; private set; } = "pane-" + Guid.NewGuid().ToString("N");

    /// <summary>
    /// The service-held view <see cref="Entries"/> are the first rows of, or null when the folder was listed whole
    /// and the pane sorts and filters it itself. Set and read under the workspace gate.
    /// </summary>
    internal PaneListing? Listing { get; set; }

    /// <summary>
    /// The view of the folder shown failed (the service restarted, or a page could not be read): until the next
    /// navigation the folder is listed whole instead. Under the workspace gate.
    /// </summary>
    internal bool ListingViewUnavailable { get; set; }

    /// <summary>
    /// Changes whenever the pane's rows are replaced as a whole (a navigation, a re-sort, a fallback), so a page
    /// read for the rows before is dropped. Under the workspace gate.
    /// </summary>
    internal int ListingEpoch { get; set; }

    /// <summary>
    /// Row changes that arrived for this pane's view while a navigation had not yet published its rows; the publish
    /// applies the ones that follow from its page. Under the workspace gate.
    /// </summary>
    internal List<ListingViewDelta> PendingListingDeltas { get; } = [];

    /// <summary>
    /// The entries of this pane's folder that were renamed from outside since the window last asked: what the
    /// window holds by path (its selected rows) follows them. Under the workspace gate.
    /// </summary>
    internal List<PathRename> RenamedPaths { get; } = [];

    /// <summary>The rows the folder shows: every row of the service's view, including those not read yet.</summary>
    public int TotalEntryCount => Listing is { } listing ? Math.Max(listing.Total, Entries.Count) : Entries.Count;

    /// <summary>The decoration request whose result <see cref="Decorations"/> holds (under the workspace gate).</summary>
    internal long AppliedDecorationRequest { get; set; }

    /// <summary>Whether that result was the request's late merge, which supersedes its own budget-cut result.</summary>
    internal bool AppliedDecorationLate { get; set; }

    /// <summary>The token of the newest decoration request; it is cancelled when a newer request starts.</summary>
    internal CancellationToken DecorationCancellation => _decorationCancellation?.Token ?? CancellationToken.None;

    private int _navigationToken;
    private int _contentVersion;
    private long _decorationRequest;
    private CancellationTokenSource? _decorationCancellation;

    private IReadOnlyList<FileEntry>? _cachedVisibleEntries;
    private List<FileEntry>? _cachedEntriesRef;
    private int _cachedEntriesCount = -1;
    private int _cachedContentVersion = -1;
    private string _cachedSortBy = "";
    private bool _cachedSortAscending;
    private bool _cachedShowHidden;
    private string _cachedFilterQuery = "";
    private bool _cachedKeepFoldersOnTop;
    private bool _cachedNaturalSort = true;

    public int NextNavigationToken()
    {
        var token = Interlocked.Increment(ref _navigationToken);
        if (Opening is { } old)
        {
            Opening = null;
            old.Stop();
            // A pane swap can retire this read without starting a new one.
            OpenProblem = old.Stopped;
            IsNavigating = ListingInProgress = false;
            Entries = [];
            SelectedPath = null;
        }
        return token;
    }

    public int NavigationToken => Volatile.Read(ref _navigationToken);

    public int ContentVersion => Volatile.Read(ref _contentVersion);

    public int BumpContentVersion() => Interlocked.Increment(ref _contentVersion);

    /// <summary>
    /// Takes the next decoration request number (under the workspace gate) and cancels the previous request, whose
    /// result could only be dropped now. The callbacks of that cancellation run on the thread pool, never under the gate.
    /// </summary>
    internal long NextDecorationRequest()
    {
        var previous = _decorationCancellation;
        _decorationCancellation = new CancellationTokenSource();
        if (previous is not null)
        {
            _ = previous.CancelAsync();
        }

        return ++_decorationRequest;
    }

    /// <summary>The decoration text of <paramref name="path"/>, which the status column shows and sorts by.</summary>
    internal string? DecorationTextFor(string path) => Decorations.For(path)?.Text;

    /// <summary>
    /// True while the pane measures folder sizes itself: the size column then sorts by sizes the service never
    /// sees, so the pane sorts it. Set by the workspace under the gate.
    /// </summary>
    internal bool ListingSortsFolderSizes { get; set; }

    public bool CanGoBack => HistoryIndex > 0 || ReturnFolder is not null;
    public bool CanGoForward => HistoryIndex >= 0 && HistoryIndex < History.Count - 1;
    public bool CanGoUp => PathRules.GetParentPath(Path) is not null;

    public IReadOnlyList<BreadcrumbSegment> Breadcrumbs => BreadcrumbBuilder.FromPath(Path);

    public IReadOnlyList<FileEntry> VisibleEntries(
        string sortBy,
        bool sortAscending,
        bool showHidden,
        string filterQuery,
        bool keepFoldersOnTop = true,
        bool naturalSort = true)
    {
        var entries = Entries;
        var count = entries.Count;
        var version = ContentVersion;
        var normalizedFilter = filterQuery ?? "";
        var normalizedSortBy = sortBy ?? "name";

        // The service already sorted and filtered these rows this way (or was just asked to): nothing to do here.
        if (Listing is { } listing
            && PaneListing.IsServiceSortColumn(normalizedSortBy, ListingSortsFolderSizes)
            && listing.ShowsOrAwaits(new ListingViewRequest
            {
                ViewId = listing.ViewId,
                Path = listing.Path,
                SortBy = PaneListing.ServiceSortColumn(normalizedSortBy),
                SortAscending = sortAscending,
                FoldersFirst = keepFoldersOnTop,
                IncludeHidden = showHidden,
                Filter = normalizedFilter,
                Locale = listing.Request.Locale,
                NumericNames = naturalSort,
            }))
        {
            return entries;
        }

        if (_cachedVisibleEntries is not null
            && ReferenceEquals(_cachedEntriesRef, entries)
            && _cachedEntriesCount == count
            && _cachedContentVersion == version
            && ReferenceEquals(_cachedTags, Tags?.FileTags)
            && string.Equals(_cachedSortBy, normalizedSortBy, StringComparison.OrdinalIgnoreCase)
            && _cachedSortAscending == sortAscending
            && _cachedShowHidden == showHidden
            && string.Equals(_cachedFilterQuery, normalizedFilter, StringComparison.Ordinal)
            && _cachedKeepFoldersOnTop == keepFoldersOnTop
            && _cachedNaturalSort == naturalSort)
        {
            return _cachedVisibleEntries;
        }

        // Only local sorts need every annotation. A virtual list resolves only the rows it draws.
        var labels = Tags?.FileTags;
        if (normalizedSortBy is "rating" or "note" or "labels" || Rules.HasColumn(normalizedSortBy))
        {
            var annotations = Annotations?.Index;
            foreach (var entry in entries)
            {
                if (annotations != null) entry.Annotation = annotations.Find(entry.Path);
                if (labels != null) entry.Labels = labels.GetValueOrDefault(entry.Path);
            }
        }

        var computed = Rules.HasColumn(normalizedSortBy)
            ? Rules.Sort(normalizedSortBy, EntryPresentation.FilterEntries(entries, normalizedFilter, showHidden),
                sortAscending, keepFoldersOnTop, naturalSort)
            : EntryPresentation.VisibleEntries(entries, normalizedFilter, showHidden, normalizedSortBy,
                sortAscending, keepFoldersOnTop, DecorationTextFor, naturalSort);

        _cachedEntriesRef = entries;
        _cachedEntriesCount = count;
        _cachedContentVersion = version;
        _cachedTags = labels;
        _cachedSortBy = normalizedSortBy;
        _cachedSortAscending = sortAscending;
        _cachedShowHidden = showHidden;
        _cachedFilterQuery = normalizedFilter;
        _cachedKeepFoldersOnTop = keepFoldersOnTop;
        _cachedNaturalSort = naturalSort;
        _cachedVisibleEntries = computed;
        return computed;
    }

    public IReadOnlyList<FileEntry> VisibleEntries(
        bool showHidden,
        string filterQuery,
        bool keepFoldersOnTop = true,
        bool naturalSort = true)
    {
        return VisibleEntries(SortBy, SortAscending, showHidden, filterQuery, keepFoldersOnTop, naturalSort);
    }

    public IReadOnlyList<FileEntry> VisibleViewportEntries(
        string sortBy,
        bool sortAscending,
        bool showHidden,
        string filterQuery,
        bool keepFoldersOnTop = true,
        int progressiveViewportLimit = EntryPresentation.DefaultProgressiveViewportCount,
        bool naturalSort = true)
    {
        if (!ListingInProgress)
        {
            return VisibleEntries(sortBy, sortAscending, showHidden, filterQuery, keepFoldersOnTop, naturalSort);
        }

        return EntryPresentation.VisibleViewportEntries(
            Entries,
            filterQuery ?? "",
            showHidden,
            sortBy ?? "name",
            sortAscending,
            keepFoldersOnTop,
            listingInProgress: true,
            progressiveViewportLimit: progressiveViewportLimit,
            decorationText: DecorationTextFor,
            naturalSort: naturalSort);
    }

    public IReadOnlyList<FileEntry> VisibleViewportEntries(
        bool showHidden,
        string filterQuery,
        bool keepFoldersOnTop = true,
        int progressiveViewportLimit = EntryPresentation.DefaultProgressiveViewportCount,
        bool naturalSort = true)
    {
        return VisibleViewportEntries(
            SortBy,
            SortAscending,
            showHidden,
            filterQuery,
            keepFoldersOnTop,
            progressiveViewportLimit,
            naturalSort);
    }

    public void ApplyViewDefaults(UiSettings settings)
    {
        View = UiSettings.NormalizeDefaultView(settings.DefaultView);
        IconSize = UiSettings.NormalizeIconSize(settings.DefaultIconSize);
        SortBy = "name";
        SortAscending = true;
    }

    public void SetView(string view)
    {
        View = UiSettings.NormalizeDefaultView(view);
    }

    public void SetIconSize(int iconSize)
    {
        IconSize = UiSettings.NormalizeIconSize(iconSize);
    }

    public void SetSort(string sortBy)
    {
        if (string.Equals(SortBy, sortBy, StringComparison.OrdinalIgnoreCase))
        {
            SortAscending = !SortAscending;
        }
        else
        {
            SortBy = sortBy;
            SortAscending = true;
        }
    }

    public void CopyViewOptionsFrom(ExplorerPane source)
    {
        View = source.View;
        IconSize = source.IconSize;
        SortBy = source.SortBy;
        SortAscending = source.SortAscending;
    }

    public void RecordHistory(string path, HistoryMode mode)
    {
        if (mode == HistoryMode.None)
        {
            return;
        }

        if (mode == HistoryMode.ReplaceCurrent && HistoryIndex >= 0)
        {
            History[HistoryIndex] = path;
            return;
        }

        // Windows paths are compared without regard to case, so a path that differs from the
        // current entry only in case or in a trailing separator adds no entry.
        if (HistoryIndex >= 0 && HistoryIndex < History.Count && PathRules.PathsEqual(History[HistoryIndex], path))
        {
            return;
        }

        if (HistoryIndex + 1 < History.Count)
        {
            History.RemoveRange(HistoryIndex + 1, History.Count - HistoryIndex - 1);
        }

        History.Add(path);
        HistoryIndex = History.Count - 1;
    }

    public void SyncActiveTab()
    {
        if (string.IsNullOrEmpty(Path))
        {
            return;
        }

        var tabId = ActiveTabId ?? $"tab-{Id.ToString().ToLowerInvariant()}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
        var tab = new FileTab
        {
            Id = tabId,
            Path = Path,
            Title = PathRules.Basename(Path),
            History = [.. History],
            HistoryIndex = HistoryIndex,
        };

        var index = Tabs.FindIndex(candidate => candidate.Id == tabId);
        if (index >= 0)
        {
            tab.Pinned = Tabs[index].Pinned;
            tab.Options = Tabs[index].Options;
            Tabs[index] = tab;
        }
        else
        {
            Tabs.Add(tab);
        }

        ActiveTabId = tabId;
    }

    public static FileTab CreateTab(string path)
    {
        return new FileTab
        {
            Id = $"tab-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{Random.Shared.Next():x}",
            Path = path,
            Title = PathRules.Basename(path),
            History = [path],
            HistoryIndex = 0,
        };
    }

    public void EnsureActiveTab(string? fallbackPath = null)
    {
        if (ActiveTabId is not null && Tabs.Any(tab => tab.Id == ActiveTabId))
        {
            return;
        }

        if (Tabs.Count > 0)
        {
            ActiveTabId = Tabs[0].Id;
            return;
        }

        var path = string.IsNullOrEmpty(Path) ? fallbackPath : Path;
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        var tab = CreateTab(path);
        if (History.Count > 0)
        {
            tab.History = [.. History];
            tab.HistoryIndex = HistoryIndex >= 0 && HistoryIndex < tab.History.Count
                ? HistoryIndex
                : tab.History.Count - 1;
        }

        Tabs.Add(tab);
        ActiveTabId = tab.Id;
    }

    // Keep the original tab and its history untouched. Browsing continues
    // in an ordinary, unpinned tab with the same Back and Forward stack.
    internal void LeaveLockedTab(string path)
    {
        var original = Tabs.Find(tab => tab.Id == ActiveTabId);
        if (original?.Options.Locked != true || PathRules.SameListedPath(path, original.Path)) return;
        var next = CreateTab(original.Path);
        next.History = [.. original.History];
        next.HistoryIndex = original.HistoryIndex;
        Tabs.Add(next);
        ApplyTabHistory(next);
    }

    public void ApplyTabHistory(FileTab tab)
    {
        History.Clear();
        History.AddRange(tab.History.Count > 0 ? tab.History : [tab.Path]);
        HistoryIndex = tab.HistoryIndex >= 0 && tab.HistoryIndex < History.Count
            ? tab.HistoryIndex
            : History.Count - 1;
        ActiveTabId = tab.Id;
    }

    public void SwapContents(ExplorerPane other)
    {
        (Path, other.Path) = (other.Path, Path);
        (Entries, other.Entries) = (other.Entries, Entries);
        (Decorations, other.Decorations) = (other.Decorations, Decorations);
        var history = History.ToList();
        var historyIndex = HistoryIndex;
        History.Clear();
        History.AddRange(other.History);
        HistoryIndex = other.HistoryIndex;
        other.History.Clear();
        other.History.AddRange(history);
        other.HistoryIndex = historyIndex;

        var tabs = Tabs.Select(tab => tab.Clone()).ToList();
        var activeTabId = ActiveTabId;
        Tabs.Clear();
        Tabs.AddRange(other.Tabs.Select(tab => tab.Clone()));
        ActiveTabId = other.ActiveTabId;
        other.Tabs.Clear();
        other.Tabs.AddRange(tabs);
        other.ActiveTabId = activeTabId;

        (View, other.View) = (other.View, View);
        (IconSize, other.IconSize) = (other.IconSize, IconSize);
        (SortBy, other.SortBy) = (other.SortBy, SortBy);
        (SortAscending, other.SortAscending) = (other.SortAscending, SortAscending);

        (Visit, other.Visit) = (other.Visit, Visit);
        (SelectedPath, other.SelectedPath) = (other.SelectedPath, SelectedPath);
        (PathIsNetwork, other.PathIsNetwork) = (other.PathIsNetwork, PathIsNetwork);
        (ListingViewId, other.ListingViewId) = (other.ListingViewId, ListingViewId);
        (Listing, other.Listing) = (other.Listing, Listing);
        (ListingViewUnavailable, other.ListingViewUnavailable) = (other.ListingViewUnavailable, ListingViewUnavailable);
        (ListingSortsFolderSizes, other.ListingSortsFolderSizes) = (other.ListingSortsFolderSizes, ListingSortsFolderSizes);
        (ListingInProgress, other.ListingInProgress) = (other.ListingInProgress, ListingInProgress);
        (OpenProblem, other.OpenProblem) = (other.OpenProblem, OpenProblem);
        (RefreshError, other.RefreshError) = (other.RefreshError, RefreshError);

        var pending = PendingListingDeltas.ToArray();
        PendingListingDeltas.Clear();
        PendingListingDeltas.AddRange(other.PendingListingDeltas);
        other.PendingListingDeltas.Clear();
        other.PendingListingDeltas.AddRange(pending);

        var renamed = RenamedPaths.ToArray();
        RenamedPaths.Clear();
        RenamedPaths.AddRange(other.RenamedPaths);
        other.RenamedPaths.Clear();
        other.RenamedPaths.AddRange(renamed);

        ListingEpoch++;
        other.ListingEpoch++;
        BumpContentVersion();
        other.BumpContentVersion();
        IsNavigating = false;
        other.IsNavigating = false;
    }
}
