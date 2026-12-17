using System.Globalization;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// Listing presentation ported from frontend/src/lib/coreFileManager.ts.
/// </summary>
public static class EntryPresentation
{
    /// <summary>
    /// Row opacity for the file list: cut rows are dimmed most, hidden rows a little, others are opaque.
    /// </summary>
    public static double RowOpacity(bool isCut, bool isHidden) =>
        isCut ? 0.45 : isHidden ? 0.55 : 1.0;

    /// <summary>How sizes are written everywhere: one of <see cref="UiSettings.SizeFormatOptions"/>.</summary>
    public static string SizeFormat { get; private set; } = "binary";

    /// <summary>How dates are written everywhere: one of <see cref="UiSettings.DateFormatOptions"/>.</summary>
    public static string DateFormat { get; private set; } = "system";

    /// <summary>
    /// Sets how sizes and dates are written from now on, for the whole app. The app calls it when its settings are
    /// loaded or change; the workspace does not, so that nothing but the app's own settings decides it.
    /// </summary>
    public static void Configure(string? sizeFormat, string? dateFormat)
    {
        SizeFormat = UiSettings.NormalizeSizeFormat(sizeFormat);
        DateFormat = UiSettings.NormalizeDateFormat(dateFormat);
    }

    public static string FormatFileSize(ulong bytes, bool isDirectory = false)
    {
        if (isDirectory)
        {
            return "";
        }

        return FormatByteSize(bytes, "0.0", SizeFormat);
    }

    /// <summary>A size written in <paramref name="format"/>, whatever the app is set to.</summary>
    public static string FormatFileSize(ulong bytes, string format) =>
        FormatByteSize(bytes, "0.0", UiSettings.NormalizeSizeFormat(format));

    public static string FormatCompactFileSize(long bytes) =>
        FormatCompactFileSize((ulong)Math.Max(0, bytes));

    public static string FormatCompactFileSize(ulong bytes) =>
        FormatByteSize(bytes, "0.##", SizeFormat);

    /// <summary>A size written the short way in <paramref name="format"/>, whatever the app is set to.</summary>
    public static string FormatCompactFileSize(ulong bytes, string format) =>
        FormatByteSize(bytes, "0.##", UiSettings.NormalizeSizeFormat(format));

    private static readonly string[] BinaryUnits = ["B", "KB", "MB", "GB", "TB", "PB"];

    // The decimal units as the SI writes them: a small k for a thousand.
    private static readonly string[] DecimalUnits = ["B", "kB", "MB", "GB", "TB", "PB"];

    private static string FormatByteSize(ulong bytes, string fractionalFormat, string format)
    {
        if (format == "bytes")
        {
            return $"{bytes.ToString("N0", CultureInfo.CurrentCulture)} B";
        }

        var decimalUnits = format == "decimal";
        var units = decimalUnits ? DecimalUnits : BinaryUnits;
        double step = decimalUnits ? 1000 : 1024;
        double size = bytes;
        var unitIndex = 0;
        while (size >= step && unitIndex < units.Length - 1)
        {
            size /= step;
            unitIndex += 1;
        }

        return unitIndex == 0
            ? $"{size:0} {units[unitIndex]}"
            : $"{size.ToString(fractionalFormat, CultureInfo.CurrentCulture)} {units[unitIndex]}";
    }

    public static string FormatModified(string value) => FormatModified(value, DateFormat);

    /// <summary>A date written in <paramref name="format"/>, whatever the app is set to.</summary>
    public static string FormatModified(string value, string? format)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        var yearFirst = UiSettings.NormalizeDateFormat(format) == "iso";

        // Fast path for the Rust backend's standard "yyyy-MM-dd HH:mm" local timestamp format,
        // avoiding two full DateTimeOffset.TryParse state-machine runs per row.
        if (value.Length == 16
            && value[4] == '-'
            && value[7] == '-'
            && value[10] == ' '
            && value[13] == ':'
            && int.TryParse(value.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var year)
            && int.TryParse(value.AsSpan(5, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var month)
            && int.TryParse(value.AsSpan(8, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var day)
            && int.TryParse(value.AsSpan(11, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var hour)
            && int.TryParse(value.AsSpan(14, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var minute)
            && year is >= 1 and <= 9999
            && month is >= 1 and <= 12
            && hour <= 23
            && minute <= 59
            && day >= 1
            && day <= DateTime.DaysInMonth(year, month))
        {
            // The file service already writes its dates year first.
            return yearFirst
                ? value
                : new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Local)
                    .ToString("g", CultureInfo.CurrentCulture);
        }

        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var date)
            && !DateTimeOffset.TryParse(value, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, out date))
        {
            return value;
        }

        return yearFirst
            ? date.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
            : date.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
    }

    public static string FileType(FileEntry entry)
    {
        if (entry.IsDir)
        {
            return "Folder";
        }

        return string.IsNullOrEmpty(entry.Extension)
            ? "File"
            : $"{entry.Extension.ToUpperInvariant()} File";
    }

    public static string LabelsText(Tag[]? labels) => labels switch
    {
        null or [] => "",
        [var single] => single.Name,
        _ => string.Join(", ", labels.Select(label => label.Name)),
    };

    public static string ColumnText(FileEntry entry, string columnId)
    {
        return columnId switch
        {
            "name" => entry.Name,
            "labels" => LabelsText(entry.Labels),
            "rating" => AnnotationIndex.Stars(entry.Annotation?.Rating ?? 0),
            "note" => AnnotationIndex.SingleLine(entry.Annotation?.Note),
            "size" => FormatEntrySize(entry),
            "items" => FormatItemCount(entry),
            "date" or "modified" => FormatModified(entry.Modified),
            "created" => string.IsNullOrEmpty(entry.Created) ? "" : FormatModified(entry.Created),
            "accessed" => string.IsNullOrEmpty(entry.Accessed) ? "" : FormatModified(entry.Accessed),
            "attributes" => entry.Attributes ?? "",
            CloudAvailability.ColumnId => CloudAvailability.ColumnText(entry),
            "type" => FileType(entry),
            "extension" => FormatExtension(entry),
            "symlink" => LinkPresentation.ColumnText(entry),
            "path" => entry.Path,
            "parent" => PathRules.GetParentPath(entry.Path) ?? "",
            LazyColumns.DateTaken => entry.FactFor(LazyColumns.DateTaken) is { State: EntryFact.Ready } taken ? FormatModified(taken.Text) : "",
            LazyColumns.Dimensions or LazyColumns.Duration or LazyColumns.Camera or LazyColumns.Pages or LazyColumns.Names =>
                entry.FactFor(columnId) is { State: EntryFact.Ready } fact ? fact.Text : "",
            _ => "",
        };
    }

    /// <summary>What a lazy column's cell shows while its value is unknown and the row can have one.</summary>
    public const string PendingMark = "\u2026";

    /// <summary>
    /// A cell's text: the column's value, or <see cref="PendingMark"/> in a lazy column whose value the row can have
    /// but has not read yet. A fact that settled without a value (none, unsupported, failed) shows nothing.
    /// </summary>
    public static string CellText(FileEntry entry, FileListColumn column)
    {
        var text = ColumnText(entry, column.Id);
        if (text.Length == 0
            && column.FactKind is { } kind
            && LazyColumns.CanHaveValue(kind, entry)
            && entry.FactFor(kind) is null)
        {
            return PendingMark;
        }

        return text;
    }

    public static string FormatEntrySize(FileEntry entry)
    {
        // A folder shows no size until it was measured; an empty measured folder shows 0 B.
        return entry.IsDir && entry.Size == 0 && entry.FactFor(LazyColumns.FolderSize) is not { State: EntryFact.Ready }
            ? ""
            : FormatFileSize(entry.Size);
    }

    public static string FormatItemCount(FileEntry entry)
    {
        if (!entry.IsDir || entry.ItemCount is not { } count)
        {
            return "";
        }

        return count == 1 ? "1 item" : $"{count:N0} items";
    }

    public static string EntryIcon(FileEntry entry)
    {
        return entry.IsDir ? "\uE8B7" : "\uE8A5";
    }

    /// <summary>
    /// A row's secondary text: the plugin decoration's text as the plugin gave it (the host adds no prefix), the link
    /// target, and the parent folder or the extension when nothing else is shown.
    /// </summary>
    public static string ContentSecondaryText(
        string? parentText,
        string? decorationText,
        string? symlinkText,
        string? extensionText = null,
        bool includeParent = false)
    {
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(decorationText))
        {
            parts.Add(decorationText.Trim());
        }

        if (!string.IsNullOrWhiteSpace(symlinkText))
        {
            var trimmedSymlink = symlinkText.Trim();
            parts.Add(trimmedSymlink.StartsWith("→", StringComparison.Ordinal)
                ? trimmedSymlink
                : $"→ {trimmedSymlink}");
        }

        if ((includeParent || parts.Count == 0) && !string.IsNullOrWhiteSpace(parentText))
        {
            parts.Add(parentText.Trim());
        }
        else if (parts.Count == 0 && !string.IsNullOrWhiteSpace(extensionText))
        {
            parts.Add(extensionText.Trim());
        }

        return string.Join("  •  ", parts);
    }

    public static bool IsHiddenFromUser(FileEntry entry)
    {
        return entry.IsHidden
            || entry.IsSystem
            || (!string.IsNullOrEmpty(entry.Name) && entry.Name[0] == '.');
    }

    public const int DefaultProgressiveViewportCount = 256;

    public static IReadOnlyList<FileEntry> FilterEntries(
        IEnumerable<FileEntry> entries,
        string query = "",
        bool showHidden = false)
    {
        var filter = new FolderFilter(query);
        var list = entries is ICollection<FileEntry> collection
            ? new List<FileEntry>(collection.Count)
            : new List<FileEntry>();
        foreach (var entry in entries)
        {
            if (filter.Matches(entry, showHidden))
            {
                list.Add(entry);
            }
        }

        return list;
    }

    /// <param name="decorationText">
    /// The decoration text of a row path, which the status column (<see cref="ColumnLayout.DecorationColumnId"/>) sorts
    /// by; without it every row sorts as undecorated.
    /// </param>
    public static IReadOnlyList<FileEntry> SortEntries(
        IEnumerable<FileEntry> entries,
        string sortBy = "name",
        bool sortAsc = true,
        bool keepFoldersOnTop = true,
        Func<string, string?>? decorationText = null,
        bool naturalSort = true)
    {
        var list = entries is List<FileEntry> ownedList ? [.. ownedList] : entries.ToList();
        SortEntriesInPlace(list, sortBy, sortAsc, keepFoldersOnTop, decorationText, naturalSort);
        return list;
    }

    internal static void SortEntriesInPlace(
        List<FileEntry> list,
        string sortBy = "name",
        bool sortAsc = true,
        bool keepFoldersOnTop = true,
        Func<string, string?>? decorationText = null,
        bool naturalSort = true)
    {
        if (list.Count <= 1)
        {
            return;
        }

        var direction = sortAsc ? 1 : -1;
        var normalizedSortBy = (sortBy ?? "name").Trim().ToLowerInvariant();
        var text = TextOrder(naturalSort);
        list.Sort((left, right) => CompareEntries(left, right, normalizedSortBy, direction, keepFoldersOnTop, decorationText, text));
    }

    /// <summary>
    /// The order of names and of the other text columns: the user's culture, ignoring case, and with
    /// <paramref name="naturalSort"/> a run of digits by its value, so that <c>file2</c> comes before
    /// <c>file10</c>. The file service orders the rows it sorts the same way (its collator's numeric option).
    /// </summary>
    internal static Comparison<string> TextOrder(bool naturalSort)
    {
        if (!naturalSort)
        {
            return StringComparer.CurrentCultureIgnoreCase.Compare;
        }

        var culture = CultureInfo.CurrentCulture.CompareInfo;
        return (left, right) => culture.Compare(left, right, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);
    }

    public static IReadOnlyList<FileEntry> VisibleEntries(
        IEnumerable<FileEntry> entries,
        string filterQuery = "",
        bool showHidden = false,
        string sortBy = "name",
        bool sortAsc = true,
        bool keepFoldersOnTop = true,
        Func<string, string?>? decorationText = null,
        bool naturalSort = true)
    {
        var filtered = FilterEntries(entries, filterQuery, showHidden);
        if (filtered is List<FileEntry> list)
        {
            SortEntriesInPlace(list, sortBy, sortAsc, keepFoldersOnTop, decorationText, naturalSort);
            return list;
        }

        return SortEntries(filtered, sortBy, sortAsc, keepFoldersOnTop, decorationText, naturalSort);
    }

    /// <summary>
    /// Streams the initial viewport rows during progressive directory enumeration of large folders
    /// so the UI does not wait for a full scan/sort pass before rendering the first screenful.
    /// </summary>
    public static IReadOnlyList<FileEntry> VisibleViewportEntries(
        IEnumerable<FileEntry> entries,
        string filterQuery = "",
        bool showHidden = false,
        string sortBy = "name",
        bool sortAsc = true,
        bool keepFoldersOnTop = true,
        bool listingInProgress = false,
        int progressiveViewportLimit = DefaultProgressiveViewportCount,
        Func<string, string?>? decorationText = null,
        bool naturalSort = true)
    {
        if (!listingInProgress || progressiveViewportLimit <= 0)
        {
            return VisibleEntries(entries, filterQuery, showHidden, sortBy, sortAsc, keepFoldersOnTop, decorationText, naturalSort);
        }

        var filter = new FolderFilter(filterQuery);
        var viewportEntries = new List<FileEntry>(Math.Min(progressiveViewportLimit, DefaultProgressiveViewportCount));
        foreach (var entry in entries)
        {
            if (!filter.Matches(entry, showHidden))
            {
                continue;
            }

            viewportEntries.Add(entry);
            if (viewportEntries.Count >= progressiveViewportLimit)
            {
                break;
            }
        }

        SortEntriesInPlace(viewportEntries, sortBy, sortAsc, keepFoldersOnTop, decorationText, naturalSort);
        return viewportEntries;
    }

    private static int CompareEntries(
        FileEntry left,
        FileEntry right,
        string normalizedSortBy,
        int direction,
        bool keepFoldersOnTop,
        Func<string, string?>? decorationText,
        Comparison<string> text)
    {
        if (keepFoldersOnTop && left.IsDir != right.IsDir)
        {
            return left.IsDir ? -1 : 1;
        }

        var primary = CompareColumn(left, right, normalizedSortBy, decorationText, text) * direction;
        if (primary != 0)
        {
            return primary;
        }

        return text(left.Name, right.Name);
    }

    private static int CompareColumn(
        FileEntry left,
        FileEntry right,
        string normalizedSortBy,
        Func<string, string?>? decorationText,
        Comparison<string> text)
    {
        switch (normalizedSortBy)
        {
            case "labels":
            {
                var a = left.Labels ?? [];
                var b = right.Labels ?? [];
                for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
                {
                    int comparison = text(a[i].Name, b[i].Name);
                    if (comparison != 0) return comparison;
                }
                return a.Length.CompareTo(b.Length);
            }
            case "rating":
                return (left.Annotation?.Rating ?? 0).CompareTo(right.Annotation?.Rating ?? 0);
            case "note":
                return text(left.Annotation?.Note ?? "", right.Annotation?.Note ?? "");
            case "size":
                return left.Size.CompareTo(right.Size);
            case "modified":
            case "date":
                return ParseModifiedMillis(left.Modified).CompareTo(ParseModifiedMillis(right.Modified));
            case "created":
                return ParseModifiedMillis(left.Created).CompareTo(ParseModifiedMillis(right.Created));
            case "accessed":
                return ParseModifiedMillis(left.Accessed).CompareTo(ParseModifiedMillis(right.Accessed));
            case "attributes":
                return StringComparer.OrdinalIgnoreCase.Compare(left.Attributes ?? "", right.Attributes ?? "");
            case CloudAvailability.ColumnId:
                return CloudAvailability.SortRank(left).CompareTo(CloudAvailability.SortRank(right));
            case "extension":
                return text(left.Extension ?? "", right.Extension ?? "");
            case "type":
            {
                var leftType = left.IsDir ? "folder" : (left.Extension ?? "");
                var rightType = right.IsDir ? "folder" : (right.Extension ?? "");
                return text(leftType, rightType);
            }
            case "items":
                return (left.ItemCount ?? 0UL).CompareTo(right.ItemCount ?? 0UL);
            case LazyColumns.Camera:
                return text(
                    ColumnText(left, LazyColumns.Camera),
                    ColumnText(right, LazyColumns.Camera));
            case LazyColumns.Dimensions:
            case LazyColumns.Duration:
            case LazyColumns.DateTaken:
            case LazyColumns.Pages:
            case LazyColumns.Names:
                // Unknown and valueless rows sort before every value; equal values fall back to the name.
                return FactSort(left, normalizedSortBy).CompareTo(FactSort(right, normalizedSortBy));
            case ColumnLayout.DecorationColumnId:
                return text(
                    decorationText?.Invoke(left.Path) ?? "",
                    decorationText?.Invoke(right.Path) ?? "");
            case "path":
                return text(left.Path ?? "", right.Path ?? "");
            case "parent":
                return text(
                    PathRules.GetParentPath(left.Path) ?? "",
                    PathRules.GetParentPath(right.Path) ?? "");
            case "symlink":
                return text(
                    LinkPresentation.ColumnText(left),
                    LinkPresentation.ColumnText(right));
            default:
                return text(left.Name, right.Name);
        }
    }

    private static double FactSort(FileEntry entry, string kind)
    {
        var fact = entry.FactFor(kind);
        if (fact is not { State: EntryFact.Ready })
        {
            return -1;
        }

        return fact.Sort ?? -1;
    }

    internal static long ParseModifiedMillis(string? modified)
    {
        return !string.IsNullOrEmpty(modified) && DateTimeOffset.TryParse(modified, out var date)
            ? date.ToUnixTimeMilliseconds()
            : 0L;
    }

    private static string FormatExtension(FileEntry entry)
    {
        if (entry.IsDir)
        {
            return "";
        }

        var extension = (entry.Extension ?? "").Trim().TrimStart('.');
        return extension.Length == 0 ? "" : "." + extension;
    }
}
