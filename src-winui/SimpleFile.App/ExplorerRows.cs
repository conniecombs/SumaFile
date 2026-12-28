using System.Globalization;
using Microsoft.UI.Xaml;
using SimpleFile.Core;
using SimpleFile.Ipc;
using DriveInfo = SimpleFile.Ipc.DriveInfo;

namespace SimpleFile.App;

public sealed class FileRow : IInspectionEntryPresentation
{
    internal bool IsPending { get; init; }
    internal bool IsResult { get; set; }
    internal ContentHit? Hit { get; set; }
    internal string SearchTip => Hit is { } hit
        ? $"{Path}\nLine {hit.Line:N0}   {hit.Before}{hit.Matched}{hit.After}" : Path;
    internal int VectorIndex { get; set; } = -1;
    internal PaneDifference Difference { get; set; }

    // A page's entry objects stay stable until the service replaces that page.
    // Lazy columns publish new facts dictionaries on the existing entry.
    internal FileEntry? Source { get; init; }
    internal FileAnnotation? Annotation { get; init; }
    internal Tag[]? SourceLabels { get; init; }
    private IReadOnlyDictionary<string, EntryFact>? SourceFacts { get; init; }
    private ulong? SourceItems { get; init; }
    internal bool StillRepresents(FileEntry entry) => ReferenceEquals(Source, entry) && Annotation == entry.Annotation
        && ReferenceEquals(SourceFacts, entry.Facts) && SourceItems == entry.ItemCount && Size == entry.Size;

    // A normal folder can keep the current row on a workspace notification.
    // ToFileRow still checks the entry, cut state, annotation, labels and facts.
    internal bool CanReuseInFolder(PaneId pane) =>
        Pane == pane && !IsResult && !IsPending && Difference == PaneDifference.None
        && SourceLabels is null && TagName.Length == 0 && DecorationPlugins.Count == 0
        && DecorationText.Length == 0 && DecorationBrushKey.Length == 0 && DecorationTooltip.Length == 0
        && _dateFormat == EntryPresentation.DateFormat && _sizeFormat == EntryPresentation.SizeFormat;

    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public bool IsDir { get; set; }
    public bool IsSymlink { get; set; }
    public string Icon { get; set; } = "";
    // Most of a service page is off screen. Format only the columns a view
    // actually reads. Keep the formats of this snapshot, even if settings
    // change before a previously hidden cell is compared to its replacement.
    private readonly string _dateFormat = EntryPresentation.DateFormat;
    private readonly string _sizeFormat = EntryPresentation.SizeFormat;
    public string SizeText
    {
        get => field ??= Source is null ? "" : EntryPresentation.FormatFileSize(Size, _sizeFormat);
        set;
    }
    public string ItemsText { get; set; } = "";
    public string ModifiedText
    {
        get => field ??= Source is null ? "" : EntryPresentation.FormatModified(Source.Modified, _dateFormat);
        set;
    }
    public string CreatedText
    {
        get => field ??= Source is null ? "" : EntryPresentation.FormatModified(Source.Created, _dateFormat);
        set;
    }
    public string AccessedText
    {
        get => field ??= Source is null ? "" : EntryPresentation.FormatModified(Source.Accessed, _dateFormat);
        set;
    }
    public string AttributesText { get; set; } = "";
    public string AvailabilityText
    {
        get => field ??= Source is null ? "" : CloudAvailability.ColumnText(Source);
        set;
    }
    public string TypeText
    {
        get => field ??= Source is null ? "" : EntryPresentation.FileType(Source);
        set;
    }
    public bool IsCut { get; set; }
    public ulong Size { get; set; }
    public string Extension { get; set; } = "";
    public string ExtensionText
    {
        get => field ??= Source is null ? "" : EntryPresentation.ColumnText(Source, "extension");
        set;
    }
    /// <summary>The row's plugin decoration text (the status column and the secondary text), or empty.</summary>
    public string DecorationText { get; set; } = "";
    /// <summary>The decoration's theme brush key as the plugin gave it; drawn through <see cref="DecorationBrushKeys"/>.</summary>
    public string DecorationBrushKey { get; set; } = "";
    /// <summary>The decoration's tooltip, or empty.</summary>
    public string DecorationTooltip { get; set; } = "";
    /// <summary>Every plugin that decorates this row, for the <c>hasDecoration</c> of <c>when</c> expressions.</summary>
    public IReadOnlySet<string> DecorationPlugins { get; set; } = NoDecorationPlugins;
    public string SymlinkText { get; set; } = "";
    /// <summary>The link's kind (<c>junction</c>, <c>symbolic-file</c>…), or null for anything that is not a link.</summary>
    public string? LinkKind { get; set; }
    /// <summary>Whether the link's target is there (<c>ok</c>, <c>broken</c>, <c>not-checked</c>), or null.</summary>
    public string? LinkState { get; set; }
    /// <summary>The Link column's text: "Junction to …", "Broken link to …", or the Recycle Bin's original location.</summary>
    public string LinkText { get; set; } = "";
    /// <summary>The glyph over the icon of a link, or null.</summary>
    public string? LinkBadge { get; set; }
    public string PathText { get; set; } = "";
    public string ParentText
    {
        get => field ??= Source is null ? "" : EntryPresentation.ColumnText(Source, "parent");
        set;
    }
    // Lead with the containing folder when the full path would be clipped.
    internal string LocationText
    {
        get
        {
            var path = ParentText;
            var prefix = Hit is { } hit ? $"Line {hit.Line:N0}  ·  " : "";
            if (!IsResult || path.Length < 23) return prefix + path;
            var nearest = System.IO.Path.GetFileName(path);
            return nearest.Length > 0 && nearest != path ? $"{prefix}{nearest}  ·  {path}" : prefix + path;
        }
    }
    public string TagColor { get; set; } = "";
    public string TagName { get; set; } = "";
    public PaneId Pane { get; set; } = PaneId.Primary;
    public bool IsHidden { get; set; }
    /// <summary>
    /// The lazy columns' cells by column id: the value, or <see cref="EntryPresentation.PendingMark"/> while the row
    /// can have one that has not been read. Folders' size and items cells are among them.
    /// </summary>
    public IReadOnlyDictionary<string, string> LazyCells
    {
        get => field ??= Source is null ? NoLazyCells : LazyCellsOf(Source);
        set;
    }
    private static readonly IReadOnlySet<string> NoDecorationPlugins = new HashSet<string>(StringComparer.Ordinal);
    private static readonly IReadOnlyDictionary<string, string> NoLazyCells = new Dictionary<string, string>(StringComparer.Ordinal);
    private static readonly IReadOnlyList<FileListColumn> LazyColumnDefinitions = new ColumnLayout().Columns.Where(column => column.IsLazy).ToList();

    public string AutomationName
    {
        get
        {
            var text = IsDir ? $"Folder {Name}" : $"File {Name}";
            if (TagName.Length > 0) text += $", labels {TagName}";
            if (Annotation is { Rating: > 0 } rated) text += $", rated {rated.Rating} of 5";
            if (Annotation is { Note.Length: > 0 }) text += ", has a note";
            return text;
        }
    }

    public string ColumnText(string columnId)
    {
        return columnId switch
        {
            "name" => Name,
            "labels" => TagName,
            "rating" => AnnotationIndex.Stars(Annotation?.Rating ?? 0),
            "note" => AnnotationIndex.SingleLine(Annotation?.Note),
            "size" => IsDir ? LazyCells.GetValueOrDefault("size", SizeText) : SizeText,
            "items" => IsDir ? LazyCells.GetValueOrDefault("items", ItemsText) : ItemsText,
            "date" or "modified" => ModifiedText,
            "created" => CreatedText,
            "accessed" => AccessedText,
            "attributes" => AttributesText,
            CloudAvailability.ColumnId => AvailabilityText,
            "type" => TypeText,
            "extension" => ExtensionText,
            "git" => DecorationText,
            "symlink" => LinkText,
            "path" => PathText,
            "parent" => LocationText,
            _ when Source is { } source && DisplayRule.IsColumn(columnId) => ColumnLayoutHost.For(Pane).Rules.Cell(
                columnId, FileVariables.From(source, DateTimeOffset.Now)),
            _ => LazyCells.GetValueOrDefault(columnId, ""),
        };
    }

    public static FileRow From(FileEntry entry, bool isCut = false, Tag? tag = null, PaneId pane = PaneId.Primary)
    {
        var row = new FileRow
        {
            Source = entry,
            Annotation = entry.Annotation,
            SourceLabels = entry.Labels,
            SourceFacts = entry.Facts,
            SourceItems = entry.ItemCount,
            Name = entry.Name,
            Path = entry.Path,
            IsDir = entry.IsDir,
            Icon = EntryPresentation.EntryIcon(entry),
            ItemsText = EntryPresentation.ColumnText(entry, "items"),
            AttributesText = EntryPresentation.ColumnText(entry, "attributes"),
            IsCut = isCut,
            Size = entry.Size,
            Extension = entry.Extension ?? "",
            SymlinkText = entry.SymlinkTarget ?? "",
            IsSymlink = entry.IsSymlink,
            LinkKind = entry.LinkKind,
            LinkState = entry.LinkState,
            LinkText = LinkPresentation.ColumnText(entry),
            LinkBadge = LinkPresentation.BadgeGlyph(entry),
            PathText = entry.Path,
            TagColor = tag?.Color ?? "",
            TagName = entry.Labels == null ? tag?.Name ?? "" : EntryPresentation.LabelsText(entry.Labels),
            Pane = pane,
            IsHidden = EntryPresentation.IsHiddenFromUser(entry),
        };

        if (entry.IsDir) row.SizeText = EntryPresentation.FormatEntrySize(entry);
        if (entry.IsDir || entry.Facts is not null) row.LazyCells = row.LazyCellsOf(entry);
        return row;
    }

    /// <summary>Whether every lazy cell reads the same as <paramref name="other"/>'s: a "…" that filled in is a changed row.</summary>
    public bool SameLazyCells(FileRow other)
    {
        if (LazyCells.Count != other.LazyCells.Count)
        {
            return false;
        }

        foreach (var (id, text) in LazyCells)
        {
            if (!other.LazyCells.TryGetValue(id, out var otherText) || !string.Equals(text, otherText, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    // A plain file had no facts when its row was made. Reading them from
    // the live entry later could hide a change from SameLazyCells. Only
    // eligibility is stable, so derive the pending marks from that alone.
    private IReadOnlyDictionary<string, string> LazyCellsOf(FileEntry entry)
    {
        Dictionary<string, string>? cells = null;
        foreach (var column in LazyColumnDefinitions)
        {
            if (!entry.IsDir && column.FactKind is LazyColumns.FolderSize or LazyColumns.ItemCount) continue;
            var text = !entry.IsDir && SourceFacts is null
                ? LazyColumns.CanHaveValue(column.FactKind!, entry) ? EntryPresentation.PendingMark : ""
                : EntryPresentation.CellText(entry, column);
            if (text.Length == 0)
            {
                continue;
            }

            cells ??= new Dictionary<string, string>(StringComparer.Ordinal);
            cells[column.Id] = text;
        }

        return cells ?? NoLazyCells;
    }
}

public sealed class DriveRow
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string Icon { get; set; } = "";
    public string Badge { get; set; } = "";
    public string Description { get; set; } = "";
    public string UsageText { get; set; } = "";
    public double UsedPercent { get; set; }
    public bool ShowUsage { get; set; }
    public bool IsActive { get; set; }
    public DriveInfo Source { get; set; } = new();
    public Visibility UsageVisibility => ShowUsage ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BadgeVisibility => string.IsNullOrWhiteSpace(Badge) ? Visibility.Collapsed : Visibility.Visible;
    public Visibility DescriptionVisibility => string.IsNullOrWhiteSpace(Description) ? Visibility.Collapsed : Visibility.Visible;
    public double RowOpacity => Badge.Equals("Offline", StringComparison.OrdinalIgnoreCase) ? 0.62 : 1.0;
    public string AutomationName
    {
        get
        {
            var details = new[] { Name, Path, Badge, Description, UsageText }
                .Where(part => !string.IsNullOrWhiteSpace(part));
            return string.Join(", ", details);
        }
    }

    public static DriveRow From(DriveInfo drive, string currentPath)
    {
        var usedPercent = 0d;
        var showUsage = drive.TotalSpace > 0;
        if (showUsage)
        {
            var used = drive.TotalSpace > drive.FreeSpace ? drive.TotalSpace - drive.FreeSpace : 0;
            usedPercent = 100d * used / drive.TotalSpace;
        }

        return new DriveRow
        {
            Name = string.IsNullOrEmpty(drive.Name) ? drive.Path : drive.Name,
            Path = drive.Path,
            Icon = DrivePresentation.Icon(drive),
            Badge = DrivePresentation.Badge(drive),
            Description = DrivePresentation.Description(drive),
            UsageText = showUsage
                ? $"{EntryPresentation.FormatFileSize(drive.FreeSpace)} free"
                : "",
            UsedPercent = usedPercent,
            ShowUsage = showUsage,
            IsActive = PathRules.PathContains(drive.Path, currentPath)
                || PathRules.PathsEqual(drive.Path, currentPath),
            Source = drive,
        };
    }
}

public sealed class QuickAccessRow
{
    private static readonly Lazy<(string Profile, string Desktop, string Documents, string Downloads, string Pictures)> CachedUserFolders =
        new(LoadUserFolders);

    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string Icon { get; set; } = "";
    public string Command { get; set; } = "";

    public static string ResolvePath(string command, string homePath)
    {
        var folders = CachedUserFolders.Value;
        return command switch
        {
            "navigateHome" => string.IsNullOrWhiteSpace(homePath) ? folders.Profile : homePath,
            "navigateDesktop" => folders.Desktop,
            "navigateDocuments" => folders.Documents,
            "navigateDownloads" => folders.Downloads,
            "navigatePictures" => folders.Pictures,
            "navigateRecycleBin" => PathRules.RecycleBinPath,
            _ => homePath,
        };
    }

    private static (string Profile, string Desktop, string Documents, string Downloads, string Pictures) LoadUserFolders()
    {
        try
        {
            var paths = Windows.Storage.UserDataPaths.GetDefault();
            return (paths.Profile, paths.Desktop, paths.Documents, paths.Downloads, paths.Pictures);
        }
        catch
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return (
                profile,
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                System.IO.Path.Combine(profile, "Downloads"),
                Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
        }
    }
}
