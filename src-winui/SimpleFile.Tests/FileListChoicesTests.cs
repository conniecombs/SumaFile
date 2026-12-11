using System.Globalization;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// The choices under Settings for how a file list behaves and reads: one click or two to open, numbers in names by
/// their value, and how sizes and dates are written.
/// </summary>
public class FileListChoicesTests
{
    private static FileEntry File(string name) => new() { Name = name, IsDir = false, Path = @"C:\" + name };

    private static string[] Sorted(bool natural, params string[] names) =>
        [.. EntryPresentation.SortEntries(names.Select(File), naturalSort: natural).Select(entry => entry.Name)];

    [Fact]
    public void NumbersInNamesAreOrderedByTheirValue()
    {
        Assert.Equal(
            ["file1.txt", "file2.txt", "file10.txt", "file100.txt"],
            Sorted(true, "file100.txt", "file10.txt", "file2.txt", "file1.txt"));
        Assert.Equal(["2 b", "10 a", "a2", "A10"], Sorted(true, "A10", "10 a", "a2", "2 b"));
    }

    [Fact]
    public void WithoutIt_NamesAreOrderedCharacterByCharacterAsBefore()
    {
        Assert.Equal(["file10.txt", "file2.txt"], Sorted(false, "file2.txt", "file10.txt"));
    }

    [Fact]
    public void ByValueIsWhatASortGivesWhenNothingIsSaid()
    {
        Assert.Equal(
            ["a2", "a10"],
            EntryPresentation.SortEntries([File("a10"), File("a2")]).Select(entry => entry.Name));
        Assert.True(UiSettings.CreateDefault().NaturalSort);
    }

    [Fact]
    public void TheOtherTextColumnsFollowTheSameChoice()
    {
        FileEntry[] entries =
        [
            new() { Name = "b", Path = @"C:\b", Extension = "r10" },
            new() { Name = "a", Path = @"C:\a", Extension = "r2" },
        ];

        Assert.Equal(["a", "b"], EntryPresentation.SortEntries(entries, "extension", naturalSort: true).Select(entry => entry.Name));
        Assert.Equal(["b", "a"], EntryPresentation.SortEntries(entries, "extension", naturalSort: false).Select(entry => entry.Name));
    }

    [Fact]
    public async Task APaneAsksTheFileServiceForTheSameOrderItUsesItself()
    {
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(new ConfigurableIpc()));
        await workspace.InitializeAsync();

        var asked = ListingViewController.BuildRequest(workspace, PaneId.Primary, @"C:\");
        Assert.True(asked.NumericNames);

        workspace.Settings.NaturalSort = false;
        var plain = ListingViewController.BuildRequest(workspace, PaneId.Primary, @"C:\");
        Assert.False(plain.NumericNames);
        Assert.False(asked.SameViewAs(plain));
        Assert.True(asked.ForTheViewShown().NumericNames);
    }

    [Fact]
    public void APaneOrdersItsOwnRowsAgainWhenTheChoiceChanges()
    {
        var pane = new ExplorerPane(PaneId.Primary);
        pane.Entries = [File("a10"), File("a2")];

        var natural = pane.VisibleEntries("name", true, showHidden: true, "", keepFoldersOnTop: true, naturalSort: true);
        Assert.Equal(["a2", "a10"], natural.Select(entry => entry.Name));

        var plain = pane.VisibleEntries("name", true, showHidden: true, "", keepFoldersOnTop: true, naturalSort: false);
        Assert.Equal(["a10", "a2"], plain.Select(entry => entry.Name));
    }

    [Theory]
    [InlineData("binary", 0UL, "0 B")]
    [InlineData("binary", 1023UL, "1023 B")]
    [InlineData("binary", 1024UL, "1.0 KB")]
    [InlineData("binary", 1_048_576UL, "1.0 MB")]
    [InlineData("decimal", 999UL, "999 B")]
    [InlineData("decimal", 1000UL, "1.0 kB")]
    [InlineData("decimal", 1_048_576UL, "1.0 MB")]
    [InlineData("decimal", 1_500_000_000UL, "1.5 GB")]
    [InlineData("bytes", 0UL, "0 B")]
    [InlineData("bytes", 1_048_576UL, "1,048,576 B")]
    [InlineData("nonsense", 1024UL, "1.0 KB")]
    public void ASizeIsWrittenInTheChosenWay(string format, ulong bytes, string expected)
    {
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            Assert.Equal(expected, EntryPresentation.FormatFileSize(bytes, format));
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public void TheShortWayOfWritingASizeFollowsTheChoiceToo()
    {
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            Assert.Equal("1 KB", EntryPresentation.FormatCompactFileSize(1024UL, "binary"));
            Assert.Equal("1.02 kB", EntryPresentation.FormatCompactFileSize(1024UL, "decimal"));
            Assert.Equal("1,024 B", EntryPresentation.FormatCompactFileSize(1024UL, "bytes"));
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public void ADateIsWrittenYearFirstWhenThatIsChosen()
    {
        Assert.Equal("2026-12-09 14:30", EntryPresentation.FormatModified("2026-12-09 14:30", "iso"));
        Assert.Equal("", EntryPresentation.FormatModified("", "iso"));
        Assert.Equal("not a date", EntryPresentation.FormatModified("not a date", "iso"));
        // A date in another form is still written year first, in local time.
        var other = EntryPresentation.FormatModified("2026-12-09T14:30:00", "iso");
        Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}$", other);
        // An impossible date in the service's own form is not passed on as if it were one.
        Assert.Equal("2026-13-40 99:99", EntryPresentation.FormatModified("2026-13-40 99:99", "iso"));
    }

    [Fact]
    public void ADateIsWrittenAsWindowsIsSetOtherwise()
    {
        var expected = new DateTime(2026, 12, 9, 14, 30, 0, DateTimeKind.Local).ToString("g", CultureInfo.CurrentCulture);

        Assert.Equal(expected, EntryPresentation.FormatModified("2026-12-09 14:30", "system"));
        Assert.Equal(expected, EntryPresentation.FormatModified("2026-12-09 14:30", "nonsense"));
    }

    [Fact]
    public void AFolderIsListedAgainOnlyWhenWhatItShowsWouldChange()
    {
        var settings = UiSettings.CreateDefault();
        var before = settings.FileListKey;

        settings.Theme = "dark";
        settings.SingleClickOpen = true;
        settings.SizeFormat = " Binary ";
        Assert.Equal(before, settings.FileListKey);

        settings.NaturalSort = false;
        Assert.NotEqual(before, settings.FileListKey);
        settings.NaturalSort = true;
        settings.SizeFormat = "decimal";
        Assert.NotEqual(before, settings.FileListKey);
        settings.SizeFormat = "binary";
        settings.DateFormat = "iso";
        Assert.NotEqual(before, settings.FileListKey);
    }

    [Theory]
    // single click, ctrl, shift, alt, on a text box, rows selected => opens
    [InlineData(true, false, false, false, false, 1, true)]
    [InlineData(false, false, false, false, false, 1, false)]
    [InlineData(true, true, false, false, false, 1, false)]
    [InlineData(true, false, true, false, false, 1, false)]
    [InlineData(true, false, false, true, false, 1, false)]
    [InlineData(true, false, false, false, true, 1, false)]
    [InlineData(true, false, false, false, false, 0, false)]
    [InlineData(true, false, false, false, false, 2, false)]
    public void OneClickOpensOnlyAPlainClickOnOneRow(
        bool singleClickOpen, bool control, bool shift, bool alt, bool onTextBox, int selected, bool opens)
    {
        Assert.Equal(opens, ItemActivation.OpensOnTap(singleClickOpen, control, shift, alt, onTextBox, selected));
    }
}

/// <summary>
/// The way sizes and dates are written is one choice for the whole app, so the tests that change it run alone.
/// </summary>
[CollectionDefinition("Presentation formats", DisableParallelization = true)]
public sealed class PresentationFormatsCollection;

[Collection("Presentation formats")]
public class PresentationFormatsTests
{
    [Fact]
    public void TheChosenFormatsAreWhatEveryListUsesUntilTheyAreChosenAgain()
    {
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            EntryPresentation.Configure("decimal", "iso");

            Assert.Equal("1.0 kB", EntryPresentation.FormatFileSize(1000));
            Assert.Equal("1 kB", EntryPresentation.FormatCompactFileSize(1000UL));
            Assert.Equal("2026-12-09 14:30", EntryPresentation.FormatModified("2026-12-09 14:30"));
            Assert.Equal("1.0 kB", EntryPresentation.ColumnText(new FileEntry { Name = "a", Path = @"C:\a", Size = 1000 }, "size"));

            EntryPresentation.Configure("nonsense", null);
            Assert.Equal("1.0 KB", EntryPresentation.FormatFileSize(1024));
        }
        finally
        {
            EntryPresentation.Configure("binary", "system");
            CultureInfo.CurrentCulture = culture;
        }
    }
}
