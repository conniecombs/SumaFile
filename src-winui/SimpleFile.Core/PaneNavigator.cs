using SimpleFile.Ipc;
using System.Diagnostics;

namespace SimpleFile.Core;

internal sealed class PaneNavigator
{
#if DEBUG
    internal Action<string>? Timing { get; set; }
    internal Func<string, CancellationToken, Task>? BeforeRead { get; set; }
#endif
    private readonly IExplorerBackend _backend;
    private readonly object _gate;
    private readonly Action _raiseChanged;

    public PaneNavigator(IExplorerBackend backend, object gate, Action raiseChanged)
    {
        _backend = backend;
        _gate = gate;
        _raiseChanged = raiseChanged;
    }

    /// <summary>
    /// Builds the view a pane wants for a folder (path, reload). Set by the workspace; while it is null, or the
    /// backend has no listing views, every folder is listed whole.
    /// </summary>
    public Func<ExplorerPane, string, bool, ListingViewRequest>? BuildViewRequest { get; set; }

    // The service's view of the folder: its first page comes back sorted and filtered; the workspace reads the
    // rest behind it. Null when the folder must be listed whole.
    private (IListingViewBackend Views, ListingViewRequest Request)? ViewFor(ExplorerPane pane, string path, bool reload)
    {
        if (_backend.ListingViews is not { } views || BuildViewRequest is not { } build)
        {
            return null;
        }

        lock (_gate)
        {
            return pane.ListingViewUnavailable ? null : (views, build(pane, path, reload));
        }
    }

    public async Task<PaneNavigationResult> NavigateAsync(
        ExplorerPane pane,
        string path,
        int token,
        CancellationToken cancellationToken)
    {
#if DEBUG
        if (BeforeRead is { } hold) await hold(path, cancellationToken).ConfigureAwait(false);
#endif
        cancellationToken.ThrowIfCancellationRequested();
        List<FileEntry> progressive = [];
        var lastPublished = Stopwatch.GetTimestamp();
        void OnChunk(DirectoryListingChunk chunk)
        {
            bool publish;
            lock (_gate)
            {
                // Under the gate: a newer navigation counts the token on and then clears the pane under the
                // gate. Looked at before the gate was taken, this chunk could pass, wait, and then write the
                // old folder into the pane the newer navigation had just cleared.
                if (token != pane.NavigationToken || cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                publish = ShouldRaiseForChunk(chunk, ref lastPublished);
                WorkspaceNavigation.ApplyListingChunk(pane, chunk, progressive, publish);
            }

            if (publish)
            {
                _raiseChanged();
            }
        }

        if (ViewFor(pane, path, reload: false) is { } view)
        {
            // The preview chunks show a slow folder's first entries while the service is still enumerating it.
            var page = await view.Views.OpenListingViewAsync(view.Request, OnChunk, cancellationToken)
                .ConfigureAwait(false);
#if DEBUG
            Timing?.Invoke("page");
#endif
            lock (_gate)
            {
                return token == pane.NavigationToken && !cancellationToken.IsCancellationRequested
                    ? PaneNavigationResult.Completed(view.Request, page)
                    : PaneNavigationResult.Abandoned();
            }
        }

        try
        {
            var listing = await _backend.ListDirectoryAsync(
                    path,
                    OnChunk,
                    cancellationToken,
                    WorkspaceNavigation.BuildStreamedListingOptions(pane))
                .ConfigureAwait(false);

            lock (_gate)
            {
                return token == pane.NavigationToken && !cancellationToken.IsCancellationRequested
                    ? PaneNavigationResult.Completed(listing)
                    : PaneNavigationResult.Abandoned();
            }
        }
        catch (IpcException exception) when (exception.IsResultTooLarge && progressive.Count > 0)
        {
            lock (_gate)
            {
                // Stop may have discarded the preview without changing the pane's token.
                if (token != pane.NavigationToken || cancellationToken.IsCancellationRequested)
                    return PaneNavigationResult.Abandoned();
                pane.Entries = [.. progressive];
                return PaneNavigationResult.Partial(exception.Message);
            }
        }
    }

    public async Task<PaneNavigationResult> RefreshAsync(
        ExplorerPane pane,
        string path,
        int token,
        CancellationToken cancellationToken)
    {
        if (ViewFor(pane, path, reload: true) is { } view)
        {
            // The rows shown stay until the page arrives, so no preview is asked for.
            var page = await view.Views.OpenListingViewAsync(view.Request, onPreview: null, cancellationToken)
                .ConfigureAwait(false);
            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return token == pane.NavigationToken && PathRules.PathsEqual(pane.Path, path)
                    ? PaneNavigationResult.Completed(view.Request, page)
                    : PaneNavigationResult.Abandoned();
            }
        }

        // The client collects streamed chunks into the result. Never replace a
        // good snapshot with half a directory if the provider fails mid-read.
        var listing = await _backend.ListDirectoryAsync(
                path,
                onChunk: null,
                cancellationToken,
                WorkspaceNavigation.BuildStreamedListingOptions(pane))
            .ConfigureAwait(false);

        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return token == pane.NavigationToken && PathRules.PathsEqual(pane.Path, path)
                ? PaneNavigationResult.Completed(listing)
                : PaneNavigationResult.Abandoned();
        }
    }

    private static bool ShouldRaiseForChunk(DirectoryListingChunk chunk, ref long lastPublished)
    {
        if (chunk.ChunkIndex != 0 && !chunk.Done && Stopwatch.GetElapsedTime(lastPublished).TotalMilliseconds < 100)
            return false;
        lastPublished = Stopwatch.GetTimestamp();
        return true;
    }
}

internal readonly record struct PaneNavigationResult(
    DirectoryListing? Listing,
    string? PartialResultMessage,
    bool IsAbandoned)
{
    /// <summary>The view the listing is the first page of, or null when the folder was listed whole.</summary>
    public ListingViewRequest? ViewRequest { get; init; }

    public ListingViewPage? ViewPage { get; init; }

    public static PaneNavigationResult Completed(DirectoryListing listing) =>
        new(listing, null, false);

    public static PaneNavigationResult Completed(ListingViewRequest request, ListingViewPage page) =>
        new(
            new DirectoryListing
            {
                Path = page.Path,
                Parent = page.Parent,
                Entries = page.Entries,
                IsNetwork = page.IsNetwork,
            },
            null,
            false)
        {
            ViewRequest = request,
            ViewPage = page,
        };

    public static PaneNavigationResult Partial(string message) =>
        new(null, message, false);

    public static PaneNavigationResult Abandoned() =>
        new(null, null, true);
}
