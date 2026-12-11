using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public class InspectionDetailsTests
{
    [Fact]
    public void MetadataSections_GroupsAudioForPreviewPane()
    {
        var metadata = new FileMetadata
        {
            Kind = "audio",
            Summary = "Connie - Glass Notes (3:05)",
            Fields =
            [
                ["Title", "Glass Notes"],
                ["Artist", "Connie"],
                ["Album", "Night Desk"],
                ["Duration", "3:05"],
                ["Bitrate", "320 kbps"],
                ["Sample rate", "44100 Hz"],
                ["Channels", "2"],
                ["Encoder", "FLAC"],
            ],
        };

        var sections = InspectionDetails.MetadataSections(metadata, includeKind: true);

        Assert.Equal(["Overview", "Track", "Audio", "Media Details"], sections.Select(section => section.Title));
        Assert.Contains(sections[0].Rows, row => row.Label == "Summary" && row.Value == "Connie - Glass Notes (3:05)");
        Assert.Contains(sections[0].Rows, row => row.Label == "Metadata kind" && row.Value == "audio");
        Assert.Equal(["Title", "Artist", "Album"], sections[1].Rows.Select(row => row.Label));
        Assert.Equal(["Duration", "Bitrate", "Sample rate", "Channels"], sections[2].Rows.Select(row => row.Label));
        Assert.Equal("Encoder", Assert.Single(sections[3].Rows).Label);
    }

    [Fact]
    public void MetadataSections_GroupsLabelsCaseInsensitivelyAndKeepsOriginalLabels()
    {
        var metadata = new FileMetadata
        {
            Kind = "AuDio",
            Fields =
            [
                ["title", "Glass Notes"],
                ["DURATION", "0:42"],
                ["Encoder", "AAC"],
            ],
        };

        var sections = InspectionDetails.MetadataSections(metadata, includeSummary: false);

        Assert.Equal(["Track", "Audio", "Media Details"], sections.Select(section => section.Title));
        Assert.Equal("title", Assert.Single(sections[0].Rows).Label);
        Assert.Equal("DURATION", Assert.Single(sections[1].Rows).Label);
        Assert.Equal("Encoder", Assert.Single(sections[2].Rows).Label);
    }

    [Fact]
    public void MetadataSections_UnsupportedKindHidesKindButKeepsSummaryAndFields()
    {
        var metadata = new FileMetadata
        {
            Kind = "unsupported",
            Summary = "Metadata unavailable",
            Fields =
            [
                ["Reason", "Format not supported"],
            ],
        };

        var sections = InspectionDetails.MetadataSections(metadata, includeKind: true);

        Assert.Equal(["Overview", "Metadata"], sections.Select(section => section.Title));
        Assert.Contains(sections[0].Rows, row => row.Label == "Summary" && row.Value == "Metadata unavailable");
        Assert.DoesNotContain(sections[0].Rows, row => row.Label == "Metadata kind");
        Assert.Equal("Reason", Assert.Single(sections[1].Rows).Label);
    }

    [Fact]
    public void MetadataSections_GroupsDocumentCountsAndTruncation()
    {
        var metadata = new FileMetadata
        {
            Kind = "office",
            Summary = "Budget",
            Fields =
            [
                ["Format", "DOCX"],
                ["Title", "Budget"],
                ["Creator", "Connie"],
                ["Pages", "3"],
                ["Words", "1200"],
                ["Company", "SimpleFile"],
                ["Template", "Normal"],
            ],
        };

        var sections = InspectionDetails.MetadataSections(metadata, includeSummary: false, maxFields: 6);

        Assert.Equal(["Document", "Counts", "Publisher", "More"], sections.Select(section => section.Title));
        Assert.Equal(["Format", "Title", "Creator"], sections[0].Rows.Select(row => row.Label));
        Assert.Equal(["Pages", "Words"], sections[1].Rows.Select(row => row.Label));
        Assert.Equal("Company", Assert.Single(sections[2].Rows).Label);
        Assert.Equal("+ 1 more fields...", Assert.Single(sections[3].Rows).Value);
    }

    [Fact]
    public void MetadataSections_GroupsDataAndArchiveDetails()
    {
        var data = new FileMetadata
        {
            Kind = "data",
            Summary = "Object with 2 top-level keys",
            Fields =
            [
                ["Format", "JSON"],
                ["Structure", "Object"],
                ["Top-level keys", "2"],
                ["Keys", "name, items"],
                ["Parse", "Valid JSON"],
            ],
        };
        var archive = new FileMetadata
        {
            Kind = "archive",
            Summary = "3 entries",
            Fields =
            [
                ["Format", "ZIP"],
                ["Entries", "3"],
                ["Files", "2"],
                ["Folders", "1"],
                ["Sample entries", "docs/, docs/readme.md"],
                ["Compressed size", "128 B"],
            ],
        };

        var dataSections = InspectionDetails.MetadataSections(data, includeSummary: false);
        var archiveSections = InspectionDetails.MetadataSections(archive, includeSummary: false);

        Assert.Equal(["Data", "Shape", "Validation"], dataSections.Select(section => section.Title));
        Assert.Equal("Format", Assert.Single(dataSections[0].Rows).Label);
        Assert.Equal(["Structure", "Top-level keys", "Keys"], dataSections[1].Rows.Select(row => row.Label));
        Assert.Equal("Parse", Assert.Single(dataSections[2].Rows).Label);
        Assert.Equal(["Archive", "Contents", "Storage"], archiveSections.Select(section => section.Title));
        Assert.Equal(["Format", "Entries"], archiveSections[0].Rows.Select(row => row.Label));
        Assert.Equal(["Files", "Folders", "Sample entries"], archiveSections[1].Rows.Select(row => row.Label));
        Assert.Equal("Compressed size", Assert.Single(archiveSections[2].Rows).Label);
    }

    [Fact]
    public void RawRows_IgnoresMalformedOrBlankRows()
    {
        var rows = InspectionDetails.RawRows(
            [
                ["Title", "Budget"],
                ["", "Missing label"],
                ["Whitespace value", "   "],
                ["Only label"],
            ]);

        var row = Assert.Single(rows);
        Assert.Equal("Title", row.Label);
        Assert.Equal("Budget", row.Value);
    }

    [Fact]
    public void PropertiesRows_LabelsRecycleBinSymlinkAsOriginalLocation()
    {
        var row = new InspectionRow
        {
            Name = "$R123.txt",
            Path = @"C:\$Recycle.Bin\S-1-5-21-1\$R123.txt",
            TypeText = "TXT File",
            SizeText = "4 B",
            ModifiedText = "9/7/2026 5:00 PM",
            SymlinkText = @"C:\Users\Connie\Desktop\notes.txt",
        };

        var recycleRows = InspectionDetails.PropertiesRows(row, PathRules.RecycleBinPath);
        var normalRows = InspectionDetails.PropertiesRows(row, @"C:\Users\Connie\Desktop");

        Assert.Contains(recycleRows, detail => detail.Label == "Original location");
        Assert.DoesNotContain(recycleRows, detail => detail.Label == "Link target");
        Assert.Contains(normalRows, detail => detail.Label == "Link target");
    }

    [Fact]
    public void PropertiesSections_GroupsGeneralAttributesAndMetadataUnderHeadings()
    {
        var row = new InspectionRow
        {
            Name = "song.mp3",
            Path = @"C:\Music\song.mp3",
            TypeText = "MP3 File",
            SizeText = "4 MB",
            ModifiedText = "9/7/2026 5:00 PM",
        };
        var info = new FileEntry { IsHidden = true, IsSymlink = true, Permissions = "rw-r--r--" };
        var metadata = new FileMetadata
        {
            Kind = "audio",
            Summary = "Audio track",
            Fields = [["Artist", "Ada"], ["Bitrate", "320 kbps"]],
        };

        var sections = InspectionDetails.PropertiesSections(row, @"C:\Music", info, metadata);

        Assert.Equal(["General", "Attributes", "Overview", "Track", "Audio"], sections.Select(section => section.Title));
        // The dialog heading carries the name, so General does not repeat it.
        Assert.Equal(["Type", "Location", "Path", "Size", "Modified"], sections[0].Rows.Select(detail => detail.Label));
        Assert.Equal(
            [new InspectionDetailRow("Attributes", "Hidden, Link"), new InspectionDetailRow("Permissions", "rw-r--r--")],
            sections[1].Rows);
    }

    [Fact]
    public void PropertiesSections_WithoutEntryInfoOrMetadataShowsOnlyGeneral()
    {
        var row = new InspectionRow { Name = "Docs", Path = @"C:\Docs", TypeText = "Folder", IsDir = true };

        var general = Assert.Single(InspectionDetails.PropertiesSections(row, @"C:\", info: null, metadata: null));
        var plain = InspectionDetails.PropertiesSections(row, @"C:\", new FileEntry(), metadata: null);

        Assert.Equal("General", general.Title);
        Assert.Equal(new InspectionDetailRow("Attributes", "Normal"), Assert.Single(plain[1].Rows));
    }

    [Fact]
    public void FolderMetricRows_CountsFilesAndFoldersThroughEverySubfolder()
    {
        var rows = InspectionDetails.FolderMetricRows(new FolderMetrics { Size = 2048, ItemCount = 3, TotalFiles = 1200, TotalFolders = 1 });

        Assert.Equal(
            [
                new InspectionDetailRow("Files", "1,200 files"),
                new InspectionDetailRow("Folders", "1 folder"),
                new InspectionDetailRow("Total items", "1,201 items"),
                new InspectionDetailRow("Total size", EntryPresentation.FormatFileSize(2048)),
                new InspectionDetailRow("Directly inside", "3 items"),
            ],
            rows);
    }

    // Properties starts counting a folder's contents as soon as it opens; the one button stops the count, and
    // starts it again once stopped or failed.
    [Fact]
    public void FolderCountPresentation_WhileCounting_OffersToStop()
    {
        var (status, button) = FolderCountPresentation.For(FolderCountState.Counting);

        Assert.Equal("Counting every file and folder inside, including subfolders\u2026", status);
        Assert.Equal("Stop", button);
    }

    [Fact]
    public void FolderCountPresentation_OnceStopped_OffersToCountAgain()
    {
        var (status, button) = FolderCountPresentation.For(FolderCountState.Stopped);

        Assert.Equal("Stopped before the count finished.", status);
        Assert.Equal("Count", button);
    }

    [Fact]
    public void FolderCountPresentation_AfterAFailure_ShowsTheReasonAndOffersToTryAgain()
    {
        var (status, button) = FolderCountPresentation.For(FolderCountState.Failed, "Access to the path is denied.");

        Assert.Equal("Access to the path is denied.", status);
        Assert.Equal("Try again", button);
        Assert.Equal("The count failed.", FolderCountPresentation.For(FolderCountState.Failed).Status);
    }

    [Fact]
    public void FolderComparison_ListsEachFolderWithRecursiveCountsAndATotal()
    {
        var comparison = InspectionDetails.FolderComparison(
        [
            new(@"C:\Work\Photos", new FolderMetrics { Size = 3072, ItemCount = 2, TotalFiles = 1200, TotalFolders = 14 }),
            new(@"C:\Work\Notes\", new FolderMetrics { Size = 1024, ItemCount = 9, TotalFiles = 1, TotalFolders = 0 }),
        ]);

        Assert.Equal(
            [
                new FolderComparisonRow("Photos", @"C:\Work\Photos", "1,200", "14", EntryPresentation.FormatFileSize(3072)),
                new FolderComparisonRow("Notes", @"C:\Work\Notes\", "1", "0", EntryPresentation.FormatFileSize(1024)),
            ],
            comparison.Rows);
        // The totals add the recursive counts, never the top-level item count.
        Assert.Equal(new FolderComparisonRow("Total", "2 folders", "1,201", "14", EntryPresentation.FormatFileSize(4096)), comparison.Total);
    }

    [Fact]
    public void FolderComparison_NamesADriveRootByItsPath()
    {
        var comparison = InspectionDetails.FolderComparison([new(@"D:\", new FolderMetrics())]);

        Assert.Equal(@"D:\", Assert.Single(comparison.Rows).Name);
        Assert.Equal("1 folder", comparison.Total.Path);
    }

    [Fact]
    public void PreviewRows_OmitsRedundantSizeWhenEqualToSelectionSize()
    {
        var preview = new FilePreview
        {
            FileType = "image",
            MimeType = "image/png",
            Size = 4096,
        };

        var deduplicated = InspectionDetails.PreviewRows(preview, selectionSize: 4096);
        Assert.DoesNotContain(deduplicated, row => row.Label == "Preview size");

        var distinct = InspectionDetails.PreviewRows(
            new FilePreview
            {
                FileType = "text",
                MimeType = "text/plain",
                Size = 2_000_000,
            },
            selectionSize: 5_000_000);
        Assert.Contains(distinct, row => row.Label == "Preview size");
    }

    [Fact]
    public void NormalizeMetadataKey_AndSummaryRedundancy_UnifyDimensionSigns()
    {
        Assert.Equal(
            InspectionDetails.NormalizeMetadataKey("Dimensions", "520 x 320"),
            InspectionDetails.NormalizeMetadataKey("Dimensions", "520 \u00d7 320"));

        var redundantImage = new FileMetadata
        {
            Kind = "image",
            Summary = "520 \u00d7 320",
            Fields =
            [
                ["Dimensions", "520 x 320"],
            ],
        };
        Assert.True(InspectionDetails.IsSummaryRedundantWithFields(redundantImage));

        var distinctAudio = new FileMetadata
        {
            Kind = "audio",
            Summary = "Connie - Glass Notes (3:05)",
            Fields =
            [
                ["Title", "Glass Notes"],
            ],
        };
        Assert.False(InspectionDetails.IsSummaryRedundantWithFields(distinctAudio));
    }

    [Fact]
    public void PropertiesSections_ShowsAJunctionsKindTargetAndMissing()
    {
        var row = new InspectionRow { Name = "link", Path = @"C:\Work\link", TypeText = "Folder", IsDir = true, SymlinkText = @"C:\Data" };
        var info = new FileEntry { IsDir = true, IsSymlink = true, LinkKind = "junction", LinkState = "broken" };
        var link = new LinkInfo { Kind = "junction", Target = @"\\?\C:\Data", ResolvedTarget = @"C:\Data", State = "broken" };

        var sections = InspectionDetails.PropertiesSections(row, @"C:\Work", info, metadata: null, link);

        Assert.Equal(["General", "Link", "Attributes"], sections.Select(section => section.Title));
        Assert.Equal(
            [
                new InspectionDetailRow("Kind", "Junction"),
                new InspectionDetailRow("Target as written", @"\\?\C:\Data"),
                new InspectionDetailRow("Target", @"C:\Data"),
                new InspectionDetailRow("Target is missing", "Yes"),
            ],
            sections[1].Rows);
    }

    [Fact]
    public void PropertiesSections_ListsOtherNames()
    {
        var row = new InspectionRow { Name = "a.txt", Path = @"C:\Work\a.txt", TypeText = "TXT File" };
        var link = new LinkInfo { NameCount = 3, OtherNames = [@"C:\Work\b.txt", @"C:\Old\a.txt"] };

        var sections = InspectionDetails.PropertiesSections(row, @"C:\Work", info: null, metadata: null, link);

        var names = Assert.Single(sections, section => section.Title == "Names");
        Assert.Equal(
            [new InspectionDetailRow("Names", "3"), new InspectionDetailRow("Other names", "C:\\Work\\b.txt\nC:\\Old\\a.txt")],
            names.Rows);
    }

    [Fact]
    public void PropertiesSections_SaysNamesAreNotKnownOnThisDrive()
    {
        var row = new InspectionRow { Name = "a.txt", Path = @"\\nas\share\a.txt", TypeText = "TXT File" };

        var sections = InspectionDetails.PropertiesSections(row, @"\\nas\share", info: null, metadata: null, new LinkInfo());

        var names = Assert.Single(sections, section => section.Title == "Names");
        Assert.Equal([new InspectionDetailRow("Names", "Not known on this drive")], names.Rows);
        Assert.DoesNotContain(
            InspectionDetails.PropertiesSections(new InspectionRow { Name = "Docs", Path = @"C:\Docs", IsDir = true }, @"C:\", null, null, new LinkInfo()),
            section => section.Title == "Names");
    }

    private sealed class InspectionRow : IInspectionEntryPresentation
    {
        public string Name { get; init; } = "";
        public string Path { get; init; } = "";
        public bool IsDir { get; init; }
        public string SizeText { get; init; } = "";
        public string ModifiedText { get; init; } = "";
        public string TypeText { get; init; } = "";
        public string SymlinkText { get; init; } = "";
    }
}
