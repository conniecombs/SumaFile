using System.Text;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class ContextMenuLayoutTests
{
    private static readonly PluginContextMenuGroup[] Plugins =
    [
        new("git", "Git", [new("plugin:git:commit", "Commit…", ""), new("plugin:git:pull", "Pull", "")]),
        new("notes", "Notes", [new("plugin:notes:add", "Add note", "")]),
    ];

    /// <summary>A sweep over what decides a menu: how much is selected and of what kind, the clipboard, the other
    /// pane, archives, links, the Recycle Bin, and plugin groups.</summary>
    public static IEnumerable<ContextMenuRequest> Sweep()
    {
        foreach (var inBin in new[] { false, true })
        foreach (var count in new[] { 0, 1, 2, 3 })
        foreach (var folders in new[] { 0, 1, count }.Distinct().Where(f => f <= count))
        foreach (var clipboard in new[] { false, true })
        foreach (var otherPane in new[] { false, true })
        foreach (var special in new[] { "", "archive", "link", "inside-archive", "denied" })
        foreach (var plugins in new[] { false, true })
        {
            yield return new ContextMenuRequest
            {
                InRecycleBin = inBin,
                SelectionCount = count,
                FolderSelectionCount = folders,
                HasFolderSelection = folders > 0,
                SelectedIsDirectory = count == 1 && folders == 1,
                SelectedDirectoryPath = count == 1 && folders == 1 ? @"C:\Work\Folder" : null,
                AllSelectedAreFiles = count > 0 && folders == 0,
                HasClipboard = clipboard,
                ClipboardIsCopy = !otherPane,
                PasteAsJunctionReason = clipboard ? "A junction needs a folder" : null,
                DualPaneEnabled = otherPane,
                OtherPaneHasPath = otherPane,
                OtherPanePath = otherPane ? @"D:\Other" : null,
                SelectedIsArchive = special == "archive" && count == 1 && folders == 0,
                ArchiveExtractFolderName = special == "archive" ? "photos" : null,
                SelectedLinkKind = special == "link" && count == 1 ? "junction" : null,
                SelectionInsideArchive = special == "inside-archive",
                SelectedExtension = special == "denied" ? ".exe" : ".txt",
                OpenWithApplications = special == "" && count == 1
                    ? [OpenWithApplication.FromPath(@"C:\Windows\notepad.exe", "Notepad", "suggested")]
                    : [],
                PluginMenus = plugins ? Plugins : [],
            };
        }
    }

    private static string Text(IEnumerable<ContextMenuEntry> entries, int depth = 0)
    {
        var text = new StringBuilder();
        foreach (var entry in entries)
        {
            text.Append(' ', depth * 2)
                .Append(entry.Kind == ContextMenuKind.Divider ? "---" : entry.Id)
                .Append('|').Append(entry.Label)
                .Append('|').Append(entry.Shortcut)
                .Append('|').Append(entry.IconGlyph)
                .Append('|').Append(entry.CommandParameter)
                .Append('|').Append(entry.Disabled ? "disabled" : "")
                .Append('|').Append(entry.UnavailableReason)
                .AppendLine();
            text.Append(Text(entry.Children, depth + 1));
        }

        return text.ToString();
    }

    private static CommandSurfaceLayout With(string menu, List<ContextMenuLayoutEntry> entries, params string[] offered)
    {
        var layout = CommandSurfaceLayout.CreateDefault();
        layout.ContextMenus[menu] = entries;
        layout.OfferedMenuItems = [.. offered.Select(key => ContextMenuLayout.OfferKey(menu, key))];
        return layout;
    }

    private static CommandSurfaceLayout AllDefaultsSpelledOut()
    {
        var layout = CommandSurfaceLayout.CreateDefault();
        foreach (var menu in ContextMenuLayout.Menus)
        {
            layout.ContextMenus[menu] = ContextMenuLayout.DefaultMenu(menu);
        }

        return layout;
    }

    [Fact]
    public void TheDefaultLayoutOfEveryMenuIsTheMenuTheBuilderMakesByItself()
    {
        var spelledOut = AllDefaultsSpelledOut();
        var saved = CommandSurfaceLayout.FromJson(spelledOut.ToJson());
        Assert.Equal(5, saved.ContextMenus.Count);

        var requests = 0;
        foreach (var request in Sweep())
        {
            var expected = Text(ContextMenuBuilder.Build(request));
            Assert.Equal(expected, Text(ContextMenuBuilder.Build(request, null)));
            Assert.Equal(expected, Text(ContextMenuBuilder.Build(request, CommandSurfaceLayout.CreateDefault())));
            Assert.Equal(expected, Text(ContextMenuBuilder.Build(request, spelledOut)));
            Assert.Equal(expected, Text(ContextMenuBuilder.Build(request, saved)));
            requests++;
        }

        Assert.True(requests > 500, $"the sweep made {requests} requests");
    }

    [Theory]
    [InlineData(0, false, false, ContextMenuLayout.Background)]
    [InlineData(1, false, false, ContextMenuLayout.File)]
    [InlineData(1, true, false, ContextMenuLayout.Folder)]
    [InlineData(4, false, false, ContextMenuLayout.Several)]
    [InlineData(0, false, true, ContextMenuLayout.RecycleBin)]
    [InlineData(2, false, true, ContextMenuLayout.RecycleBin)]
    public void TheRequestSaysWhichOfTheFiveMenusItIs(int count, bool folder, bool inBin, string menu)
    {
        Assert.Equal(menu, ContextMenuLayout.MenuFor(new ContextMenuRequest
        {
            SelectionCount = count,
            SelectedIsDirectory = folder,
            InRecycleBin = inBin,
        }));
    }

    [Fact]
    public void BuiltInSubmenusAreOrdinarySubmenusOfTheDefaultAndOpenWithStaysOneItem()
    {
        var file = ContextMenuLayout.DefaultMenu(ContextMenuLayout.File);
        var tools = Assert.Single(file, entry => entry.Id == "ctx-more-actions-menu");
        Assert.True(tools.IsSubmenu);
        Assert.Contains(tools.Children!, entry => entry.Id == "ctx-terminal");
        Assert.Contains(file, entry => entry.IsSubmenu && entry.Id == "ctx-send-to-menu");
        Assert.Contains(file, entry => entry.IsSubmenu && entry.Id == "ctx-archive-menu");
        Assert.Contains(ContextMenuLayout.DefaultMenu(ContextMenuLayout.Background), entry => entry.IsSubmenu && entry.Id == "overflow-new");

        var openWith = Assert.Single(file, entry => entry.Id == "ctx-open-with");
        Assert.Equal(ContextMenuLayoutEntry.CommandKind, openWith.Kind);
        Assert.Null(openWith.Children);
        var clipboard = Assert.Single(file, entry => entry.Id == "ctx-clipboard-menu");
        Assert.Equal(ContextMenuLayoutEntry.CommandKind, Assert.Single(clipboard.Children!, entry => entry.Id == "ctx-paste-as").Kind);
    }

    [Fact]
    public void ALayoutReordersHidesAndGroupsWhileTheRulesStayTheBuilders()
    {
        var layout = With(
            ContextMenuLayout.File,
            [
                ContextMenuLayoutEntry.Command("ctx-info"),
                ContextMenuLayoutEntry.Command("ctx-open"),
                ContextMenuLayoutEntry.Separator(),
                ContextMenuLayoutEntry.Submenu(null, "Mine", [
                    ContextMenuLayoutEntry.Command("ctx-terminal"),
                    ContextMenuLayoutEntry.Command("ctx-paste"),
                    ContextMenuLayoutEntry.Command("ctx-bookmark"),
                    ContextMenuLayoutEntry.Command("ctx-go-to-target"),
                ]),
            ],
            [.. ContextMenuLayout.Flatten(ContextMenuLayout.DefaultMenu(ContextMenuLayout.File)).Select(entry => entry.Id).OfType<string>()]);
        var request = new ContextMenuRequest { SelectionCount = 1, AllSelectedAreFiles = true, SelectedExtension = ".txt" };

        var menu = ContextMenuBuilder.Build(request, layout);

        Assert.Equal(["ctx-info", "ctx-open", "", ContextMenuLayout.UserSubmenuId], menu.Select(entry => entry.Id));
        var mine = menu[^1];
        Assert.Equal("Mine", mine.Label);
        // Go to link target is hidden by its rule (the file is no link); Paste and Bookmark are greyed out by theirs.
        Assert.Equal(["ctx-terminal", "ctx-paste", "ctx-bookmark"], mine.Children.Select(entry => entry.Id));
        Assert.True(mine.Children[1].Disabled);
        Assert.True(mine.Children[2].Disabled);
        Assert.False(mine.Children[0].Disabled);

        // The other menus are untouched.
        var folder = new ContextMenuRequest { SelectionCount = 1, SelectedIsDirectory = true, FolderSelectionCount = 1 };
        Assert.Equal(Text(ContextMenuBuilder.Build(folder)), Text(ContextMenuBuilder.Build(folder, layout)));
    }

    [Fact]
    public void AnAppCommandThatDoesNotActOnTheSelectionCanBeAddedAndIsAlwaysEnabled()
    {
        var layout = With(
            ContextMenuLayout.Background,
            [ContextMenuLayoutEntry.Command("ctx-refresh"), ContextMenuLayoutEntry.Command("settings"), ContextMenuLayoutEntry.Command("rename")]);
        layout.Normalize();

        // Rename acts on the selection: it is offered only as its built-in item, so the bare command is dropped.
        Assert.Equal(["ctx-refresh", "settings"], layout.ContextMenus[ContextMenuLayout.Background].Select(entry => entry.Id));
        var menu = ContextMenuBuilder.Build(new ContextMenuRequest(), layout);
        var settings = Assert.Single(menu, entry => entry.Id == "overflow-settings");
        Assert.Equal("Open settings", settings.Label);
        Assert.False(settings.Disabled);
        Assert.Equal("settings", CommandAliasCatalog.Normalize(settings.Id));

        Assert.True(AppCommandCatalog.ActsOnSelection("rename"));
        Assert.False(AppCommandCatalog.ActsOnSelection("settings"));
        Assert.All(
            AppCommandCatalog.BuiltIn.Where(command => AppCommandCatalog.ActsOnSelection(command.Id)),
            command => Assert.False(ContextMenuLayout.IsMenuAppCommand(command.Id)));
    }

    [Fact]
    public void RenamedAndEmptyTaskGroupsRespectTheSavedLayout()
    {
        var saved = AllDefaultsSpelledOut();
        var file = saved.ContextMenus[ContextMenuLayout.File];
        saved.OfferedMenuItems = ContextMenuLayout.Flatten(file).Select(entry => entry.Id).OfType<string>()
            .Select(id => ContextMenuLayout.OfferKey(ContextMenuLayout.File, id)).ToList();
        file.Single(entry => entry.Id == "ctx-send-to-menu").Name = "Destinations";
        file.Single(entry => entry.Id == "ctx-more-actions-menu").Children =
            [ContextMenuLayoutEntry.Command("ctx-compare")];
        saved.ContextMenus[ContextMenuLayout.Background].Single(entry => entry.Id == "ctx-paste-options-menu")
            .Name = "Paste options";
        var layout = CommandSurfaceLayout.FromJson(saved.ToJson());
        var menu = ContextMenuBuilder.Build(ContextMenuLayout.Sample(ContextMenuLayout.File), layout);
        Assert.Equal("ctx-transfer-to", Assert.Single(menu.Single(entry => entry.Label == "Destinations").Children).Id);
        Assert.DoesNotContain(menu, entry => entry.Id == "ctx-more-actions-menu");
        var background = ContextMenuBuilder.Build(ContextMenuLayout.Sample(ContextMenuLayout.Background), layout);
        Assert.Equal("ctx-paste-as-file", Assert.Single(background.Single(entry => entry.Label == "Paste options").Children).Id);
    }

    [Fact]
    public void DynamicWorkflowsStayIntactBesidePluginGroupsAfterSavingAndReopening()
    {
        var workflow = new Workflow { Name = "Review", Input = WorkflowInput.Selection };
        var request = new ContextMenuRequest
        {
            SelectionCount = 1, AllSelectedAreFiles = true, Workflows = [workflow], PluginMenus = Plugins,
        };
        var saved = CommandSurfaceLayout.FromJson(AllDefaultsSpelledOut().ToJson());
        var menu = ContextMenuBuilder.Build(request, saved);
        var workflows = Assert.Single(menu, entry => entry.Id == "ctx-workflows-menu");
        Assert.Equal([workflow.CommandId, "ctx-workflows"], workflows.Children.Select(item => item.Id));
        Assert.Equal("Review…", workflows.Children[0].Label);
        Assert.Equal("ctx-plugin-menu:git", menu[menu.ToList().IndexOf(workflows) + 1].Id);
        Assert.Equal(Text(ContextMenuBuilder.Build(request)), Text(menu));
    }

    [Fact]
    public void APluginGroupIsPutAtItsPlaceOnceAndStaysRemovedAfterThat()
    {
        var request = new ContextMenuRequest { SelectionCount = 1, AllSelectedAreFiles = true, PluginMenus = Plugins };
        List<ContextMenuLayoutEntry> saved =
        [
            ContextMenuLayoutEntry.Command("ctx-open"),
            ContextMenuLayoutEntry.Submenu("ctx-archive-menu", null, [ContextMenuLayoutEntry.Command("ctx-compress")]),
            ContextMenuLayoutEntry.Command("ctx-info"),
        ];
        var everyBuiltIn = ContextMenuLayout.Flatten(ContextMenuLayout.DefaultMenu(ContextMenuLayout.File))
            .Select(entry => entry.Id).OfType<string>().ToArray();

        // Never offered: both groups follow Archive, in the builder's order.
        var first = ContextMenuBuilder.Build(request, With(ContextMenuLayout.File, ContextMenuLayout.Copy(saved), everyBuiltIn));
        Assert.Equal(
            ["ctx-open", "ctx-archive-menu", "ctx-plugin-menu:git", "ctx-plugin-menu:notes", "ctx-info"],
            first.Select(entry => entry.Id));

        // Offered and since removed: Git stays out. Notes, placed by the user, is where they put it.
        List<ContextMenuLayoutEntry> edited = [ContextMenuLayoutEntry.PluginGroup("notes"), .. ContextMenuLayout.Copy(saved)];
        var later = ContextMenuBuilder.Build(
            request,
            With(ContextMenuLayout.File, edited, [.. everyBuiltIn, "ctx-plugin-menu:git", "ctx-plugin-menu:notes"]));
        Assert.Equal(["ctx-plugin-menu:notes", "ctx-open", "ctx-archive-menu", "ctx-info"], later.Select(entry => entry.Id));

        // One plugin command on its own.
        var single = ContextMenuBuilder.Build(request, With(
            ContextMenuLayout.File,
            [ContextMenuLayoutEntry.Command("ctx-open"), new ContextMenuLayoutEntry { Kind = ContextMenuLayoutEntry.PluginCommandKind, Id = "plugin:git:pull" }],
            [.. everyBuiltIn, "ctx-plugin-menu:git", "ctx-plugin-menu:notes"]));
        Assert.Equal(["ctx-open", "plugin:git:pull"], single.Select(entry => entry.Id));
    }

    [Fact]
    public void ABuiltInItemTheSavedMenuWasNeverOfferedIsAddedAtItsDefaultPlace()
    {
        // A layout saved before Quick Look and the terminal item in More actions.
        var known = ContextMenuLayout.Flatten(ContextMenuLayout.DefaultMenu(ContextMenuLayout.File))
            .Select(entry => entry.Id).OfType<string>()
            .Where(id => id is not ("ctx-preview" or "ctx-terminal"))
            .ToArray();
        List<ContextMenuLayoutEntry> saved =
        [
            ContextMenuLayoutEntry.Command("ctx-go-to-target"),
            ContextMenuLayoutEntry.Command("ctx-open"),
            ContextMenuLayoutEntry.Submenu("ctx-more-actions-menu", null, [ContextMenuLayoutEntry.Command("ctx-compare")]),
        ];

        var withNew = ContextMenuLayout.WithNewItems(ContextMenuLayout.File, saved, [.. known.Select(id => ContextMenuLayout.OfferKey(ContextMenuLayout.File, id))], []);

        // Quick Look follows Go to link target, as in the default. The terminal goes into More actions.
        Assert.Equal(["ctx-go-to-target", "ctx-preview", "ctx-open", "ctx-more-actions-menu"], withNew.Select(entry => entry.Id));
        Assert.Equal(["ctx-compare", "ctx-terminal"], withNew[^1].Children!.Select(entry => entry.Id));
        // The saved list itself is not changed.
        Assert.Equal(3, saved.Count);
    }

    [Fact]
    public void ReadingALayoutDropsWhatCannotBeUsedAndADamagedMenuIsTheDefault()
    {
        var layout = CommandSurfaceLayout.FromJson("""
            {
              "version": 2,
              "contextMenus": {
                "file": [
                  { "kind": "separator" },
                  { "kind": "command", "id": "ctx-open" },
                  { "kind": "command", "id": "ctx-open" },
                  { "kind": "command", "id": "ctx-no-such-item" },
                  { "kind": "teleport", "id": "ctx-copy" },
                  { "kind": "separator" },
                  { "kind": "separator" },
                  { "kind": "submenu", "name": "Empty", "children": [ { "kind": "separator" } ] },
                  { "kind": "submenu", "name": "  A  ", "children": [
                    { "kind": "submenu", "name": "B", "children": [
                      { "kind": "submenu", "name": "C", "children": [
                        { "kind": "submenu", "name": "D", "children": [ { "kind": "command", "id": "ctx-copy" } ] } ] } ] } ] },
                  { "kind": "submenu", "children": [ { "kind": "command", "id": "ctx-cut" } ] },
                  { "kind": "custom", "id": "my-command" },
                  { "kind": "windows-items" },
                  { "kind": "plugin-group", "id": "git" },
                  { "kind": "plugin-group", "id": "Not A Plugin" },
                  { "kind": "separator" }
                ],
                "folder": [ { "kind": "separator" }, { "kind": "command", "id": "nope" } ],
                "elsewhere": [ { "kind": "command", "id": "ctx-open" } ],
                "several": null
              },
              "offeredMenuItems": [ "file|ctx-open", "file|ctx-open", "folder|ctx-open", "" ]
            }
            """);

        Assert.Equal([ContextMenuLayout.File], layout.ContextMenus.Keys);
        var file = layout.ContextMenus[ContextMenuLayout.File];
        Assert.Equal(
            ["command:ctx-open", "separator:", "submenu:", "custom:my-command", "windows-items:", "plugin-group:git"],
            file.Select(entry => $"{entry.Kind}:{entry.Id}"));
        // Three deep at most: C's and D's item moves up into B.
        var a = file[2];
        Assert.Equal("A", a.Name);
        var b = Assert.Single(a.Children!);
        Assert.Equal("B", b.Name);
        Assert.Equal("ctx-copy", Assert.Single(b.Children!).Id);
        Assert.Equal(["file|ctx-open"], layout.OfferedMenuItems);

        // A menu the layout does not hold is the default one.
        Assert.Null(layout.MenuEntries(ContextMenuLayout.Folder));
        var request = ContextMenuLayout.Sample(ContextMenuLayout.Folder);
        Assert.Equal(Text(ContextMenuBuilder.Build(request)), Text(ContextMenuBuilder.Build(request, layout)));

        // It survives a save and a load unchanged, and a copy shares nothing.
        var again = CommandSurfaceLayout.FromJson(layout.ToJson());
        Assert.Equal(layout.ToJson(), again.ToJson());
        var copy = layout.Clone();
        copy.ContextMenus[ContextMenuLayout.File].Clear();
        Assert.Equal(6, layout.ContextMenus[ContextMenuLayout.File].Count);
    }

    [Fact]
    public void AVersionOneLayoutKeepsItsToolbarAndHasDefaultMenus()
    {
        var layout = CommandSurfaceLayout.FromJson("""
            { "version": 1, "toolbarDisplayMode": "labels", "primaryToolbar": [ { "kind": "command", "id": "settings" } ] }
            """);

        Assert.Equal(2, CommandSurfaceLayout.CurrentVersion);
        Assert.Equal(CommandSurfaceLayout.CurrentVersion, layout.Version);
        Assert.Equal(["settings"], layout.PrimaryToolbar.Select(item => item.Id));
        Assert.Empty(layout.ContextMenus);
        Assert.Empty(layout.OfferedMenuItems);
    }

    [Fact]
    public void AnItemMayBePutOnlyInAMenuWhereTheBuilderShowsIt()
    {
        Assert.True(ContextMenuLayout.CanAppear(ContextMenuLayout.File, "ctx-rename"));
        Assert.True(ContextMenuLayout.CanAppear(ContextMenuLayout.Background, "ctx-refresh"));
        Assert.False(ContextMenuLayout.CanAppear(ContextMenuLayout.File, "ctx-refresh"));
        Assert.False(ContextMenuLayout.CanAppear(ContextMenuLayout.Background, "ctx-rename"));
        Assert.False(ContextMenuLayout.CanAppear(ContextMenuLayout.Folder, "ctx-open-with"));
        Assert.True(ContextMenuLayout.CanAppear(ContextMenuLayout.RecycleBin, "ctx-restore"));
        Assert.False(ContextMenuLayout.CanAppear(ContextMenuLayout.File, "ctx-restore"));

        // Checked against the builder's rules: whatever it shows for a request may appear in that request's menu.
        foreach (var request in Sweep())
        {
            var menu = ContextMenuLayout.MenuFor(request);
            foreach (var id in Ids(ContextMenuBuilder.Build(request)).Where(id => !id.Contains("plugin", StringComparison.Ordinal)))
            {
                Assert.True(ContextMenuLayout.CanAppear(menu, id), $"{id} shows in {menu} but may not be put there");
            }
        }

        static IEnumerable<string> Ids(IEnumerable<ContextMenuEntry> entries) =>
            entries.Where(entry => entry.Kind == ContextMenuKind.Item)
                .SelectMany(entry => entry.Id is "ctx-open-with" or "ctx-paste-as" ? [entry.Id] : Ids(entry.Children).Prepend(entry.Id))
                .Select(id => id is "ctx-paste-as-hard-link" or "ctx-paste-as-symbolic-link" or "ctx-paste-as-junction"
                    ? "ctx-paste-as" : id);
    }
}
