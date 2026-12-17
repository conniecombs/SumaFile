using SimpleFile.Ipc;

namespace SimpleFile.Core;

internal enum LabelAction { Add, Remove, Replace, Clear }

/// <summary>Group equal starting sets once so changing a check box never rescans the selection.</summary>
internal sealed class LabelSelection
{
    private readonly List<(long[] Before, string[] Paths)> _groups = [];
    private readonly Dictionary<long, int> _counts = [];
    public int Count { get; }
    public int Assigned { get; }
    public int Using(long id) => _counts.GetValueOrDefault(id);
    public bool Mixed => _groups.Count > 1;
    public long[] Common => _counts.Where(pair => pair.Value == Count).Select(pair => pair.Key).ToArray();

    private sealed class SameSet : IEqualityComparer<long[]>
    {
        public bool Equals(long[]? x, long[]? y) => x.AsSpan().SequenceEqual(y);
        public int GetHashCode(long[] ids)
        {
            var hash = new HashCode();
            foreach (var id in ids) hash.Add(id);
            return hash.ToHashCode();
        }
    }

    internal LabelSelection(IEnumerable<string> paths, IReadOnlyDictionary<string, Tag[]> current, CancellationToken token = default)
    {
        var grouped = new Dictionary<long[], List<string>>(new SameSet());
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path)) throw new InvalidDataException("A selected item has no path.");
            if (!names.Add(path)) continue;
            long[] before = current.TryGetValue(path, out var tags) ? tags.Select(tag => tag.Id).Distinct().Order().ToArray() : [];
            if (!grouped.TryGetValue(before, out var list)) grouped[before] = list = [];
            list.Add(path);
        }
        Count = names.Count;
        foreach (var (ids, list) in grouped)
        {
            _groups.Add((ids, [.. list]));
            if (ids.Length > 0) Assigned += list.Count;
            foreach (var id in ids) _counts[id] = Using(id) + list.Count;
        }
    }

    internal LabelChange[] Changes(LabelAction action, IEnumerable<long> selection)
    {
        var ids = selection.Distinct().Order().ToArray();
        if (ids.Length == 0 && action != LabelAction.Clear) return [];
        var result = new List<LabelChange>();
        foreach (var (before, paths) in _groups)
        {
            long[] after = action switch
            {
                LabelAction.Add => before.Union(ids).Order().ToArray(),
                LabelAction.Remove => before.Except(ids).ToArray(),
                LabelAction.Replace => ids,
                LabelAction.Clear => [],
                _ => throw new ArgumentOutOfRangeException(nameof(action)),
            };
            if (before.AsSpan().SequenceEqual(after)) continue;
            result.Add(new LabelChange { Paths = paths, Before = before, After = after });
        }
        return result.ToArray();
    }
}

public sealed partial class ExplorerWorkspace
{
    internal async Task RefreshLabelsAsync(CancellationToken token = default)
    {
        await _tags.LoadTagsAsync(RequireFileOps(), token).ConfigureAwait(false);
        if (_tags.ReadError is { } issue) throw new IOException(issue);
        NotifyChanged();
    }

    internal async Task<Tag> CreateLabelAsync(string name, string color, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var label = await RequireFileOps().CreateTagAsync(name, color, CancellationToken.None).ConfigureAwait(false);
        await RefreshLabelsAsync().ConfigureAwait(false);
        return label;
    }

    internal async Task ApplyLabelChangesAsync(LabelChange[] changes, CancellationToken token = default)
    {
        if (changes.Length == 0) return;
        var ops = RequireFileOps();
        var saved = changes.Select(group => new LabelChange
        {
            Paths = [.. group.Paths], Before = [.. group.Before], After = [.. group.After],
        }).ToArray();
        var reverse = saved.Select(group => group with { Before = group.After, After = group.Before }).ToArray();
        var count = saved.Sum(group => group.Paths.Length);
        await WriteAsync(saved, true, token).ConfigureAwait(false);

        async Task WriteAsync(LabelChange[] edits, bool record, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            await ops.ApplyLabelChangesAsync(edits, CancellationToken.None).ConfigureAwait(false);
            if (record)
            {
                Undo.Push(new UndoEntry
                {
                    Description = count == 1 ? "Edit labels" : $"Edit labels on {count:N0} items",
                    Undo = next => WriteAsync(reverse, false, next),
                    Redo = next => WriteAsync(saved, false, next),
                });
            }
            // The write has committed. A failed read cannot turn a successful Undo into a failed one.
            await _tags.LoadTagsAsync(ops, CancellationToken.None).ConfigureAwait(false);
            if (_tags.ReadError is { } issue) SetErrorMessageCore($"Labels saved. Refresh failed. {issue}");
            NotifyChanged();
        }
    }
}
