namespace SimpleFile.Core;

public sealed class FileListColumn
{
    public FileListColumn(string id, string label, string sort, double width, double minWidth, double maxWidth)
    {
        Id = id;
        Label = label;
        Sort = sort;
        Width = width;
        MinWidth = minWidth;
        MaxWidth = maxWidth;
    }

    public string Id { get; }
    public string Label { get; }
    public string Sort { get; }

    /// <summary>The fact kind (<see cref="LazyColumns"/>) this column shows on demand, or null for a free column.</summary>
    public string? FactKind { get; init; }

    public bool IsLazy => FactKind is not null;
    public double Width { get; set; }
    public double MinWidth { get; }
    public double MaxWidth { get; }
}

/// <summary>
/// The Details view's columns, their default widths, the presets and each pane's visible set.
/// </summary>
public sealed class ColumnLayout
{
    public const double UnboundedMaxWidth = 10000;

    /// <summary>
    /// The status column, which shows and sorts by the plugin row decorations. It keeps the id <c>git</c>, so saved
    /// layouts, presets and sort settings from before the Git plugin still load.
    /// </summary>
    public const string DecorationColumnId = "git";
    public const double CompactPaneWidth = 560;

    public static readonly string[] DefaultVisible = ["name", "size", "date", "type"];
    public static readonly string[] CompactVisible = ["name", "size", "date"];

    public static readonly IReadOnlyDictionary<string, string[]> Presets = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["default"] = ["name", "size", "date", "type"],
        ["details"] = ["name", "size", "items", "date", "type", "extension"],
        ["media"] = ["name", "size", "date", "extension", "type"],
        ["developer"] = ["name", "size", "date", "extension", "git", "symlink", "path"],
        ["photo"] = ["name", "date", "size", "extension", "type"],
    };

    public ColumnLayout()
    {
        Columns =
        [
            new("name", "Name", "name", 240, 80, UnboundedMaxWidth),
            // Free for files; a folder's size is a fact read on demand.
            new("size", "Size", "size", 100, 36, UnboundedMaxWidth) { FactKind = LazyColumns.FolderSize },
            new("items", "Items", "items", 86, 36, UnboundedMaxWidth) { FactKind = LazyColumns.ItemCount },
            new("date", "Modified", "date", 160, 36, UnboundedMaxWidth),
            new("created", "Created", "created", 160, 36, UnboundedMaxWidth),
            new("accessed", "Accessed", "accessed", 160, 36, UnboundedMaxWidth),
            new("attributes", "Attributes", "attributes", 90, 36, UnboundedMaxWidth),
            new("type", "Type", "type", 100, 36, UnboundedMaxWidth),
            new("extension", "Ext", "extension", 72, 36, UnboundedMaxWidth),
            new(DecorationColumnId, "Status", DecorationColumnId, 92, 36, UnboundedMaxWidth),
            // The id stays "symlink" so saved layouts keep the column.
            new("symlink", "Link", "symlink", 180, 36, UnboundedMaxWidth),
            new("path", "Path", "path", 220, 36, UnboundedMaxWidth),
            new("parent", "Parent", "parent", 180, 36, UnboundedMaxWidth),
            new("dimensions", "Dimensions", "dimensions", 120, 36, UnboundedMaxWidth) { FactKind = LazyColumns.Dimensions },
            new("duration", "Duration", "duration", 90, 36, UnboundedMaxWidth) { FactKind = LazyColumns.Duration },
            new("date_taken", "Date taken", "date_taken", 160, 36, UnboundedMaxWidth) { FactKind = LazyColumns.DateTaken },
            new("camera", "Camera", "camera", 140, 36, UnboundedMaxWidth) { FactKind = LazyColumns.Camera },
            new("pages", "Pages", "pages", 70, 36, UnboundedMaxWidth) { FactKind = LazyColumns.Pages },
            new("names", "Names", "names", 70, 36, UnboundedMaxWidth) { FactKind = LazyColumns.Names },
        ];
        VisibleIds = [.. DefaultVisible];
    }

    public event EventHandler? Changed;

    public List<FileListColumn> Columns { get; }

    public List<string> VisibleIds { get; }

    public IReadOnlyList<FileListColumn> VisibleColumns =>
        VisibleIds
            .Select(id => Columns.FirstOrDefault(column => column.Id == id))
            .Where(column => column is not null)
            .Cast<FileListColumn>()
            .ToList();

    public double VisibleWidth => VisibleColumns.Sum(column => column.Width);

    public bool IsVisible(string id)
    {
        return VisibleIds.Any(visible => string.Equals(visible, id, StringComparison.Ordinal));
    }

    public FileListColumn? Find(string id)
    {
        return Columns.FirstOrDefault(column => string.Equals(column.Id, id, StringComparison.Ordinal));
    }

    public double WidthOf(string id)
    {
        return Find(id)?.Width ?? 100;
    }

    public void Resize(string id, double width)
    {
        var column = Find(id);
        if (column is null)
        {
            return;
        }

        column.Width = Math.Clamp(width, column.MinWidth, column.MaxWidth);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void ApplyPreset(string preset)
    {
        if (!Presets.TryGetValue(preset, out var ids))
        {
            ids = DefaultVisible;
        }

        VisibleIds.Clear();
        VisibleIds.AddRange(ids.Where(id => Find(id) is not null));
        if (VisibleIds.Count == 0)
        {
            VisibleIds.AddRange(DefaultVisible);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Shows or hides a column, keeping the order of the rest; the name column never hides.</summary>
    public void SetVisible(string id, bool visible)
    {
        if (Find(id) is null || (id == "name" && !visible))
        {
            return;
        }

        var shown = IsVisible(id);
        if (visible == shown)
        {
            return;
        }

        if (visible)
        {
            VisibleIds.Add(id);
        }
        else
        {
            VisibleIds.RemoveAll(visibleId => string.Equals(visibleId, id, StringComparison.Ordinal));
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Moves a shown column to <paramref name="index"/> among the shown ones. The name column stays where it is, the
    /// first, and no column moves in front of it. False when nothing moved.
    /// </summary>
    public bool Move(string id, int index)
    {
        var from = VisibleIds.FindIndex(visible => string.Equals(visible, id, StringComparison.Ordinal));
        if (from < 0 || id == "name")
        {
            return false;
        }

        var first = VisibleIds.Count > 0 && VisibleIds[0] == "name" ? 1 : 0;
        var to = Math.Clamp(index, first, VisibleIds.Count - 1);
        if (to == from)
        {
            return false;
        }

        VisibleIds.RemoveAt(from);
        VisibleIds.Insert(to, id);
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>Whether <see cref="Move"/> can take a shown column one place left (-1) or right (+1).</summary>
    public bool CanMove(string id, int delta)
    {
        var from = VisibleIds.FindIndex(visible => string.Equals(visible, id, StringComparison.Ordinal));
        if (from < 0 || id == "name" || delta == 0)
        {
            return false;
        }

        var first = VisibleIds[0] == "name" ? 1 : 0;
        var to = from + Math.Sign(delta);
        return to >= first && to < VisibleIds.Count;
    }

    public List<string> SnapshotVisibleIds()
    {
        return VisibleIds
            .Where(id => Find(id) is not null)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    public void RestoreVisibleIds(IReadOnlyList<string>? ids)
    {
        if (ids is null || ids.Count == 0)
        {
            return;
        }

        var visible = ids
            .Where(id => !string.IsNullOrWhiteSpace(id) && Find(id) is not null)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (visible.Count == 0)
        {
            return;
        }

        VisibleIds.Clear();
        VisibleIds.AddRange(visible);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public Dictionary<string, double> SnapshotWidths()
    {
        return Columns.ToDictionary(column => column.Id, column => column.Width, StringComparer.Ordinal);
    }

    public void RestoreWidths(IReadOnlyDictionary<string, double>? widths)
    {
        if (widths is null)
        {
            return;
        }

        foreach (var (id, width) in widths)
        {
            var column = Find(id);
            if (column is not null)
            {
                column.Width = Math.Clamp(width, column.MinWidth, column.MaxWidth);
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <param name="decorationsAvailable">
    /// Whether a plugin decorates rows. Without one the compact projection drops the status column, as it dropped the
    /// Git column while Git integration was off.
    /// </param>
    public ColumnLayout EffectiveForPaneWidth(double paneWidth, bool dualPane, bool decorationsAvailable)
    {
        var effective = Clone();
        if (!ShouldUseCompactColumns(paneWidth, dualPane))
        {
            return effective;
        }

        var compactIds = CompactVisible
            .Where(IsVisible)
            .ToList();
        if (decorationsAvailable && IsVisible(DecorationColumnId))
        {
            compactIds.Add(DecorationColumnId);
        }

        if (compactIds.Count == 0)
        {
            compactIds.Add("name");
        }

        // Keep every chosen column accessible by horizontal scrolling. Only the
        // leading columns and widths adapt; the saved layout is never rewritten.
        compactIds.AddRange(VisibleIds.Where(id => !compactIds.Contains(id, StringComparer.Ordinal)
            && (decorationsAvailable || id != DecorationColumnId)));

        effective.RestoreVisibleIds(compactIds);
        ApplyCompactWidths(effective, paneWidth);
        return effective;
    }

    public static bool ShouldUseCompactColumns(double paneWidth, bool dualPane)
    {
        if (double.IsNaN(paneWidth) || paneWidth <= 0)
        {
            return false;
        }

        return paneWidth < CompactPaneWidth || (dualPane && paneWidth < CompactPaneWidth + 120);
    }

    private ColumnLayout Clone()
    {
        var clone = new ColumnLayout();
        clone.RestoreVisibleIds(SnapshotVisibleIds());
        clone.RestoreWidths(SnapshotWidths());
        return clone;
    }

    private static void ApplyCompactWidths(ColumnLayout columns, double paneWidth)
    {
        columns.Resize("size", Math.Min(columns.WidthOf("size"), 86));
        columns.Resize("date", Math.Min(columns.WidthOf("date"), 136));
        columns.Resize(DecorationColumnId, Math.Min(columns.WidthOf(DecorationColumnId), 82));

        var supportingWidth = columns.VisibleColumns
            .Where(column => column.Id is "size" or "date" or DecorationColumnId)
            .Sum(column => column.Width);
        var availableNameWidth = double.IsNaN(paneWidth) || paneWidth <= 0
            ? 220
            : paneWidth - supportingWidth - 36;
        columns.Resize("name", Math.Clamp(availableNameWidth, 160, 260));
    }
}

public static class SidebarSectionVisibility
{
    public static bool QuickAccess(UiSettings settings) => settings.ShowQuickAccess;

    public static bool FolderTree(UiSettings settings, int rowCount) =>
        settings.ShowFolderTree && rowCount > 0;

    public static bool Bookmarks(UiSettings settings) => settings.ShowBookmarks;

    public static bool Recent(UiSettings settings, int rowCount) =>
        settings.ShowRecentLocations && rowCount > 0;

    public static bool SmartFolders(UiSettings settings, int rowCount, bool searchActive) =>
        settings.ShowSmartFolders && (rowCount > 0 || searchActive);

    public static bool Tags(UiSettings settings, int rowCount, bool activeTagFilter) =>
        settings.ShowTags && (rowCount > 0 || activeTagFilter);
}
