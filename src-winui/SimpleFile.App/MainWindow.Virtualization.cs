using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

/// <summary>A read-only, indexable WinUI items source. Never enumerate it to learn its length.</summary>
internal abstract class VirtualRowList : IList
{
    public int Count { get; protected set; }
    public abstract IEnumerable<FileRow> Loaded { get; }
    public abstract object? this[int index] { get; set; }
    public abstract int IndexOf(object? value);

    public bool Contains(object? value) => IndexOf(value) >= 0;
    public bool IsFixedSize => true;
    public bool IsReadOnly => true;
    public bool IsSynchronized => false;
    public object SyncRoot => this;
    public int Add(object? value) => throw new NotSupportedException();
    public void Clear() => throw new NotSupportedException();
    public void Insert(int index, object? value) => throw new NotSupportedException();
    public void Remove(object? value) => throw new NotSupportedException();
    public void RemoveAt(int index) => throw new NotSupportedException();
    public IEnumerator GetEnumerator()
    {
        for (var index = 0; index < Count; index++) yield return this[index];
    }
    public void CopyTo(Array array, int index)
    {
        foreach (var value in this) array.SetValue(value, index++);
    }
}

/// <summary>
/// The ListView receives an indexable vector as long as the folder. It can measure and
/// jump to an arbitrary row without allocating an object or a reference per file.
/// Only notify WinUI for changes at indices it has actually requested.
/// </summary>
internal sealed class VirtualFileRows(PaneId pane, Action<int> request) : VirtualRowList, INotifyCollectionChanged
{
    // WinUI locates the target of ScrollIntoView by asking IndexOf.
    // A shared placeholder would send every jump to the same position.
    // Keep a bounded set for unrealized slots, independent of folder size.
    private readonly FileRow?[] _pending = new FileRow?[512];

    private FileRow Pending(int index)
    {
        ref var slot = ref _pending[index % _pending.Length];
        if (slot?.VectorIndex == index) return slot;
        return slot = new() { Name = "Loading…", Pane = pane, IsPending = true, VectorIndex = index };
    }

    internal FileRow? LoadedAt(int index) => _rows.GetValueOrDefault(index);
    private Dictionary<int, FileRow> _rows = [];
    private Dictionary<FileRow, int> _indices = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<int> _requested = [];
    private bool _requestQueued;
    private int _needed;
    public event NotifyCollectionChangedEventHandler? CollectionChanged;
    internal object Identity { get; private set; } = new();
    internal string Folder { get; private set; } = "";
    internal string Filter { get; private set; } = "";
    public override IEnumerable<FileRow> Loaded => _rows.Values;

    public bool Covers(IndexRanges ranges)
    {
        if (ranges.Count > _rows.Count) return false;
        foreach (var range in ranges.Runs)
            for (var i = range.Start; i < range.End; i++)
                if (!_rows.ContainsKey(i)) return false;
        return true;
    }

    internal readonly record struct RowPresentation(PaneDecorations Decorations, string Size, string Date);
    internal RowPresentation? Presentation { get; private set; }

    public void Publish(object identity, string folder, string filter,
        int total, int[] offsets, IList<FileRow> rows, RowPresentation? presentation)
    {
        // Keep WinUI's row containers, never the positions, across views.
        // Even if both folders have the same count a reset is essential.
        var reset = !ReferenceEquals(Identity, identity);
        if (reset)
        {
            Identity = identity;
            Folder = folder;
            Filter = filter;
            _needed = -1;
            Array.Clear(_pending);
            if (_indices.EnsureCapacity(0) > 8192) _indices = new(ReferenceEqualityComparer.Instance);
        }
        // Only tag rows with the formats that actually produced them. A paired
        // view with difference markers cannot be reused after unlinking.
        Presentation = presentation;
        var previous = _rows;
        _rows = new Dictionary<int, FileRow>(offsets.Length);
        _indices.Clear();
        for (var i = 0; i < offsets.Length; i++)
        {
            var row = rows[i];
            _rows[offsets[i]] = row;
            _indices.Add(row, offsets[i]);
        }
        if (reset || total != Count)
        {
            Count = total;
            _requested.Clear();
            CollectionChanged?.Invoke(this, new(NotifyCollectionChangedAction.Reset));
            return;
        }

        foreach (var index in _requested.ToArray())
        {
            var old = previous.GetValueOrDefault(index) ?? Pending(index);
            var current = LoadedAt(index) ?? Pending(index);
            if (ReferenceEquals(old, current)) continue;
            if (current.IsPending) _requested.Remove(index);
            CollectionChanged?.Invoke(this, new(NotifyCollectionChangedAction.Replace, current, old, index));
        }
    }

    public void Realized(int index, Microsoft.UI.Dispatching.DispatcherQueue dispatcher)
    {
        if (index < 0 || index >= Count) return;
        _requested.Add(index);
        _needed = index;
        if (_requestQueued) return;
        _requestQueued = dispatcher.TryEnqueue(() =>
        {
            _requestQueued = false;
            if (_needed >= 0 && _needed < Count) request(_needed);
        });
    }

    public void Recycled(int index) => _requested.Remove(index);

    public override object? this[int index]
    {
        get
        {
            if ((uint)index >= Count) throw new ArgumentOutOfRangeException(nameof(index));
            return LoadedAt(index) ?? Pending(index);
        }
        set => throw new NotSupportedException();
    }

    public override int IndexOf(object? value)
    {
        if (value is not FileRow row) return -1;
        if (!row.IsPending) return _indices.GetValueOrDefault(row, -1);
        var index = row.VectorIndex;
        return (uint)index < Count && ReferenceEquals(_pending[index % _pending.Length], row)
            && !_rows.ContainsKey(index) ? index : -1;
    }

}

public sealed partial class MainWindow
{
    private readonly FileContainerCache _fileContainers = new();

    private void SyncPaneRows(PaneId pane, ObservableCollection<FileRow> rows, DetailsFileListView details, ListView list)
    {
        var workspace = _workspace!;
        var searching = _search?.IsActiveForPane(pane) == true;
        if (searching && BindLargeSearch(pane, rows, details, list)) return;
        var window = searching ? null : workspace.WindowFor(pane);
        var entries = window?.Entries ?? workspace.VisibleViewportEntriesFor(pane);
        // Avoid rebuilding thousands of identical row strings when just one more page arrives.
        // Never mutate a reused row with a paired pane's difference markers.
        VirtualFileRows.RowPresentation? presentation = workspace.PairedLocations || window is null ? null
            : new(workspace.Pane(pane).Decorations, EntryPresentation.SizeFormat, EntryPresentation.DateFormat);
        var reuse = presentation is not null && details.ItemsSource is VirtualFileRows prior
            && ReferenceEquals(prior.Identity, window!.Identity) && prior.Presentation == presentation ? prior : null;
        // Comparing freshly formatted cells for every unchanged row is expensive
        // even when no controls need updating. Paired panes mutate their markers.
        var plain = !searching && !workspace.PairedLocations && window is null
            && details.ItemsSource is not VirtualRowList && workspace.Pane(pane).Decorations.HasNoDecorations;
        FileRow? Previous(int index)
        {
            if (window is not null) return reuse?.LoadedAt(window.Indices[index]);
            return plain && index < rows.Count && rows[index].CanReuseInFolder(pane) ? rows[index] : null;
        }
        var next = searching ? _search!.Results.Select(result => SearchRowFrom(result, pane)).ToList()
            : entries.Select((entry, i) => ToFileRow(entry, pane, Previous(i))).ToList();
        if (!searching && workspace.PairedLocations && workspace.ActiveTagFilter is null
            && workspace.ErrorMessage is null && workspace.Primary.HasCompleteSnapshot && workspace.Secondary.HasCompleteSnapshot)
        {
            var other = pane == PaneId.Primary ? PaneId.Secondary : PaneId.Primary;
            if (_search?.IsActiveForPane(other) != true && string.IsNullOrEmpty(workspace.FilterQueryFor(other)))
            {
                var peer = workspace.Pane(other);
                var otherWindow = workspace.WindowFor(other);
                var otherEntries = otherWindow?.Entries ?? workspace.VisibleViewportEntriesFor(other);
                var comparison = new PaneDifferences(otherEntries, !peer.ListingInProgress && otherWindow is null);
                for (var i = 0; i < next.Count; i++) next[i].Difference = comparison.For(entries[i]);
            }
        }
        if (window is null)
        {
            ReplaceIfChanged(rows, next, SameFileRow);
            if (details.ItemsSource is VirtualRowList)
            {
                if (_rangeLoads.Remove(pane, out var inFlight)) inFlight.Cancel();
                details.ItemsSource = rows;
                list.ItemsSource = rows;
            }
            return;
        }

        // Save paths before publishing a new view. A positional selection
        // must never cross a folder change or a sort.
        var source = details.ItemsSource as VirtualFileRows;
        var current = workspace.Pane(pane);
        var filter = workspace.FilterQueryFor(pane) ?? "";
        string[]? restore = null;
        var newView = !ReferenceEquals(window.Identity, source?.Identity);
        if (source is not null && newView)
        {
            if (_rangeLoads.Remove(pane, out var load)) load.Cancel();
            else if (source.Folder == current.Path && source.Filter == filter && current.SelectedPath is { Length: > 0 } focus)
            {
                var selected = SelectedRowsForPane(pane);
                if (selected.Count > 0 && selected.Any(row => row.Path == focus))
                    restore = selected.Select(row => row.Path).ToArray();
            }
            list.SelectedItems.Clear();
            details.ClearSelection();
        }
        source ??= new VirtualFileRows(pane, index =>
        {
            if (_workspace is null || _search?.IsActiveForPane(pane) == true) return;
            var range = details.Visibility == Microsoft.UI.Xaml.Visibility.Visible ? details.VisibleRange() : null;
            var first = range?.First ?? Math.Max(0, index - 64);
            var last = range?.Last ?? index + 64;
            _workspace.RequestRows(pane, first, last);
        });
        // A different page can move the compact row list while the absolute index
        // stays the same. Keep the exact FileRow or WinUI drops the focused item.
        for (var i = 0; !newView && i < next.Count; i++)
        {
            var offset = window.Indices[i];
            if (source.LoadedAt(offset) is FileRow old && SameFileRow(old, next[i]))
                next[i] = old;
        }
        ReplaceIfChanged(rows, next, SameFileRow);
        source.Publish(window.Identity, current.Path, filter, window.Total, window.Indices, rows, presentation);
        details.RefreshVirtualRows(source);
        if (!ReferenceEquals(details.ItemsSource, source))
        {
            details.ItemsSource = source;
            list.ItemsSource = source;
        }
        if (restore is not null) CompleteVirtualSelection(pane, MarqueeParts(pane).List, restore);
    }

    internal static void TrackVirtualRows(ListViewBase list, ContainerContentChangingEventArgs args)
    {
        if (list.ItemsSource is VirtualFileRows source)
        {
            if (args.InRecycleQueue) source.Recycled(args.ItemIndex);
            else source.Realized(args.ItemIndex, list.DispatcherQueue);
        }

        if (!args.InRecycleQueue && args.ItemContainer is ListViewItem item)
        {
            item.IsEnabled = args.Item is not FileRow { IsPending: true };
        }
    }

    private async Task SelectEntireListingAsync(ExplorerWorkspace workspace, PaneId pane)
    {
        SetStatusText($"Reading all {workspace.Pane(pane).TotalEntryCount:N0} items for selection…");
        if (!await workspace.MaterializeAsync(pane) || _workspace != workspace || workspace.ActivePane != pane
            || _search?.IsActiveForPane(pane) == true) return;
        SyncFromWorkspace();
        SelectAllActiveFileList();
    }
}
