using System.Collections.ObjectModel;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

/// <summary>
/// Results arrive as a complete, immutable snapshot at each publication. Project expensive
/// display fields only for rows WinUI requests. A container or a selection keeps the row
/// alive, so IndexOf can find it even after several pages have scrolled past.
/// </summary>
internal sealed class VirtualSearchRows : VirtualRowList
{
    internal const int SampleSize = 128;
    internal readonly record struct Appearance(PaneDecorations Decorations, object Tags, string[]? Cut, string Size, string Date,
        AnnotationIndex? Annotations = null);
    internal Appearance Presentation { get; }
    internal IReadOnlyList<SearchResult> Results { get; }
    // A result set can contain 250,000 files. Reserve weak slots only
    // for pages that are displayed or selected.
    private const int PageSize = 256;
    private readonly WeakReference<FileRow>?[]?[] _pages;
    private int _pathLookups;
#if DEBUG
    internal int AllocatedSlots => _pages.Sum(static page => page?.Length ?? 0);
#endif
    private readonly Func<SearchResult, FileRow> _project;
    private Dictionary<string, int>? _byPath;

    internal VirtualSearchRows(IReadOnlyList<SearchResult> results, Appearance presentation, Func<SearchResult, FileRow> project)
    {
        Results = results;
        Presentation = presentation;
        Count = results.Count;
        _project = project;
        _pages = new WeakReference<FileRow>?[(Count + PageSize - 1) / PageSize][];
    }

    // A small sample for thumbnail policy and column widths. It never determines the
    // number of rows, selection, keyboard navigation, or the target of a drop.
    public override IEnumerable<FileRow> Loaded => Enumerable.Range(0, Math.Min(Count, SampleSize)).Select(Get);

    private FileRow Get(int index)
    {
        if ((uint)index >= Count) throw new ArgumentOutOfRangeException(nameof(index));
        var page = _pages[index / PageSize] ??= new WeakReference<FileRow>?[PageSize];
        ref var slot = ref page[index % PageSize];
        if (slot is not null && slot.TryGetTarget(out var existing)) return existing;
        var row = _project(Results[index]);
        row.VectorIndex = index;
        if (slot is null) slot = new(row);
        else slot.SetTarget(row);
        return row;
    }

    public override object? this[int index]
    {
        get => Get(index);
        set => throw new NotSupportedException();
    }

    public override int IndexOf(object? value)
    {
        if (value is not FileRow row || (uint)row.VectorIndex >= Count) return -1;
        var page = _pages[row.VectorIndex / PageSize];
        return page?[row.VectorIndex % PageSize] is { } slot && slot.TryGetTarget(out var current)
            && ReferenceEquals(current, row) ? row.VectorIndex : -1;
    }

    internal FileRow? Find(string path)
    {
        // Restoring the selected row and the scroll anchor usually needs only
        // one or two lookups. Build the full index only for repeated lookups.
        var key = PathRules.NormalizeSeparators(path);
        if (_byPath is null && ++_pathLookups <= 2)
        {
            for (var i = 0; i < Count; i++)
                if (PathRules.NormalizeSeparators(Results[i].Path) == key) return Get(i);
            return null;
        }
        if (_byPath is null)
        {
            _byPath = new(Count, StringComparer.Ordinal);
            for (var i = 0; i < Count; i++) _byPath.TryAdd(PathRules.NormalizeSeparators(Results[i].Path), i);
        }
        return _byPath.TryGetValue(key, out var index) ? Get(index) : null;
    }

    internal IEnumerable<FileRow> Matching(HashSet<string> paths)
    {
        if (paths.Count == 0) yield break;
        if (paths.Count == 1)
        {
            if (Find(paths.First()) is { } single) yield return single;
            yield break;
        }
        for (var index = 0; index < Count; index++)
            if (paths.Contains(Results[index].Path)) yield return Get(index);
    }
}

public sealed partial class MainWindow
{
    private bool BindLargeSearch(PaneId pane, ObservableCollection<FileRow> rows, DetailsFileListView details, ListView list)
    {
        var results = _search!.Results;
        if (results.Count <= 512) return false;
        var workspace = _workspace!;
        var appearance = new VirtualSearchRows.Appearance(workspace.Pane(pane).Decorations, workspace.FileTags,
            workspace.Clipboard.Operation == ClipboardOperation.Cut ? workspace.Clipboard.SourcePaths : null,
            EntryPresentation.SizeFormat, EntryPresentation.DateFormat, workspace.Annotations.Index);
        if (list.ItemsSource is VirtualSearchRows prior && ReferenceEquals(prior.Results, results)
            && prior.Presentation == appearance) return true;

        var view = MarqueeParts(pane).List;
        var first = FirstFileIndex(view);
        var anchor = first > 0 && first < view.Items.Count ? view.Items[first] as FileRow : null;
        var selected = list.SelectedItems.OfType<FileRow>().Select(row => row.Path).ToHashSet(StringComparer.Ordinal);
        var source = new VirtualSearchRows(results, appearance, result => SearchRowFrom(result, pane));
        if (_rangeLoads.Remove(pane, out var pending)) pending.Cancel();
        details.ItemsSource = source;
        list.ItemsSource = source;
        ReplaceIfChanged(rows, source.Loaded.ToList(), SameFileRow);
        if (selected.Count > 0)
        {
            var ranges = IndexRanges.FromIndexes(source.Matching(selected).Select(row => row.VectorIndex));
            foreach (var run in ranges.Runs) list.SelectRange(new ItemIndexRange(run.Start, (uint)run.Length));
        }
        if (anchor is not null && source.Find(anchor.Path) is { } visible)
            view.ScrollIntoView(visible, ScrollIntoViewAlignment.Leading);
        return true;
    }
}
