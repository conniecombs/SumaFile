using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class CloudAvailabilityTests
{
    private static FileEntry File(string name, string attributes, ulong size = 10) =>
        new() { Name = name, Path = @"C:\OneDrive\" + name, Attributes = attributes, Size = size };

    [Theory]
    [InlineData("ALUM", "Online only")]
    [InlineData("AO", "Online only")]
    [InlineData("ALP", "Always kept")]
    [InlineData("AL", "Local")]
    [InlineData("A", "Local")]
    [InlineData("", "Local")]
    public void AFilesAvailabilityComesFromItsCloudLetters(string attributes, string expected)
    {
        Assert.Equal(expected, CloudAvailability.ColumnText(File("a.docx", attributes)));
        Assert.Equal(expected, EntryPresentation.ColumnText(File("a.docx", attributes), CloudAvailability.ColumnId));
    }

    [Fact]
    public void AFolderSaysSomethingOnlyWhenTheCloudFolderMarkedIt()
    {
        Assert.Equal("", CloudAvailability.ColumnText(new FileEntry { Name = "Docs", IsDir = true, Attributes = "" }));
        Assert.Equal("Always kept", CloudAvailability.ColumnText(new FileEntry { Name = "Docs", IsDir = true, Attributes = "P" }));
        Assert.Equal("Online only", CloudAvailability.ColumnText(new FileEntry { Name = "Docs", IsDir = true, Attributes = "UM" }));
    }

    [Fact]
    public void TheColumnIsOfferedAndSortsOnlineOnlyFirst()
    {
        var column = new ColumnLayout().Find(CloudAvailability.ColumnId);
        Assert.NotNull(column);
        Assert.Equal("Availability", column!.Label);
        Assert.DoesNotContain(CloudAvailability.ColumnId, ColumnLayout.DefaultVisible);
        // The pane sorts it: the service does not know the column.
        Assert.False(PaneListing.IsServiceSortColumn(CloudAvailability.ColumnId, folderSizesShown: false));

        Assert.True(CloudAvailability.SortRank(File("a", "UM")) < CloudAvailability.SortRank(File("b", "A")));
        Assert.True(CloudAvailability.SortRank(File("b", "A")) < CloudAvailability.SortRank(File("c", "P")));
    }

    [Fact]
    public void ChecksumWarnsOnlyForAFileThatWouldBeDownloaded()
    {
        Assert.Null(CloudAvailability.ChecksumWarning("A", 5_000_000));
        Assert.Null(CloudAvailability.ChecksumWarning("AP", 5_000_000));
        Assert.Null(CloudAvailability.ChecksumWarning(null, 5_000_000));
        var warning = CloudAvailability.ChecksumWarning("ALUM", 5_000_000);
        Assert.NotNull(warning);
        Assert.Contains("online only", warning);
        Assert.Contains(EntryPresentation.FormatFileSize(5_000_000), warning);
    }

    [Fact]
    public void APreviewTheServiceLeftUnreadIsToldFromOneItRead()
    {
        Assert.True(PreviewCapabilities.IsOnlineOnly(new FilePreview { FileType = "image", Encoding = "online-only" }));
        Assert.False(PreviewCapabilities.IsOnlineOnly(new FilePreview { FileType = "image", Encoding = "base64" }));
        Assert.False(PreviewCapabilities.IsOnlineOnly(new FilePreview { FileType = "image" }));
        Assert.Equal(CloudAvailability.OnlineOnlyMarker, EntryFact.OnlineOnly);
    }

    [Fact]
    public void TheSettingIsOffUntilTurnedOn()
    {
        Assert.False(UiSettings.CreateDefault().ReadOnlineOnlyFiles);
        Assert.False(new UiSettings().ReadOnlineOnlyFiles);
    }
}
