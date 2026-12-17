using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>A successful navigation, distinct even when two tabs show the same folder.</summary>
internal sealed record FolderVisit(string Tab, int Slot, string Path, HistoryMode Mode, string? FromChild = null);

// Keep values, never row objects, native handles, plugin state or entire directories.
internal readonly record struct SelectionMark(string Path, bool Directory, bool Link, ulong Size, string Created, string Modified)
{
    public static SelectionMark Of(FileEntry row) =>
        new(row.Path, row.IsDir, row.IsSymlink, row.IsDir ? 0 : row.Size, row.Created, row.IsDir ? "" : row.Modified);
}

internal sealed record FolderPosition(string Filter, string? Top, SelectionMark[] Selection, string? Focus, double? Offset = null)
{
    internal Task<string[]?>? Versions { get; init; }
    internal const int MaxSelected = 512;
    internal int Characters => Filter.Length + (Top?.Length ?? 0) + Selection.Sum(item => item.Path.Length);

    public string[] Paths() => Selection.Select(row => row.Path)
        .Concat(Top is null ? [] : [Top]).Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>Rebuild indexes from the new view. If a member changed, never select a silent subset.</summary>
    public (IndexRanges Ranges, int Top, int Focus) Resolve(IEnumerable<(int Index, FileEntry Entry)> rows,
        string? fromChild = null)
    {
        var wanted = Selection.ToDictionary(item => item.Path, StringComparer.Ordinal);
        var indices = new List<int>(wanted.Count);
        var top = -1;
        var focus = -1;
        foreach (var (index, entry) in rows)
        {
            if (index < 0) continue;
            if (entry.Path == Top) top = index;
            if (entry.Path == fromChild)
                return (IndexRanges.Of((index, 1)), index, index);
            if (wanted.TryGetValue(entry.Path, out var expected) && SelectionMark.Of(entry) == expected)
            {
                if (entry.Path == Focus) focus = index;
                indices.Add(index);
                wanted.Remove(entry.Path);
            }
        }
        if (wanted.Count > 0 || indices.Count == 0) return (IndexRanges.Empty, top, -1);
        return (IndexRanges.FromIndexes(indices), top, focus >= 0 ? focus : indices[^1]);
    }
}

/// <summary>Per-window navigation memory. No selection or path is written to settings.</summary>
internal sealed class FolderPositions
{
    internal const int Capacity = 64;
    private const int MaxCharacters = 1_048_576;
    private readonly LinkedList<(FolderVisit Visit, FolderPosition Position)> _recent = [];
    private int _characters;
    internal int Count => _recent.Count;

    public void Clear()
    {
        _recent.Clear();
        _characters = 0;
    }

    public void Remember(FolderVisit visit, FolderPosition position)
    {
        Forget(visit, branch: false);
        if (position.Top is null && position.Selection.Length == 0) return;
        if (position.Selection.Length > FolderPosition.MaxSelected || position.Characters > MaxCharacters) return;
        _recent.AddFirst((visit, position));
        _characters += position.Characters;
        while (_recent.Count > Capacity || _characters > MaxCharacters)
            Remove(_recent.Last!);
    }

    public FolderPosition? Take(FolderVisit visit, string filter)
    {
        var saved = Forget(visit, branch: false);
        // A swap carries the same live visit. A fresh push, including a new
        // visit to the very same path, must invalidate the old Forward branch.
        if (saved is { } same && ReferenceEquals(same.Visit, visit))
            return same.Position.Filter == filter ? same.Position : null;
        if (visit.Mode == HistoryMode.Push) Forget(visit, branch: true);
        if (visit.FromChild is { Length: > 0 } child)
            return new(filter, child, [], null);
        if (saved is null || saved.Value.Position.Filter != filter || saved.Value.Visit.Path != visit.Path) return null;
        return visit.Mode == HistoryMode.None ? saved.Value.Position : null;
    }

    private (FolderVisit Visit, FolderPosition Position)? Forget(FolderVisit visit, bool branch)
    {
        (FolderVisit Visit, FolderPosition Position)? found = null;
        for (var node = _recent.First; node is not null;)
        {
            var next = node.Next;
            var key = node.Value.Visit;
            if (key.Tab == visit.Tab && (key.Slot == visit.Slot || branch && key.Slot > visit.Slot))
            {
                if (key.Slot == visit.Slot) found = node.Value;
                Remove(node);
            }
            node = next;
        }
        return found;
    }

    private void Remove(LinkedListNode<(FolderVisit Visit, FolderPosition Position)> node)
    {
        _characters -= node.Value.Position.Characters;
        _recent.Remove(node);
    }
}
