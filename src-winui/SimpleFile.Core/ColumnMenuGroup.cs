namespace SimpleFile.Core;

/// <summary>The header and the Details background share a picker. The unnamed group sits at its root.</summary>
public sealed record ColumnMenuGroup(string? Label, IReadOnlyList<FileListColumn> Columns)
{
    public static IEnumerable<ColumnMenuGroup> For(ColumnLayout layout)
    {
        var common = new List<FileListColumn>();
        var details = new List<FileListColumn>();
        var paths = new List<FileListColumn>();
        var ratings = new List<FileListColumn>();
        var media = new List<FileListColumn>();
        var custom = new List<FileListColumn>();

        // Use the pane's actual columns so a display rule keeps its name and future columns stay reachable.
        foreach (var column in layout.Columns)
        {
            if (column.Id == "name") continue;
            var group = column.Id switch
            {
                "size" or "date" or "type" => common,
                ColumnLayout.DecorationColumnId or "symlink" or "path" or "parent" => paths,
                "labels" or "rating" or "note" => ratings,
                "dimensions" or "duration" or "date_taken" or "camera" or "pages" or "names" => media,
                var id when DisplayRule.IsColumn(id) => custom,
                _ => details,
            };
            group.Add(column);
        }

        yield return new(null, common);
        yield return new("File details", details);
        yield return new("Paths and status", paths);
        yield return new("Ratings and notes", ratings);
        yield return new("Media and documents", media);
        if (custom.Count > 0) yield return new("Custom columns", custom);
    }
}
