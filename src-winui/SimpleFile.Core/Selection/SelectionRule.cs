using System.IO.Enumeration;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

public enum SelectionModeKind { Replace, Add, Remove, Intersect, Toggle }

public sealed record SelectionRule(string Include, string Exclude = "", string When = "", SelectionModeKind Mode = SelectionModeKind.Replace)
{
    public static (string Name, SelectionRule Rule)[] Examples =>
    [
        ("All files", new("*", When: "!isFolder")),
        ("Photos", new("*.jpg;*.jpeg;*.png;*.webp;*.heic;*.avif;*.tif;*.tiff;*.dng;*.raw", When: "!isFolder")),
        ("Documents", new("*.pdf;*.md;*.docx;*.txt;*.rtf;*.odt;*.xlsx;*.csv", "~$*", "!isFolder")),
        ("Archives", new("*.zip;*.7z;*.tar;*.tgz;*.tar.gz;*.rar;*.gz;*.xz", When: "!isFolder")),
        ("Large files", new("*", When: "!isFolder && bytes >= 1GiB")),
        ("Changed today", new("*", When: "modified == today")),
        ("Four stars or better", new("*", When: "rating >= 4")),
        ("Labeled items", new("*", When: "labels != ''")),
        ("Has a note", new("*", When: "note != ''")),
        ("Empty files", new("*", When: "!isFolder && bytes == 0")),
        ("Folders only", new("*", When: "isFolder")),
        ("Long paths", new("*", When: "length(path) >= 260")),
        ("Every other item", new("*", When: "index % 2 == 1")),
        ("Invert selection", new("*", Mode: SelectionModeKind.Toggle)),
    ];

    internal Func<FileVariables, bool> Compile()
    {
        if (Include is null || Exclude is null || Include.Length + Exclude.Length > 2048 || !Enum.IsDefined(Mode))
            throw new InvalidDataException("Use at most 2,048 characters for file patterns.");
        string[] Split(string text) => text.Split([';', '\n', '\r'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var include = Split(Include);
        var exclude = Split(Exclude);
        if (include.Length + exclude.Length > 100) throw new InvalidDataException("Use up to 100 file patterns.");
        if (include.Concat(exclude).Any(p => p.Contains('/') || p.Contains('\\')))
            throw new InvalidDataException("Enter file names or patterns. To match a folder path, use a condition on path.");
        var expression = string.IsNullOrWhiteSpace(When) ? null : FileExpression.Parse(When, requirePredicate: true);
        return file =>
        {
            if (include.Length > 0 && !Matches(include, file.Name) || Matches(exclude, file.Name)) return false;
            return expression?.Matches(file) ?? true;
        };
    }

    private static bool Matches(string[] masks, string name)
    {
        foreach (var pattern in masks)
            if (pattern == "*" || FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: true)) return true;
        return false;
    }

    internal bool Select(bool before, bool matches) => Mode switch
    {
        SelectionModeKind.Add => before || matches,
        SelectionModeKind.Remove => before && !matches,
        SelectionModeKind.Intersect => before && matches,
        SelectionModeKind.Toggle => before != matches,
        _ => matches,
    };
}

internal sealed record SelectionPreview(IndexRanges Ranges, string[] Paths, int Examined, int Matches, int Unavailable,
    decimal FileBytes, int Folders, IReadOnlyList<string> Sample);

/// <summary>Row order and all matching decisions belong to one listing or search revision.</summary>
internal sealed class SelectionSource
{
    private readonly Func<int, int, CancellationToken, Task<IReadOnlyList<FileEntry>>> _read;
    private readonly Func<bool> _unchanged;
    internal int Count { get; }
    internal object? WindowIdentity { get; }

    internal SelectionSource(int count, Func<int, int, CancellationToken, Task<IReadOnlyList<FileEntry>>> read,
        Func<bool> unchanged, object? windowIdentity = null) =>
        (Count, _read, _unchanged, WindowIdentity) = (count, read, unchanged, windowIdentity);

    internal SelectionSource WithAnnotations(FileAnnotations annotations, ExplorerWorkspace? workspace = null)
    {
        var snapshot = annotations.Index;
        var labels = workspace?.FileTags;
        return new SelectionSource(Count, _read, () => _unchanged() && ReferenceEquals(annotations.Index, snapshot)
            && ReferenceEquals(workspace?.FileTags, labels), WindowIdentity) { Annotations = snapshot, Labels = labels };
    }
    private AnnotationIndex? Annotations { get; init; }
    private Dictionary<string, Tag[]>? Labels { get; init; }

    internal static SelectionSource FromList(IReadOnlyList<FileEntry> rows, Func<bool> unchanged) =>
        new(rows.Count, (offset, count, _) =>
        {
            var page = new FileEntry[count];
            for (int i = 0; i < count; i++) page[i] = rows[offset + i];
            return Task.FromResult<IReadOnlyList<FileEntry>>(page);
        }, unchanged);

    internal static SelectionSource FromSearch(IReadOnlyList<SearchResult> results, Func<bool> unchanged) =>
        new(results.Count, (offset, count, _) =>
        {
            var page = new FileEntry[count];
            for (int i = 0; i < count; i++)
            {
                var hit = results[offset + i];
                page[i] = ResultProjection.Entry(hit);
            }
            return Task.FromResult<IReadOnlyList<FileEntry>>(page);
        }, unchanged);

    public void EnsureCurrent()
    {
        if (!_unchanged()) throw Changed();
    }

    internal static IOException Changed() => new("The listing changed. Preview the selection again.");

    internal async Task<IReadOnlyList<FileEntry>> ReadPageAsync(int offset, int count, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        EnsureCurrent();
        if (offset < 0 || count <= 0 || count > Count - offset) throw Changed();
        var page = await _read(offset, count, token).ConfigureAwait(false);
        if (page.Count != count) throw Changed();
        EnsureCurrent();
        return page;
    }

    internal FileVariables Variables(FileEntry file, DateTimeOffset now, int index)
    {
        var fields = FileVariables.From(file, now, index);
        if (Annotations != null) fields = fields with { Annotation = Annotations.Find(file.Path) };
        if (Labels != null) fields = fields with { Labels = Labels.GetValueOrDefault(file.Path) };
        return fields;
    }

    public Task<SelectionPreview> PreviewAsync(SelectionRule rule, IndexRanges before, IProgress<int>? progress = null,
        CancellationToken token = default) => Task.Run(async () =>
    {
        EnsureCurrent();
        if (before.Runs.Any(run => run.Start < 0 || run.Length > Count - run.Start)) throw Changed();
        var matches = rule.Compile();
        var now = DateTimeOffset.Now;
        var ranges = new List<IndexRange>();
        var paths = new List<string>();
        var sample = new List<string>(100);
        int found = 0, unavailable = 0, folders = 0, start = -1;
        decimal bytes = 0;
        for (int offset = 0; offset < Count;)
        {
            token.ThrowIfCancellationRequested();
            var count = Math.Min(4096, Count - offset);
            var page = await ReadPageAsync(offset, count, token).ConfigureAwait(false);
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                var index = offset + i;
                var file = page[i];
                bool match;
                var fields = Variables(file, now, index + 1);
                try { match = matches(fields); }
                catch (InvalidDataException) { unavailable++; match = false; }
                if (match) found++;
                if (!rule.Select(before.Contains(index), match))
                {
                    if (start >= 0) ranges.Add(new IndexRange(start, index - start));
                    start = -1;
                    continue;
                }
                if (start < 0) start = index;
                if (file.IsDir) folders++;
                else bytes += file.Size;
                paths.Add(file.Path);
                if (sample.Count < 100) sample.Add(file.Name);
            }
            offset += count;
            progress?.Report(offset);
        }
        if (start >= 0) ranges.Add(new IndexRange(start, Count - start));
        token.ThrowIfCancellationRequested();
        EnsureCurrent();
        return new SelectionPreview(IndexRanges.FromRuns(ranges), [.. paths], Count, found, unavailable, bytes, folders, sample);
    }, token);
}

public sealed partial class ExplorerWorkspace
{
    /// <summary>Scan a service window by revision without making every row resident in the UI.</summary>
    internal SelectionSource CaptureSelectionSource(PaneId id)
    {
        var pane = Pane(id);
        lock (Gate)
        {
            if (pane.OpenProblem != null || pane.RefreshError != null)
                throw new IOException("Refresh this folder before using its listing.");
            var listing = pane.Listing;
            var revision = listing?.Revision;
            var epoch = pane.ListingEpoch;
            var window = listing?.Window;
            var version = pane.ContentVersion;
            var token = pane.NavigationToken;
            var filter = FilterQueryFor(id);
            var sort = (pane.SortBy, pane.SortAscending, ShowHiddenFiles, Settings.KeepFoldersOnTop, Settings.NaturalSort, ActiveTagFilter);
            bool Current()
            {
                lock (Gate) return pane.HasCompleteSnapshot && pane.ListingEpoch == epoch &&
                    pane.NavigationToken == token && pane.Listing == listing && listing?.Revision == revision &&
                    listing?.Window == window && listing?.Pending is null && listing?.NeedsReload != true &&
                    (window != null || pane.ContentVersion == version) && filter == FilterQueryFor(id) &&
                    sort == (pane.SortBy, pane.SortAscending, ShowHiddenFiles, Settings.KeepFoldersOnTop, Settings.NaturalSort, ActiveTagFilter);
            }
            if (!Current()) throw new IOException("Wait for the list to finish loading before selecting files.");
            if (window == null) return SelectionSource.FromList(VisibleEntriesFor(id).ToArray(), Current).WithAnnotations(Annotations, this);
            var total = window.Snapshot.Total;
            var identity = window.Snapshot.Identity;
            return new SelectionSource(total, async (offset, size, ct) =>
            {
                var page = await Backend.ListingViews!.GetListingViewRangeAsync(listing!.ViewId, (uint)offset, (uint)size, ct)
                    .ConfigureAwait(false);
                if (page.Offset != offset || page.Total != total || page.Revision != revision) throw SelectionSource.Changed();
                return page.Entries;
            }, Current, identity).WithAnnotations(Annotations, this);
        }
    }
}
