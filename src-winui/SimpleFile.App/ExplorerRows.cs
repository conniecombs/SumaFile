using System.Globalization;
using Microsoft.UI.Xaml;
using SimpleFile.Core;
using SimpleFile.Ipc;
using DriveInfo = SimpleFile.Ipc.DriveInfo;

namespace SimpleFile.App;

public sealed class FileRow : IInspectionEntryPresentation
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public bool IsDir { get; set; }
    public string Icon { get; set; } = "";
    public string SizeText { get; set; } = "";
    public string ItemsText { get; set; } = "";
    public string ModifiedText { get; set; } = "";
    public string CreatedText { get; set; } = "";
    public string AccessedText { get; set; } = "";
    public string AttributesText { get; set; } = "";
    public string TypeText { get; set; } = "";
    public bool IsCut { get; set; }
    public ulong Size { get; set; }
    public string Extension { get; set; } = "";
    public string ExtensionText { get; set; } = "";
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
    public string ParentText { get; set; } = "";
    public string TagColor { get; set; } = "";
    public string TagName { get; set; } = "";
    public PaneId Pane { get; set; } = PaneId.Primary;
    public bool IsHidden { get; set; }
    /// <summary>
    /// The lazy columns' cells by column id: the value, or <see cref="EntryPresentation.PendingMark"/> while the row
    /// can have one that has not been read. Folders' size and items cells are among them.
    /// </summary>
    public IReadOnlyDictionary<string, string> LazyCells { get; set; } = NoLazyCells;
    private static readonly IReadOnlySet<string> NoDecorationPlugins = new HashSet<string>(StringComparer.Ordinal);
    private static readonly IReadOnlyDictionary<string, string> NoLazyCells = new Dictionary<string, string>(StringComparer.Ordinal);
    private static readonly IReadOnlyList<FileListColumn> LazyColumnDefinitions = new ColumnLayout().Columns.Where(column => column.IsLazy).ToList();

    public string AutomationName => IsDir ? $"Folder {Name}" : $"File {Name}";

    public string ColumnText(string columnId)
    {
        if (LazyCells.TryGetValue(columnId, out var lazy))
        {
            return lazy;
        }

        return columnId switch
        {
            "name" => Name,
            "size" => SizeText,
            "items" => ItemsText,
            "date" or "modified" => ModifiedText,
            "created" => CreatedText,
            "accessed" => AccessedText,
            "attributes" => AttributesText,
            "type" => TypeText,
            "extension" => ExtensionText,
            "git" => DecorationText,
            "symlink" => LinkText,
            "path" => PathText,
            "parent" => ParentText,
            _ => "",
        };
    }

    public static FileRow From(FileEntry entry, bool isCut = false, Tag? tag = null, PaneId pane = PaneId.Primary)
    {
        return new FileRow
        {
            Name = entry.Name,
            Path = entry.Path,
            IsDir = entry.IsDir,
            Icon = EntryPresentation.EntryIcon(entry),
            SizeText = EntryPresentation.ColumnText(entry, "size"),
            ItemsText = EntryPresentation.ColumnText(entry, "items"),
            ModifiedText = EntryPresentation.FormatModified(entry.Modified),
            CreatedText = EntryPresentation.ColumnText(entry, "created"),
            AccessedText = EntryPresentation.ColumnText(entry, "accessed"),
            AttributesText = EntryPresentation.ColumnText(entry, "attributes"),
            TypeText = EntryPresentation.FileType(entry),
            IsCut = isCut,
            Size = entry.Size,
            Extension = entry.Extension ?? "",
            ExtensionText = EntryPresentation.ColumnText(entry, "extension"),
            SymlinkText = entry.SymlinkTarget ?? "",
            LinkKind = entry.LinkKind,
            LinkState = entry.LinkState,
            LinkText = LinkPresentation.ColumnText(entry),
            LinkBadge = LinkPresentation.BadgeGlyph(entry),
            PathText = entry.Path,
            ParentText = EntryPresentation.ColumnText(entry, "parent"),
            TagColor = tag?.Color ?? "",
            TagName = tag?.Name ?? "",
            Pane = pane,
            IsHidden = EntryPresentation.IsHiddenFromUser(entry),
            LazyCells = LazyCellsOf(entry),
        };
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

    private static IReadOnlyDictionary<string, string> LazyCellsOf(FileEntry entry)
    {
        Dictionary<string, string>? cells = null;
        foreach (var column in LazyColumnDefinitions)
        {
            var text = EntryPresentation.CellText(entry, column);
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
