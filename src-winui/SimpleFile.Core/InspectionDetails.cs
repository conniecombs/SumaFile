using SimpleFile.Ipc;

namespace SimpleFile.Core;

public readonly record struct InspectionDetailRow(string Label, string Value);

public readonly record struct InspectionDetailSection(string Title, IReadOnlyList<InspectionDetailRow> Rows);

/// <summary>One line of the folder comparison: a folder (or the total) with its counts through every subfolder.</summary>
public readonly record struct FolderComparisonRow(string Name, string Path, string Files, string Folders, string Size);

/// <summary>The measured folders in the order given, and their sum.</summary>
public sealed record FolderComparisonTable(IReadOnlyList<FolderComparisonRow> Rows, FolderComparisonRow Total);

public interface IInspectionEntryPresentation
{
    string Name { get; }
    string Path { get; }
    bool IsDir { get; }
    string SizeText { get; }
    string ModifiedText { get; }
    string TypeText { get; }
    string SymlinkText { get; }
}

public static class InspectionDetails
{
    private static readonly MetadataGroupDefinition[] ImageGroups =
    [
        new("Image", ["Dimensions"]),
    ];

    private static readonly MetadataGroupDefinition[] AudioGroups =
    [
        new("Track", ["Title", "Artist", "Album", "Album artist", "Genre", "Date", "Track", "Disc"]),
        new("Audio", ["Duration", "Bitrate", "Sample rate", "Channels"]),
    ];

    private static readonly MetadataGroupDefinition[] VideoGroups =
    [
        new("Video", ["Dimensions", "Duration", "Format", "Brand"]),
    ];

    private static readonly MetadataGroupDefinition[] PdfGroups =
    [
        new("PDF", ["Pages", "Title", "Author", "Subject", "Creator", "Producer", "Created", "Modified"]),
    ];

    private static readonly MetadataGroupDefinition[] OfficeGroups =
    [
        new("Document", ["Format", "Title", "Creator", "Last modified by", "Subject", "Keywords", "Created", "Modified", "Revision"]),
        new("Counts", ["Pages", "Words", "Characters", "Slides", "Notes", "Sheets"]),
        new("Publisher", ["Company"]),
    ];

    private static readonly MetadataGroupDefinition[] DataGroups =
    [
        new("Data", ["Format"]),
        new("Shape", ["Structure", "Rows", "Columns", "Records", "Items", "Top-level keys", "Keys", "Root", "Headers"]),
        new("Document", ["Title", "Headings", "Words", "Links", "Lines"]),
        new("Validation", ["Parse", "Valid sample records"]),
    ];

    private static readonly MetadataGroupDefinition[] ArchiveGroups =
    [
        new("Archive", ["Format", "Entries"]),
        new("Contents", ["Files", "Folders", "Sample entries"]),
        new("Storage", ["Stored size", "Uncompressed size", "Compressed size"]),
    ];

    private static readonly MetadataGroupDefinition[] FontGroups =
    [
        new("Font", ["Format", "Family", "Subfamily", "Full name", "PostScript name", "Version"]),
    ];

    private static readonly MetadataGroupDefinition[] EbookGroups =
    [
        new("Ebook", ["Format", "Title", "Creator", "Language", "Identifier", "Documents"]),
    ];

    private static readonly MetadataGroupDefinition[] MessageGroups =
    [
        new("Message", ["Format", "Subject", "From", "To", "Date", "Content type"]),
    ];

    private static readonly MetadataGroupDefinition[] CalendarGroups =
    [
        new("Calendar", ["Format", "Summary", "Starts", "Ends", "Location", "Events"]),
    ];

    private static readonly MetadataGroupDefinition[] ContactGroups =
    [
        new("Contact", ["Format", "Name", "Organization", "Title", "Email", "Phone"]),
    ];

    private static readonly MetadataGroupDefinition[] CertificateGroups =
    [
        new("Certificate", ["Format", "PEM block"]),
    ];

    public static IReadOnlyList<InspectionDetailRow> PreviewSelectionRows(IInspectionEntryPresentation row)
    {
        var rows = new List<InspectionDetailRow>();
        Add(rows, "Type", row.TypeText);
        Add(rows, "Size", row.SizeText);
        Add(rows, "Modified", row.ModifiedText);
        return rows;
    }

    public static IReadOnlyList<InspectionDetailRow> PropertiesRows(IInspectionEntryPresentation row, string currentPath)
    {
        var rows = new List<InspectionDetailRow>();
        Add(rows, "Name", row.Name);
        Add(rows, "Type", row.TypeText);
        Add(rows, "Location", PathRules.GetParentPath(row.Path) ?? row.Path);
        Add(rows, "Path", row.Path);
        if (!string.IsNullOrWhiteSpace(row.SymlinkText))
        {
            Add(
                rows,
                PathRules.IsRecycleBinPath(currentPath) ? "Original location" : "Link target",
                row.SymlinkText);
        }

        Add(rows, "Size", row.SizeText);
        Add(rows, "Modified", row.ModifiedText);
        return rows;
    }

    /// <summary>
    /// The Properties dialog's content as titled groups: General, then Attributes once the entry's
    /// details are known, then the file's metadata groups. The name is the dialog's heading.
    /// </summary>
    public static IReadOnlyList<InspectionDetailSection> PropertiesSections(
        IInspectionEntryPresentation row, string currentPath, FileEntry? info, FileMetadata? metadata, LinkInfo? link = null)
    {
        var sections = new List<InspectionDetailSection>();
        AddSection(sections, "General", PropertiesRows(row, currentPath).Where(detail => detail.Label != "Name").ToList());
        if (link is not null)
        {
            if (link.Kind is not null)
            {
                AddSection(sections, "Link", LinkRows(link));
            }
            else if (!row.IsDir)
            {
                AddSection(sections, "Names", NameRows(link));
            }
        }

        if (info is not null)
        {
            var flags = new List<string>();
            if (info.IsHidden) flags.Add("Hidden");
            if (info.IsSystem) flags.Add("System");
            if (info.IsSymlink) flags.Add("Link");
            var attributes = new List<InspectionDetailRow>();
            Add(attributes, "Attributes", flags.Count == 0 ? "Normal" : string.Join(", ", flags));
            Add(attributes, "Permissions", info.Permissions);
            AddSection(sections, "Attributes", attributes);
        }

        if (metadata is not null)
        {
            sections.AddRange(MetadataSections(metadata, includeSummary: !IsSummaryRedundantWithFields(metadata)));
        }

        return sections;
    }

    /// <summary>A link's kind, its target as written and as a full path, and whether the target is missing.</summary>
    private static List<InspectionDetailRow> LinkRows(LinkInfo link)
    {
        var rows = new List<InspectionDetailRow>();
        Add(rows, "Kind", LinkPresentation.KindLabel(link.Kind));
        Add(rows, "Target as written", link.Target);
        Add(rows, "Target", link.ResolvedTarget);
        if (link.State == "broken")
        {
            Add(rows, "Target is missing", "Yes");
        }

        return rows;
    }

    /// <summary>How many names a file has and, when more than one, the others; or that the drive does not say.</summary>
    private static List<InspectionDetailRow> NameRows(LinkInfo link)
    {
        var rows = new List<InspectionDetailRow>();
        if (link.NameCount is not { } count)
        {
            Add(rows, "Names", "Not known on this drive");
            return rows;
        }

        Add(rows, "Names", count.ToString(System.Globalization.CultureInfo.CurrentCulture));
        if (count > 1 && link.OtherNames is { Count: > 0 } others)
        {
            Add(rows, "Other names", string.Join("\n", others));
        }

        return rows;
    }

    /// <summary>A folder's totals, counted through every subfolder, then what sits directly inside it.</summary>
    public static IReadOnlyList<InspectionDetailRow> FolderMetricRows(FolderMetrics metrics)
    {
        return
        [
            new("Files", CountWithNoun(metrics.TotalFiles, "file", "files")),
            new("Folders", CountWithNoun(metrics.TotalFolders, "folder", "folders")),
            new("Total items", CountWithNoun(metrics.TotalFiles + metrics.TotalFolders, "item", "items")),
            new("Total size", EntryPresentation.FormatFileSize(metrics.Size)),
            new("Directly inside", CountWithNoun(metrics.ItemCount, "item", "items")),
        ];
    }

    /// <summary>
    /// The folder comparison: per folder, the files and folders at every depth and their size, then the totals.
    /// </summary>
    public static FolderComparisonTable FolderComparison(IReadOnlyList<KeyValuePair<string, FolderMetrics>> measured)
    {
        ArgumentNullException.ThrowIfNull(measured);
        var rows = new List<FolderComparisonRow>(measured.Count);
        ulong files = 0, folders = 0, size = 0;
        foreach (var (path, metrics) in measured)
        {
            var name = System.IO.Path.GetFileName(path.TrimEnd('\\', '/'));
            rows.Add(new FolderComparisonRow(
                string.IsNullOrEmpty(name) ? path : name,
                path,
                metrics.TotalFiles.ToString("N0"),
                metrics.TotalFolders.ToString("N0"),
                EntryPresentation.FormatFileSize(metrics.Size)));
            files += metrics.TotalFiles;
            folders += metrics.TotalFolders;
            size += metrics.Size;
        }

        return new FolderComparisonTable(
            rows,
            new FolderComparisonRow(
                "Total",
                CountWithNoun(measured.Count, "folder", "folders"),
                files.ToString("N0"),
                folders.ToString("N0"),
                EntryPresentation.FormatFileSize(size)));
    }

    public static IReadOnlyList<InspectionDetailRow> PreviewRows(FilePreview preview, ulong? selectionSize = null)
    {
        var rows = new List<InspectionDetailRow>();
        Add(rows, "Preview type", preview.FileType);
        Add(rows, "MIME", preview.MimeType);
        if (selectionSize is null || selectionSize.Value != preview.Size)
        {
            Add(rows, "Preview size", EntryPresentation.FormatFileSize(preview.Size, isDirectory: false));
        }

        return rows;
    }

    public static bool IsSummaryRedundantWithFields(FileMetadata metadata)
    {
        if (string.IsNullOrWhiteSpace(metadata.Summary))
        {
            return true;
        }

        var normalizedSummary = NormalizeMetadataValue(metadata.Summary);
        foreach (var field in metadata.Fields)
        {
            if (field.Length >= 2 && string.Equals(
                NormalizeMetadataValue(field[1]),
                normalizedSummary,
                StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static string NormalizeMetadataKey(string label, string value) =>
        $"{label.Trim().ToLowerInvariant()}\u001f{NormalizeMetadataValue(value).ToLowerInvariant()}";

    public static string NormalizeMetadataValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "";
        }

        var trimmed = value.Trim();
        return System.Text.RegularExpressions.Regex.Replace(
            trimmed,
            @"(?<=\d)\s*[xX]\s*(?=\d)",
            " \u00d7 ");
    }

    public static string MetadataHeading(FileMetadata metadata)
    {
        if (!string.IsNullOrWhiteSpace(metadata.Summary))
        {
            return metadata.Summary!;
        }

        return metadata.Kind switch
        {
            "image" => "Image Details",
            "audio" => "Audio Details",
            "video" => "Video Details",
            "pdf" => "PDF Details",
            "office" => "Document Details",
            "data" => "Data Details",
            "archive" => "Archive Details",
            "font" => "Font Details",
            "ebook" => "Ebook Details",
            "email" => "Message Details",
            "calendar" => "Calendar Details",
            "contact" => "Contact Details",
            "certificate" => "Certificate Details",
            _ => "Details",
        };
    }

    public static IReadOnlyList<InspectionDetailSection> MetadataSections(
        FileMetadata metadata,
        bool includeSummary = true,
        bool includeKind = false,
        int maxFields = int.MaxValue)
    {
        var sections = new List<InspectionDetailSection>();
        var overview = new List<InspectionDetailRow>();
        if (includeSummary)
        {
            Add(overview, "Summary", metadata.Summary);
        }

        if (includeKind && !string.Equals(metadata.Kind, "unsupported", StringComparison.OrdinalIgnoreCase))
        {
            Add(overview, "Metadata kind", metadata.Kind);
        }

        AddSection(sections, "Overview", overview);

        var fieldLimit = Math.Max(0, maxFields);
        var fields = RawRows(metadata.Fields.Take(fieldLimit)).ToList();
        var consumedLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in GroupsFor(metadata.Kind))
        {
            var grouped = fields
                .Where(row => group.Contains(row.Label))
                .ToList();
            if (grouped.Count == 0)
            {
                continue;
            }

            AddSection(sections, group.Title, grouped);
            foreach (var row in grouped)
            {
                consumedLabels.Add(row.Label);
            }
        }

        var remaining = fields
            .Where(row => !consumedLabels.Contains(row.Label))
            .ToList();
        AddSection(sections, OtherMetadataTitle(metadata.Kind), remaining);

        var truncated = metadata.Fields.Count - fields.Count;
        if (truncated > 0)
        {
            AddSection(sections, "More", [new InspectionDetailRow("Fields", MoreFieldsText(truncated))]);
        }

        return sections;
    }

    public static IReadOnlyList<InspectionDetailRow> MetadataRows(
        FileMetadata metadata,
        bool includeSummary = true,
        bool includeKind = false,
        int maxFields = int.MaxValue)
    {
        var rows = new List<InspectionDetailRow>();
        if (includeSummary)
        {
            Add(rows, "Summary", metadata.Summary);
        }

        if (includeKind && !string.Equals(metadata.Kind, "unsupported", StringComparison.OrdinalIgnoreCase))
        {
            Add(rows, "Metadata kind", metadata.Kind);
        }

        rows.AddRange(RawRows(metadata.Fields.Take(maxFields)));
        return rows;
    }

    public static IReadOnlyList<InspectionDetailRow> RawRows(IEnumerable<string[]> rows)
    {
        var normalized = new List<InspectionDetailRow>();
        foreach (var row in rows)
        {
            if (row.Length >= 2)
            {
                Add(normalized, row[0], row[1]);
            }
        }

        return normalized;
    }

    public static string MoreFieldsText(int remaining) =>
        remaining <= 0 ? "" : $"+ {remaining} more fields...";

    public static string ChecksumsText(Checksums checksums) =>
        $"MD5    {checksums.Md5}{Environment.NewLine}" +
        $"SHA-1  {checksums.Sha1}{Environment.NewLine}" +
        $"SHA-256 {checksums.Sha256}";

    private static IReadOnlyList<MetadataGroupDefinition> GroupsFor(string? kind)
    {
        return kind?.ToLowerInvariant() switch
        {
            "image" => ImageGroups,
            "audio" => AudioGroups,
            "video" => VideoGroups,
            "pdf" => PdfGroups,
            "office" => OfficeGroups,
            "data" => DataGroups,
            "archive" => ArchiveGroups,
            "font" => FontGroups,
            "ebook" => EbookGroups,
            "email" => MessageGroups,
            "calendar" => CalendarGroups,
            "contact" => ContactGroups,
            "certificate" => CertificateGroups,
            _ => [],
        };
    }

    private static string OtherMetadataTitle(string? kind)
    {
        return kind?.ToLowerInvariant() switch
        {
            "image" => "EXIF",
            "audio" or "video" => "Media Details",
            "pdf" => "Document Details",
            "office" => "Package Details",
            "data" => "Data Details",
            "archive" => "Package Details",
            "font" => "Font Details",
            "ebook" => "Publication Details",
            "email" => "Headers",
            "calendar" => "Event Details",
            "contact" => "Contact Details",
            "certificate" => "Key Details",
            _ => "Metadata",
        };
    }

    private static void AddSection(
        ICollection<InspectionDetailSection> sections,
        string title,
        IReadOnlyList<InspectionDetailRow> rows)
    {
        if (rows.Count == 0)
        {
            return;
        }

        sections.Add(new InspectionDetailSection(title, rows));
    }

    private static string CountWithNoun(ulong count, string singular, string plural) =>
        $"{count:N0} {(count == 1 ? singular : plural)}";

    private static string CountWithNoun(int count, string singular, string plural) =>
        CountWithNoun((ulong)Math.Max(0, count), singular, plural);

    private static void Add(ICollection<InspectionDetailRow> rows, string label, string? value)
    {
        if (string.IsNullOrWhiteSpace(label) || string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        rows.Add(new InspectionDetailRow(label, value));
    }

    private readonly record struct MetadataGroupDefinition(string Title, string[] Labels)
    {
        public bool Contains(string label) =>
            Labels.Contains(label, StringComparer.OrdinalIgnoreCase);
    }
}
