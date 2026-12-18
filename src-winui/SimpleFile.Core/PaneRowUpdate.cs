namespace SimpleFile.Core;

/// <summary>Details keeps selection by path. The other views keep selected row objects.</summary>
internal interface IPaneRowView
{
    IEnumerable<string> SelectedPaths { get; }
    void BeginUpdate();
    void FollowRenames(IReadOnlyList<PathRename> renames);
    void Bind();
    void Clear();
    void EndUpdate();
    void SelectRows(IReadOnlySet<string> paths);
}

internal static class PaneRowUpdate
{
    internal static void Apply(IPaneRowView view, IReadOnlyList<PathRename> renames, Action<string>? timing = null)
    {
        var renamed = renames.Count == 0 ? null : FollowSelection(view.SelectedPaths, renames);
        view.BeginUpdate();
        try
        {
            view.FollowRenames(renames);
            view.Bind();
            timing?.Invoke("rows");
        }
        finally { view.EndUpdate(); }

        if (renamed is { Count: > 0 }) view.SelectRows(renamed);
        timing?.Invoke("rows-bound");
    }

    internal static void Clear(IPaneRowView view)
    {
        view.BeginUpdate();
        try { view.Clear(); }
        finally { view.EndUpdate(); }
    }

    private static HashSet<string>? FollowSelection(IEnumerable<string> paths, IReadOnlyList<PathRename> renames)
    {
        var selected = new HashSet<string>(paths, StringComparer.Ordinal);
        if (selected.Count == 0) return null;
        var renamed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rename in renames)
        {
            // Follow a chain in event order, including case-only changes.
            if (!selected.Remove(rename.From)) continue;
            selected.Add(rename.To);
            renamed.Remove(rename.From);
            renamed.Add(rename.To);
        }
        return renamed;
    }
}
