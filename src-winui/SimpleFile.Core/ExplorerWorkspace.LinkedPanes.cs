namespace SimpleFile.Core;

/// <summary>The folders in which a relative pane link was started.</summary>
public sealed record PaneLink(string Left, string Right)
{
    public static PaneLink? From(string left, string right)
    {
        try
        {
            if (!Path.IsPathFullyQualified(left) || !Path.IsPathFullyQualified(right)
                || PathRules.IsRecycleBinPath(left) || PathRules.IsRecycleBinPath(right)) return null;
            return new(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)));
        }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    public string? Counterpart(PaneId source, string path)
    {
        var (here, there) = source == PaneId.Primary ? (Left, Right) : (Right, Left);
        try
        {
            if (!Path.IsPathFullyQualified(path)) return null;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (!SyncPaths.Under(full, here)) return null;
            var relative = Path.GetRelativePath(here, full);
            var target = relative == "." ? there : Path.GetFullPath(Path.Combine(there, relative));
            return SyncPaths.Under(target, there) ? target : null;
        }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException) { return null; }
    }
}

public sealed partial class ExplorerWorkspace
{
    private long _linkGeneration;

    public PaneLink? LinkedFolders { get; private set; }
    public bool PanesLinked => DualPaneEnabled && LinkedFolders is not null;
    public bool PairedLocations => PanesLinked && LinkedFolders!.Counterpart(PaneId.Primary, Primary.Path) is { } peer
        && PathRules.PathsEqual(peer, Secondary.Path);
    internal Task PendingLink { get; private set; } = Task.CompletedTask;

    public bool SetPanesLinked(bool enabled)
    {
        lock (Gate)
        {
            var link = enabled && DualPaneEnabled ? PaneLink.From(Primary.Path, Secondary.Path) : null;
            if (enabled && link is null) return false;
            SetLink(link);
            SetStatusMessageCore(enabled ? "Panes linked. Open a subfolder in either pane to follow it in both." : "Panes unlinked.");
        }
        NotifyChanged();
        return true;
    }

    internal void SetLink(PaneLink? value)
    {
        Interlocked.Increment(ref _linkGeneration);
        LinkedFolders = DualPaneEnabled && value is not null ? PaneLink.From(value.Left, value.Right) : null;
    }

    internal long BeginLinkedNavigation() => Interlocked.Increment(ref _linkGeneration);

    internal void FollowLinkedNavigation(PaneId source, string path, long generation)
    {
        if (!PanesLinked || generation != Interlocked.Read(ref _linkGeneration)) return;
        var target = source == PaneId.Primary ? PaneId.Secondary : PaneId.Primary;
        var peer = LinkedFolders!.Counterpart(source, path);
        if (peer is null)
        {
            SetLink(null);
            SetStatusMessageCore("Panes unlinked because you left the paired folders.");
            NotifyChanged();
            return;
        }
        if (!PathRules.PathsEqual(Pane(target).Path, peer))
            PendingLink = FollowAsync(target, peer, generation);
    }

    private async Task FollowAsync(PaneId target, string path, long generation)
    {
        var state = Pane(target);
        var expected = state.NavigationToken;
        bool Current() => PanesLinked && generation == Interlocked.Read(ref _linkGeneration) && state.NavigationToken == expected;
        try
        {
            // A slow or missing peer must leave its previous listing usable. Keep
            // the number of blocked filesystem probes bounded across all links.
            var found = await PathProbe.Shared.ReadAsync(path, () => Directory.Exists(path),
                TimeSpan.FromSeconds(4)).ConfigureAwait(false);

            if (!Current()) return;
            if (!found)
            {
                SetStatusMessageCore($"No matching folder available in the other pane. {path}");
                NotifyChanged();
                return;
            }
            await NavigatePaneAsync(target, path, HistoryMode.Push, activate: false).ConfigureAwait(false);
        }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            if (!Current()) return;
            SetStatusMessageCore($"The linked folder is unavailable. {path}");
            NotifyChanged();
        }
    }
}
