using System.Collections.Generic;
using System.Linq;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public class ColumnLayoutTests
{
    [Fact]
    public void HeaderAndBackgroundPickerCoverEachOptionalColumnOnceInTaskOrder()
    {
        var layout = new ColumnLayout();
        var groups = ColumnMenuGroup.For(layout).ToArray();
        Assert.Null(groups[0].Label);
        Assert.Equal(["Size", "Modified", "Type"], groups[0].Columns.Select(column => column.Label));
        Assert.Equal(["File details", "Paths and status", "Ratings and notes", "Media and documents"],
            groups.Skip(1).Select(group => group.Label));
        Assert.Equal(["items", "created", "accessed", "attributes", "availability", "extension"],
            groups[1].Columns.Select(column => column.Id));
        Assert.Equal(["git", "symlink", "path", "parent"], groups[2].Columns.Select(column => column.Id));
        Assert.Equal(["labels", "rating", "note"], groups[3].Columns.Select(column => column.Id));
        Assert.Equal(["dimensions", "duration", "date_taken", "camera", "pages", "names"],
            groups[4].Columns.Select(column => column.Id));
        Assert.Equal(layout.Columns.Where(column => column.Id != "name").OrderBy(column => column.Id),
            groups.SelectMany(group => group.Columns).OrderBy(column => column.Id));
    }

    [Fact]
    public void PickerUsesCurrentDisplayRulesAndKeepsNewColumnsReachable()
    {
        var layout = new ColumnLayout();
        var rule = new DisplayRule("Age", "age");
        layout.SetRules(new DisplayRules([rule, new DisplayRule("Large", "size > 100", DisplayEffect.Blue)]));
        var custom = Assert.Single(ColumnMenuGroup.For(layout), group => group.Label == "Custom columns");
        Assert.Same(layout.Find(rule.ColumnId), Assert.Single(custom.Columns));
        layout.SetRules(DisplayRules.Empty);
        layout.Columns.Add(new FileListColumn("future", "Future", "future", 100, 20, 160));
        Assert.DoesNotContain(ColumnMenuGroup.For(layout), group => group.Label == "Custom columns");
        Assert.Contains(ColumnMenuGroup.For(layout).SelectMany(group => group.Columns), column => column.Id == "future");
    }

    [Fact]
    public void VisibleColumnsFollowDirectChangesAndReplacement()
    {
        var layout = new ColumnLayout();
        var before = layout.VisibleColumns;
        Assert.Same(before, layout.VisibleColumns);
        layout.VisibleIds.RemoveAt(3);
        Assert.Equal(["name", "size", "date"], layout.VisibleColumns.Select(c => c.Id));
        layout.VisibleIds.Reverse();
        layout.VisibleIds.Insert(1, "absent");
        var replacement = new FileListColumn("size", "Bytes", "size", 80, 30, 150);
        layout.Columns[layout.Columns.IndexOf(layout.Find("size")!)] = replacement;
        Assert.Equal(["date", "size", "name"], layout.VisibleColumns.Select(c => c.Id));
        Assert.Same(replacement, layout.VisibleColumns[1]);
        Assert.Equal(["name", "size", "date", "type"], before.Select(c => c.Id));
        layout.VisibleIds.Clear();
        Assert.Empty(layout.VisibleColumns);
    }

    [Fact]
    public void PaneProjectionKeepsTheSavedLayoutSeparateAndRespondsToChanges()
    {
        var layout = new ColumnLayout();
        var cache = new PaneColumnProjection();
        ColumnLayout View(double width = 920, bool dual = false, bool decorations = false, bool search = false)
            => cache.Resolve(layout, width, dual, decorations, search);
        var first = View();
        Assert.NotSame(layout, first);
        Assert.Same(first, View());
        layout.Find("size")!.Width = 123;
        Assert.Equal(123, View().WidthOf("size"));
        Assert.NotEqual(123, first.WidthOf("size"));
        Assert.True(View(search: true).IsVisible("parent"));
        Assert.False(layout.IsVisible("parent"));
        Assert.False(View().IsVisible("parent"));
        layout.VisibleIds.Add("git");
        Assert.False(View(440, dual: true).IsVisible("git"));
        Assert.True(View(440, dual: true, decorations: true).IsVisible("git"));
        layout.SetRules(new DisplayRules([], RowSpacing.Compact));
        Assert.Equal(RowSpacing.Compact, View(440, dual: true, decorations: true).Rules.Spacing);
    }

    [Theory]
    [InlineData(45, "0:45")]
    [InlineData(3723.9, "1:02:03")]
    [InlineData(0, "0:00")]
    public void FormatDuration_WritesWhatTheServiceWrites(double seconds, string expected)
    {
        Assert.Equal(expected, LazyColumns.FormatDuration(TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void SetVisible_TogglesAColumnAndNeverHidesName()
    {
        var columns = new ColumnLayout();
        columns.SetVisible("dimensions", true);
        Assert.Equal(["name", "size", "date", "type", "dimensions"], columns.VisibleIds);
        columns.SetVisible("size", false);
        Assert.Equal(["name", "date", "type", "dimensions"], columns.VisibleIds);
        columns.SetVisible("name", false);
        Assert.Contains("name", columns.VisibleIds);
        columns.SetVisible("dimensions", true);
        Assert.Single(columns.VisibleIds, "dimensions");
    }

    [Fact]
    public void Move_ReordersTheShownColumnsAndKeepsNameFirst()
    {
        var columns = new ColumnLayout();
        var changes = 0;
        columns.Changed += (_, _) => changes++;

        Assert.True(columns.Move("type", 1));
        Assert.Equal(["name", "type", "size", "date"], columns.VisibleIds);
        Assert.True(columns.Move("type", 99));
        Assert.Equal(["name", "size", "date", "type"], columns.VisibleIds);
        Assert.Equal(2, changes);

        // Nothing goes in front of the name column, and the name column does not move.
        Assert.True(columns.Move("date", 0));
        Assert.Equal(["name", "date", "size", "type"], columns.VisibleIds);
        Assert.False(columns.Move("date", 0));
        Assert.False(columns.Move("name", 2));
        // A column that is not shown has no place to move from.
        Assert.False(columns.Move("dimensions", 1));
        Assert.False(columns.Move("no-such-column", 1));
        Assert.Equal(["name", "date", "size", "type"], columns.VisibleIds);
        Assert.Equal(3, changes);
    }

    [Fact]
    public void CanMove_SaysWhichWayAShownColumnCanGo()
    {
        var columns = new ColumnLayout();

        Assert.False(columns.CanMove("size", -1));
        Assert.True(columns.CanMove("size", 1));
        Assert.True(columns.CanMove("date", -1));
        Assert.True(columns.CanMove("type", -1));
        Assert.False(columns.CanMove("type", 1));
        Assert.False(columns.CanMove("name", 1));
        Assert.False(columns.CanMove("dimensions", 1));
        Assert.False(columns.CanMove("size", 0));
    }

    [Fact]
    public void Move_TheNewOrderIsWhatIsSavedAndRestored()
    {
        var columns = new ColumnLayout();
        columns.Move("type", 1);

        var restored = new ColumnLayout();
        restored.RestoreVisibleIds(columns.SnapshotVisibleIds());

        Assert.Equal(["name", "type", "size", "date"], restored.VisibleIds);
    }

    [Fact]
    public void LazyColumns_NameTheirFactKindAndWhichEntriesCanHaveAValue()
    {
        var columns = new ColumnLayout();
        Assert.Equal(LazyColumns.FolderSize, columns.Find("size")!.FactKind);
        Assert.Equal(LazyColumns.ItemCount, columns.Find("items")!.FactKind);
        Assert.Equal(LazyColumns.Dimensions, columns.Find("dimensions")!.FactKind);
        Assert.Equal(LazyColumns.Duration, columns.Find("duration")!.FactKind);
        Assert.Equal(LazyColumns.DateTaken, columns.Find("date_taken")!.FactKind);
        Assert.Equal(LazyColumns.Camera, columns.Find("camera")!.FactKind);
        Assert.Equal(LazyColumns.Pages, columns.Find("pages")!.FactKind);
        Assert.Null(columns.Find("name")!.FactKind);
        Assert.Null(columns.Find("created")!.FactKind);

        var folder = new FileEntry { Name = "src", IsDir = true };
        var photo = new FileEntry { Name = "a.JPG", Extension = "JPG" };
        var clip = new FileEntry { Name = "a.mkv", Extension = "mkv" };
        var song = new FileEntry { Name = "a.flac", Extension = "flac" };
        var paper = new FileEntry { Name = "a.pdf", Extension = "pdf" };
        var text = new FileEntry { Name = "a.txt", Extension = "txt" };
        Assert.True(LazyColumns.CanHaveValue(LazyColumns.FolderSize, folder));
        Assert.False(LazyColumns.CanHaveValue(LazyColumns.FolderSize, photo));
        Assert.True(LazyColumns.CanHaveValue(LazyColumns.ItemCount, folder));
        Assert.True(LazyColumns.CanHaveValue(LazyColumns.Dimensions, photo));
        Assert.False(LazyColumns.CanHaveValue(LazyColumns.Dimensions, clip));
        Assert.True(LazyColumns.CanHaveValue(LazyColumns.Duration, clip));
        Assert.True(LazyColumns.CanHaveValue(LazyColumns.Duration, song));
        Assert.False(LazyColumns.CanHaveValue(LazyColumns.Duration, photo));
        Assert.True(LazyColumns.CanHaveValue(LazyColumns.DateTaken, photo));
        Assert.True(LazyColumns.CanHaveValue(LazyColumns.Camera, photo));
        Assert.True(LazyColumns.CanHaveValue(LazyColumns.Pages, paper));
        Assert.False(LazyColumns.CanHaveValue(LazyColumns.Pages, text));
        Assert.False(LazyColumns.CanHaveValue(LazyColumns.Dimensions, folder));
    }

    [Fact]
    public void Names_IsForFilesThatAreNotLinks()
    {
        Assert.True(LazyColumns.CanHaveValue(LazyColumns.Names, new FileEntry { Name = "a.txt", Extension = "txt" }));
        Assert.True(LazyColumns.CanHaveValue(LazyColumns.Names, new FileEntry { Name = "noextension" }));
        Assert.False(LazyColumns.CanHaveValue(LazyColumns.Names, new FileEntry { Name = "src", IsDir = true }));
        Assert.False(LazyColumns.CanHaveValue(LazyColumns.Names, new FileEntry { Name = "a.lnk.txt", IsSymlink = true, LinkKind = "symbolic-file" }));
        Assert.Contains(LazyColumns.Names, LazyColumns.Kinds);
        Assert.Equal(LazyColumns.Automatic, LazyColumns.DefaultMode(LazyColumns.Names));
    }

    [Fact]
    public void ColumnLayout_HasANamesColumnOffByDefault()
    {
        var columns = new ColumnLayout();
        var names = columns.Find("names");
        Assert.NotNull(names);
        Assert.Equal(("Names", LazyColumns.Names), (names!.Label, names.FactKind));
        Assert.DoesNotContain("names", ColumnLayout.DefaultVisible);
    }

    [Fact]
    public void Names_ShowsTheCountAndSortsByIt()
    {
        static FileEntry With(string name, string count) => new()
        {
            Name = name,
            Facts = new Dictionary<string, EntryFact>(StringComparer.Ordinal)
            {
                [LazyColumns.Names] = new EntryFact { Path = name, Kind = LazyColumns.Names, State = EntryFact.Ready, Text = count, Sort = double.Parse(count, System.Globalization.CultureInfo.InvariantCulture) },
            },
        };
        var two = With("b.txt", "2");
        var ten = With("a.txt", "10");
        Assert.Equal("2", EntryPresentation.ColumnText(two, LazyColumns.Names));
        Assert.Equal(["b.txt", "a.txt"], EntryPresentation.SortEntries([ten, two], LazyColumns.Names).Select(entry => entry.Name));
    }

    [Fact]
    public void LazyColumns_FolderSizeIsOnRequestAndTheRestAutomatic()
    {
        Assert.Equal(LazyColumns.OnRequest, LazyColumns.DefaultMode(LazyColumns.FolderSize));
        foreach (var kind in new[] { LazyColumns.ItemCount, LazyColumns.Dimensions, LazyColumns.Duration, LazyColumns.DateTaken, LazyColumns.Camera, LazyColumns.Pages })
        {
            Assert.Equal(LazyColumns.Automatic, LazyColumns.DefaultMode(kind));
        }

        var modes = LazyColumns.NormalizeModes(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [LazyColumns.Dimensions] = "ON-REQUEST",
            [LazyColumns.FolderSize] = "automatic",
            ["unknown"] = "automatic",
            [LazyColumns.Pages] = "sometimes",
        });
        Assert.Equal(new Dictionary<string, string> { [LazyColumns.Dimensions] = LazyColumns.OnRequest, [LazyColumns.FolderSize] = LazyColumns.Automatic }, modes);
        Assert.Equal(LazyColumns.OnRequest, LazyColumns.ModeFor(modes, LazyColumns.Dimensions));
        Assert.Equal(LazyColumns.Automatic, LazyColumns.ModeFor(modes, LazyColumns.Pages));
    }

    [Fact]
    public void ColumnLayout_ClampsResizeAndAppliesPresets()
    {
        var columns = new ColumnLayout();
        columns.Resize("size", 10);
        Assert.Equal(36, columns.WidthOf("size"));
        columns.Resize("size", 800);
        Assert.Equal(800, columns.WidthOf("size"));
        columns.Resize("name", 40);
        Assert.Equal(80, columns.WidthOf("name"));
        columns.Resize("name", 500);
        Assert.Equal(500, columns.WidthOf("name"));
        Assert.Equal(columns.VisibleColumns.Sum(column => column.Width), columns.VisibleWidth);
        columns.ApplyPreset("developer");
        Assert.Contains("git", columns.VisibleIds);
        Assert.Equal(["name", "size", "date", "extension", "git", "symlink", "path"], columns.VisibleColumns.Select(column => column.Id));
        columns.RestoreWidths(new Dictionary<string, double> { ["name"] = 300 });
        Assert.Equal(300, columns.WidthOf("name"));
    }

    [Fact]
    public void ColumnLayout_RestoresExplicitVisibleColumns()
    {
        var columns = new ColumnLayout();
        columns.ApplyPreset("developer");

        columns.RestoreVisibleIds(["name", "git", "name", "missing", "path"]);

        Assert.Equal(["name", "git", "path"], columns.SnapshotVisibleIds());
        Assert.Equal(["name", "git", "path"], columns.VisibleColumns.Select(column => column.Id));

        columns.RestoreVisibleIds([]);
        Assert.Equal(["name", "git", "path"], columns.SnapshotVisibleIds());
    }

    [Fact]
    public void PrimaryAndSecondaryColumnLayouts_AreIndependent()
    {
        var primary = new ColumnLayout();
        var secondary = new ColumnLayout();

        primary.Resize("name", 300);
        primary.ApplyPreset("developer");
        primary.RestoreVisibleIds(["name", "git"]);

        Assert.Equal(240, secondary.WidthOf("name"));
        Assert.Equal(ColumnLayout.DefaultVisible, secondary.SnapshotVisibleIds());
        Assert.DoesNotContain("git", secondary.VisibleIds);

        secondary.Resize("size", 180);
        secondary.ApplyPreset("photo");

        Assert.Equal(300, primary.WidthOf("name"));
        Assert.Equal(["name", "git"], primary.SnapshotVisibleIds());
        Assert.Equal(180, secondary.WidthOf("size"));
        Assert.Contains("date", secondary.VisibleIds);
        Assert.DoesNotContain("git", secondary.VisibleIds);
    }

    [Fact]
    public void EffectiveForPaneWidth_UsesCompactProjectionWithoutChangingSavedLayout()
    {
        var columns = new ColumnLayout();
        columns.ApplyPreset("developer");
        columns.Resize("name", 420);

        var wide = columns.EffectiveForPaneWidth(900, dualPane: true, decorationsAvailable: true);
        Assert.Equal(["name", "size", "date", "extension", "git", "symlink", "path"], wide.SnapshotVisibleIds());
        Assert.Equal(420, wide.WidthOf("name"));

        var compact = columns.EffectiveForPaneWidth(520, dualPane: true, decorationsAvailable: true);
        Assert.Equal(["name", "size", "date", "git", "extension", "symlink", "path"], compact.SnapshotVisibleIds());
        Assert.Equal(86, compact.WidthOf("size"));
        Assert.Equal(136, compact.WidthOf("date"));
        Assert.Equal(82, compact.WidthOf("git"));
        Assert.Equal(180, compact.WidthOf("name"));

        var compactWithoutGit = columns.EffectiveForPaneWidth(520, dualPane: true, decorationsAvailable: false);
        Assert.Equal(["name", "size", "date", "extension", "symlink", "path"], compactWithoutGit.SnapshotVisibleIds());
        Assert.Equal(["name", "size", "date", "extension", "git", "symlink", "path"], columns.SnapshotVisibleIds());
        Assert.Equal(420, columns.WidthOf("name"));
    }

    [Fact]
    public void StatusColumn_KeepsTheIdGitWithTheHeaderStatus()
    {
        Assert.Equal("git", ColumnLayout.DecorationColumnId);
        var columns = new ColumnLayout();
        var status = columns.Find(ColumnLayout.DecorationColumnId);

        Assert.NotNull(status);
        Assert.Equal("Status", status!.Label);
        Assert.Equal("git", status.Sort);

        // Saved layouts that name the column by its old id still load.
        columns.RestoreVisibleIds(["name", "git"]);
        Assert.Equal(["name", "git"], columns.SnapshotVisibleIds());
        Assert.Contains("git", ColumnLayout.Presets["developer"]);
    }

    [Fact]
    public void SidebarSectionVisibility_HidesEmptyOptionalSections()
    {
        var settings = new UiSettings
        {
            ShowQuickAccess = true,
            ShowFolderTree = true,
            ShowBookmarks = true,
            ShowRecentLocations = true,
            ShowSmartFolders = true,
            ShowTags = true,
        };

        Assert.True(SidebarSectionVisibility.QuickAccess(settings));
        // The empty tree still has a button to set its root.
        Assert.True(SidebarSectionVisibility.FolderTree(settings));
        Assert.True(SidebarSectionVisibility.Bookmarks(settings));
        Assert.False(SidebarSectionVisibility.Recent(settings, rowCount: 0));
        Assert.True(SidebarSectionVisibility.Recent(settings, rowCount: 2));
        Assert.False(SidebarSectionVisibility.SmartFolders(settings, rowCount: 0, searchActive: false));
        Assert.True(SidebarSectionVisibility.SmartFolders(settings, rowCount: 0, searchActive: true));
        Assert.False(SidebarSectionVisibility.Tags(settings, rowCount: 0, activeTagFilter: false));
        Assert.True(SidebarSectionVisibility.Tags(settings, rowCount: 3, activeTagFilter: false));
        Assert.True(SidebarSectionVisibility.Tags(settings, rowCount: 0, activeTagFilter: true));

        settings.ShowFolderTree = false;
        settings.ShowRecentLocations = false;
        settings.ShowSmartFolders = false;
        settings.ShowTags = false;

        Assert.False(SidebarSectionVisibility.FolderTree(settings));
        Assert.False(SidebarSectionVisibility.Recent(settings, rowCount: 2));
        Assert.False(SidebarSectionVisibility.SmartFolders(settings, rowCount: 1, searchActive: true));
        Assert.False(SidebarSectionVisibility.Tags(settings, rowCount: 2, activeTagFilter: true));
    }
}
