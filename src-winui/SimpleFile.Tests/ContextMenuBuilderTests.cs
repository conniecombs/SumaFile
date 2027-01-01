using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;
using DriveInfo = SimpleFile.Ipc.DriveInfo;

namespace SimpleFile.Tests;

[Collection("Plugin catalogs")]
public class ContextMenuBuilderTests
{
    [Fact]
    public void CollectionActionsFitTheCurrentSelectionAndPane()
    {
        var folder = Flatten(ContextMenuBuilder.Build(new ContextMenuRequest())).ToList();
        Assert.Contains(folder, entry => entry.Id == "ctx-collections");
        Assert.DoesNotContain(folder, entry => entry.Id == "ctx-collection-add");
        var ordinary = Flatten(ContextMenuBuilder.Build(new ContextMenuRequest { SelectionCount = 2 })).ToList();
        Assert.Contains(ordinary, entry => entry.Id == "ctx-collection-add");
        Assert.DoesNotContain(ordinary, entry => entry.Id == "ctx-collection-remove");
        var collection = Flatten(ContextMenuBuilder.Build(new ContextMenuRequest { InCollection = true, SelectionCount = 2 })).ToList();
        Assert.Contains(collection, entry => entry.Id == "ctx-collection-remove");
        Assert.Contains(collection, entry => entry.Id == "ctx-collection-add");
    }

    [Fact]
    public void ContextMenu_KeepsWinUiIdsAndSeparatesPermanentDeletion()
    {
        var empty = ContextMenuBuilder.Build(new ContextMenuRequest());
        Assert.Contains(empty, entry => entry.Id == "ctx-tools-menu");
        Assert.Contains(Flatten(empty), entry => entry.Id == "ctx-terminal");
        Assert.DoesNotContain(empty, entry => entry.Id == "ctx-open");
        Assert.DoesNotContain(Flatten(empty), entry => entry.Id == "ctx-delete-menu");
        Assert.DoesNotContain(empty, entry => entry.Kind == ContextMenuKind.Divider && empty.Last() == entry);

        var selected = ContextMenuBuilder.Build(new ContextMenuRequest
        {
            SelectionCount = 1,
            SelectedIsDirectory = false,
            SelectedIsArchive = true,
            ArchiveExtractFolderName = "pack",
            DualPaneEnabled = true,
            OtherPaneHasPath = true,
            HasClipboard = true,
            AllSelectedAreFiles = true,
        });

        var open = Assert.Single(selected, entry => entry.Id == "ctx-open");
        var selectedFlat = Flatten(selected);
        Assert.Equal("Enter", open.Shortcut);
        Assert.False(string.IsNullOrWhiteSpace(open.IconGlyph));
        Assert.Contains(selected, entry => entry.Id == "ctx-open-with");
        Assert.Contains(selected, entry => entry.Id == "ctx-send-to-menu");
        Assert.Contains(selectedFlat, entry => entry.Id == "ctx-copy-to-pane");
        Assert.Contains(selectedFlat, entry => entry.Id == "ctx-copy-path" && entry.Shortcut == "Ctrl+Shift+C");
        Assert.DoesNotContain(selectedFlat, entry => entry.Id is "ctx-open-tab" or "ctx-open-other-pane" or "ctx-bookmark");
        Assert.DoesNotContain(selectedFlat, entry => entry.Id == "ctx-delete-menu");
        var recycleIndex = selected.ToList().FindIndex(entry => entry.Id == "ctx-delete-recycle");
        Assert.True(recycleIndex >= 0);
        var delete = selected[recycleIndex];
        Assert.Equal("Delete", delete.Label);
        Assert.Equal("Delete", delete.Shortcut);
        Assert.DoesNotContain(selected, entry => entry.Id == "ctx-delete-permanent");
        var more = Assert.Single(selected, entry => entry.Id == "ctx-more-actions-menu");
        Assert.Equal(ContextMenuKind.Divider, more.Children[^2].Kind);
        var permanent = more.Children[^1];
        Assert.Equal("ctx-delete-permanent", permanent.Id);
        Assert.Equal("Delete permanently", permanent.Label);
        Assert.Equal("Shift+Delete", permanent.Shortcut);
        var archive = Assert.Single(selected, entry => entry.Id == "ctx-archive-menu");
        Assert.False(string.IsNullOrWhiteSpace(archive.IconGlyph));
        Assert.Contains(archive.Children, child => child.Id == "ctx-extract-folder" && child.Label.Contains("pack/", StringComparison.Ordinal));
        Assert.Contains(selected, entry => entry.Id == "ctx-info");
    }

    [Fact]
    public void ContextMenu_VisibleEntriesKeepDisabledAndSkipOnlyHidden()
    {
        var noClipboard = ContextMenuBuilder.Build(new ContextMenuRequest { SelectionCount = 1, AllSelectedAreFiles = true });
        Assert.DoesNotContain(noClipboard, entry => entry.Id == "ctx-paste");
        Assert.Contains(Flatten(noClipboard), entry => entry.Id == "ctx-paste-as-file" && !entry.Disabled);

        var multi = ContextMenuBuilder.Build(new ContextMenuRequest { SelectionCount = 3, AllSelectedAreFiles = true });
        Assert.DoesNotContain(Flatten(multi), entry => entry.Id is "ctx-rename" or "ctx-compare" or "ctx-copy-to-pane");
        Assert.False(Assert.Single(multi, entry => entry.Id == "ctx-advanced-rename").Disabled);
        Assert.False(Assert.Single(multi, entry => entry.Id == "ctx-transfer-to").Disabled);

        // A file among the selected items: there is nothing to unpack in a file.
        var mixed = ContextMenuBuilder.Build(new ContextMenuRequest { SelectionCount = 2, FolderSelectionCount = 1, HasFolderSelection = true });
        Assert.DoesNotContain(Flatten(mixed), entry => entry.Id == "ctx-unpack");

        var visible = ContextMenuBuilder.VisibleEntries(
        [
            new ContextMenuEntry { Id = "a", Label = "A", Disabled = true },
            new ContextMenuEntry { Id = "b", Label = "B", Hidden = true },
        ]);
        Assert.Equal("a", Assert.Single(visible).Id);
        Assert.True(visible[0].Disabled);
    }

    [Fact]
    public void ContextMenu_HidesInapplicableItems()
    {
        var file = ContextMenuBuilder.Build(new ContextMenuRequest { SelectionCount = 1, AllSelectedAreFiles = true });
        Assert.DoesNotContain(Flatten(file), entry => entry.Id == "ctx-view-archive");
        Assert.DoesNotContain(Flatten(file), entry => entry.Id == "ctx-extract");
        Assert.DoesNotContain(Flatten(file), entry => entry.Id == "ctx-extract-folder");
        Assert.DoesNotContain(Flatten(file), entry => entry.Id == "ctx-extract-to");
        Assert.DoesNotContain(Flatten(file), entry => entry.Id == "ctx-restore");

        var folder = ContextMenuBuilder.Build(new ContextMenuRequest { SelectionCount = 1, SelectedIsDirectory = true });
        Assert.DoesNotContain(folder, entry => entry.Id == "ctx-open-with");
    }

    [Fact]
    public void ContextMenu_ClipboardOrganizeAndSendToGroupRelatedCommands()
    {
        var menu = ContextMenuBuilder.Build(new ContextMenuRequest
        {
            SelectionCount = 1,
            SelectedIsDirectory = true,
            DualPaneEnabled = true,
            OtherPaneHasPath = true,
        });
        var clipboard = Assert.Single(menu, entry => entry.Id == "ctx-clipboard-menu");
        Assert.Equal(["Copy path", "Paste as file…"], clipboard.Children.Select(entry => entry.Label));
        var organize = Assert.Single(menu, entry => entry.Id == "ctx-organize-menu");
        Assert.Equal(["Bookmark folder", "Create shortcut"], organize.Children.Take(2).Select(entry => entry.Label));

        var sendTo = Assert.Single(menu, entry => entry.Id == "ctx-send-to-menu");
        Assert.Equal(
            new[] { "ctx-transfer-to", "ctx-copy-to-pane", "ctx-move-to-pane", "ctx-compare-to-pane", "ctx-sync-folders" },
            sendTo.Children.Select(child => child.Id).ToArray());
    }

    [Fact]
    public void ContextMenu_SentenceCaseLabels()
    {
        var menu = ContextMenuBuilder.Build(new ContextMenuRequest { SelectionCount = 1, SelectedIsArchive = true });
        var flat = Flatten(menu);
        Assert.Contains(flat, entry => entry.Id == "ctx-view-archive");
        Assert.Contains(flat, entry => entry.Id == "ctx-extract-folder" && entry.Label == "Extract to folder");
        Assert.Contains(flat, entry => entry.Id == "ctx-color-label" && entry.Label == "Edit labels…");
        var storage = Assert.Single(ContextMenuBuilder.Build(new()), entry => entry.Id == "ctx-storage-menu");
        Assert.Contains(storage.Children, entry => entry.Id == "ctx-cleanup" && entry.Label == "Large files and duplicates here...");
        Assert.Contains(storage.Children, entry => entry.Id == "ctx-duplicates" && entry.Label == "Find duplicates here...");
        Assert.Contains(flat, entry => entry.Id == "ctx-compress" && entry.Label == "Create archive...");
    }

    [Fact]
    public void PaneMoreMenu_GroupsToolsAndDropsSelectionItems()
    {
        var more = ContextMenuBuilder.BuildPaneMoreMenu(new ContextMenuRequest
        {
            SelectionCount = 1,
            SelectedIsArchive = true,
            FolderSelectionCount = 2,
        });
        var flat = Flatten(more);
        foreach (var removed in new[]
        {
            "ctx-rename", "ctx-delete-recycle", "ctx-delete-permanent", "ctx-color-label", "ctx-view-archive",
            "ctx-extract-to", "ctx-compress", "ctx-folder-metrics", "ctx-duplicates",
        })
        {
            Assert.DoesNotContain(flat, entry => entry.Id == removed);
        }

        Assert.DoesNotContain(more, entry => entry.Id == "ctx-cleanup" || entry.Id == "ctx-terminal");
        var tools = Assert.Single(more, entry => entry.Id == "overflow-tools-menu");
        Assert.Equal("Tools", tools.Label);
        Assert.Equal(
            new[] { "ctx-sync-folders", "ctx-find-files", "ctx-search-everywhere", "overflow-operation-history", "ctx-workflows", "ctx-marketplace", "ctx-space-map", "ctx-cleanup", "ctx-terminal" },
            tools.Children.Select(child => child.Id).ToArray());
        Assert.Equal("Sync folders…", tools.Children.Single(item => item.Id == "ctx-sync-folders").Label);
        Assert.Equal("Ctrl+Alt+F", tools.Children.Single(item => item.Id == "ctx-find-files").Shortcut);
        Assert.Equal("Ctrl+Shift+F", tools.Children.Single(item => item.Id == "ctx-search-everywhere").Shortcut);
        Assert.Equal("Operation history...", tools.Children.Single(item => item.Id == "overflow-operation-history").Label);
        Assert.Equal("Large files and duplicates here...", tools.Children.Single(item => item.Id == "ctx-cleanup").Label);
        Assert.Equal("Ctrl+`", tools.Children.Single(item => item.Id == "ctx-terminal").Shortcut);
        Assert.Contains(more, entry => entry.Id == "overflow-profiles" && entry.Label == "Manage workspace profiles...");
    }

    [Fact]
    public void PaneMoreMenu_ViewOptionsListsFiveIconSizes()
    {
        var more = ContextMenuBuilder.BuildPaneMoreMenu(new ContextMenuRequest
        {
            OverflowedToolbarIds = [ToolbarOverflowPlanner.ViewOptions],
        });
        var view = Assert.Single(more, entry => entry.Id == "overflow-view");
        var icons = view.Children.Where(child => child.Id.StartsWith("icon:", StringComparison.Ordinal)).ToList();
        Assert.Equal(new[] { "icon:16", "icon:32", "icon:48", "icon:96", "icon:256" }, icons.Select(i => i.Id).ToArray());
        Assert.Equal(
            new[] { "Small icons", "Medium icons", "Large icons", "Extra large icons", "Huge icons" },
            icons.Select(i => i.Label).ToArray());
    }

    [Fact]
    public void ContextMenu_SendToLabelsNameOtherPaneDestination()
    {
        var fromPrimary = ContextMenuBuilder.Build(new ContextMenuRequest
        {
            SelectionCount = 2,
            DualPaneEnabled = true,
            MenuPane = PaneId.Primary,
            OtherPaneHasPath = true,
            OtherPanePath = @"D:\Sorted",
        });
        var primarySendTo = Assert.Single(fromPrimary, entry => entry.Id == "ctx-send-to-menu");
        Assert.Contains(primarySendTo.Children, entry => entry.Id == "ctx-copy-to-pane" && entry.Label == @"Copy to right pane: D:\Sorted");
        Assert.Contains(primarySendTo.Children, entry => entry.Id == "ctx-move-to-pane" && entry.Label == @"Move to right pane: D:\Sorted");
        // The comparison that copies nothing sits with them: it asks the same question first.
        var compare = Assert.Single(primarySendTo.Children, entry => entry.Id == "ctx-compare-to-pane");
        Assert.Equal(@"Compare with right pane: D:\Sorted…", compare.Label);
        Assert.False(compare.Disabled);

        var fromSecondary = ContextMenuBuilder.Build(new ContextMenuRequest
        {
            SelectionCount = 1,
            DualPaneEnabled = true,
            MenuPane = PaneId.Secondary,
            OtherPaneHasPath = true,
            OtherPanePath = @"R:\Inbox",
        });
        var secondarySendTo = Assert.Single(fromSecondary, entry => entry.Id == "ctx-send-to-menu");
        Assert.Contains(secondarySendTo.Children, entry => entry.Id == "ctx-copy-to-pane" && entry.Label == @"Copy to left pane: R:\Inbox");
        Assert.Contains(secondarySendTo.Children, entry => entry.Id == "ctx-move-to-pane" && entry.Label == @"Move to left pane: R:\Inbox");
        Assert.Contains(secondarySendTo.Children, entry => entry.Id == "ctx-compare-to-pane" && entry.Label == @"Compare with left pane: R:\Inbox…");

        // With just one destination, the transfer dialog is one click away.
        var single = ContextMenuBuilder.Build(new ContextMenuRequest { SelectionCount = 1 });
        Assert.DoesNotContain(single, entry => entry.Id == "ctx-send-to-menu");
        Assert.Equal("Ctrl+Alt+D", Assert.Single(single, entry => entry.Id == "ctx-transfer-to").Shortcut);
        var connected = ContextMenuBuilder.Build(new ContextMenuRequest { SelectionCount = 1, ConnectionName = "Backup" });
        var send = Assert.Single(connected, entry => entry.Id == "ctx-send-to-menu");
        Assert.Equal(["Copy or move to…", "Upload to Backup…"], send.Children.Select(item => item.Label));
        Assert.All(send.Children, item => Assert.False(item.Disabled));
    }

    [Fact]
    public void ContextMenu_UsesCatalogIconsAndKeepsSubmenuChildrenQuiet()
    {
        var selected = ContextMenuBuilder.Build(new ContextMenuRequest
        {
            SelectionCount = 1,
            SelectedIsArchive = true,
            ArchiveExtractFolderName = "pack",
            DualPaneEnabled = true,
            OtherPaneHasPath = true,
            HasClipboard = true,
        });

        var selectedFlat = Flatten(selected);
        Assert.Equal(ContextMenuIconCatalog.OpenFile, Assert.Single(selected, entry => entry.Id == "ctx-open").IconGlyph);
        Assert.Equal(ContextMenuIconCatalog.OpenWith, Assert.Single(selected, entry => entry.Id == "ctx-open-with").IconGlyph);
        Assert.Equal(ContextMenuIconCatalog.Preview, Assert.Single(selected, entry => entry.Id == "ctx-preview").IconGlyph);
        var sendTo = Assert.Single(selected, entry => entry.Id == "ctx-send-to-menu");
        var tools = Assert.Single(selected, entry => entry.Id == "ctx-more-actions-menu");
        Assert.Equal(ContextMenuIconCatalog.MoveToFolder, sendTo.IconGlyph);
        Assert.Equal(ContextMenuIconCatalog.GlyphFor("ctx-more-actions-menu"), tools.IconGlyph);
        Assert.Equal(ContextMenuIconCatalog.Package, Assert.Single(selected, entry => entry.Id == "ctx-archive-menu").IconGlyph);
        Assert.All(sendTo.Children, entry => Assert.True(string.IsNullOrWhiteSpace(entry.IconGlyph)));
        Assert.All(tools.Children.Where(entry => entry.Id != "ctx-delete-permanent"),
            entry => Assert.True(string.IsNullOrWhiteSpace(entry.IconGlyph)));

        var rename = Assert.Single(selected, entry => entry.Id == "ctx-rename");
        var advancedRename = Assert.Single(selectedFlat, entry => entry.Id == "ctx-advanced-rename");
        var copy = Assert.Single(selected, entry => entry.Id == "ctx-copy");
        var duplicates = Assert.Single(Flatten(ContextMenuBuilder.Build(new())), entry => entry.Id == "ctx-duplicates");
        Assert.NotEqual(rename.IconGlyph, advancedRename.IconGlyph);
        Assert.NotEqual(copy.IconGlyph, duplicates.IconGlyph);

        var archive = Assert.Single(selected, entry => entry.Id == "ctx-archive-menu");
        Assert.Equal(ContextMenuIconCatalog.Package, archive.IconGlyph);
        Assert.All(archive.Children, entry => Assert.True(string.IsNullOrWhiteSpace(entry.IconGlyph)));

        Assert.Equal(ContextMenuIconCatalog.Delete, Assert.Single(selected, entry => entry.Id == "ctx-delete-recycle").IconGlyph);
    }
    [Fact]
    public void ContextMenu_OpenWithBuildsApplicationSubmenu()
    {
        var apps = new[]
        {
            OpenWithApplication.FromPath(@"C:\Program Files\Microsoft VS Code\Code.exe", "Visual Studio Code", "favorite"),
            OpenWithApplication.FromPath(@"C:\Program Files\Notepad++\notepad++.exe", "Notepad++", "suggested"),
        };

        var selected = ContextMenuBuilder.Build(new ContextMenuRequest
        {
            SelectionCount = 1,
            AllSelectedAreFiles = true,
            SelectedExtension = ".txt",
            OpenWithApplications = apps,
        });

        var openWith = Assert.Single(selected, entry => entry.Id == "ctx-open-with");
        Assert.Equal("Open with", openWith.Label);
        Assert.Equal(ContextMenuIconCatalog.OpenWith, openWith.IconGlyph);

        var code = Assert.Single(openWith.Children, entry => entry.Id == "ctx-open-with-app-0");
        Assert.Equal("Visual Studio Code", code.Label);
        Assert.Equal(@"C:\Program Files\Microsoft VS Code\Code.exe", code.CommandParameter);
        Assert.Equal(ContextMenuIconCatalog.OpenWith, code.IconGlyph);
        Assert.Contains(openWith.Children, entry => entry.Kind == ContextMenuKind.Divider);

        var choose = Assert.Single(openWith.Children, entry => entry.Id == "ctx-open-with-choose");
        Assert.Equal("Choose another app...", choose.Label);
        Assert.Equal(ContextMenuIconCatalog.OpenWith, choose.IconGlyph);
    }
    [Fact]
    public void ContextMenu_CompareRequiresTwoFiles()
    {
        var oneFile = ContextMenuBuilder.Build(new ContextMenuRequest
        {
            SelectionCount = 1,
            AllSelectedAreFiles = true,
        });
        Assert.DoesNotContain(Flatten(oneFile), entry => entry.Id == "ctx-compare");

        var twoFiles = ContextMenuBuilder.Build(new ContextMenuRequest
        {
            SelectionCount = 2,
            AllSelectedAreFiles = true,
        });
        Assert.Contains(Flatten(twoFiles), entry => entry.Id == "ctx-compare");
    }

    [Fact]
    public void ContextMenu_FolderActionsForSingleDirectory()
    {
        var folder = ContextMenuBuilder.Build(new ContextMenuRequest
        {
            SelectionCount = 1,
            SelectedIsDirectory = true,
            SelectedDirectoryPath = @"C:\Users\test\Desktop",
            FolderSelectionCount = 1,
            HasClipboard = true,
        });

        var openTab = Assert.Single(folder, entry => entry.Id == "ctx-open-tab");
        var folderFlat = Flatten(folder);
        Assert.Equal("Ctrl+Enter", openTab.Shortcut);
        Assert.Equal(ContextMenuIconCatalog.NewTab, openTab.IconGlyph);
        Assert.Contains(folder, entry => entry.Id == "ctx-open-other-pane");
        Assert.Contains(folder, entry => entry.Id == "ctx-transfer-to");
        Assert.Contains(folderFlat, entry => entry.Id == "ctx-bookmark" && entry.Shortcut == "Ctrl+B" && !entry.Disabled);
        Assert.Contains(folderFlat, entry => entry.Id == "ctx-copy-path");
        var paste = Assert.Single(folder, entry => entry.Id == "ctx-paste");
        Assert.Equal("Paste into folder", paste.Label);
        var document = Assert.Single(folderFlat, entry => entry.Id == "ctx-paste-as-file");
        Assert.Equal(paste.CommandParameter, document.CommandParameter);
        Assert.Equal("Ctrl+Alt+V", document.Shortcut);
        Assert.Equal(@"C:\Users\test\Desktop", paste.CommandParameter);
        Assert.DoesNotContain(folderFlat, entry => entry.Id == "ctx-folder-metrics");
    }

    [Fact]
    public void ContextMenu_FolderMetricsRequiresMultipleFolders()
    {
        var oneFolder = ContextMenuBuilder.Build(new ContextMenuRequest
        {
            SelectionCount = 1,
            SelectedIsDirectory = true,
            HasFolderSelection = true,
            FolderSelectionCount = 1,
        });
        Assert.DoesNotContain(Flatten(oneFolder), entry => entry.Id == "ctx-folder-metrics");

        var twoFolders = ContextMenuBuilder.Build(new ContextMenuRequest
        {
            SelectionCount = 2,
            HasFolderSelection = true,
            FolderSelectionCount = 2,
        });
        Assert.Contains(Flatten(twoFolders), entry => entry.Id == "ctx-folder-metrics" && entry.Label == "Compare folder metrics" && !entry.Disabled);
    }

    [Fact]
    public void ContextMenu_RecycleBinShowsRestoreAndEmpty()
    {
        var menu = ContextMenuBuilder.Build(new ContextMenuRequest
        {
            InRecycleBin = true,
            SelectionCount = 1,
        });
        Assert.Contains(menu, entry => entry.Id == "ctx-restore");
        Assert.Contains(menu, entry => entry.Id == "ctx-empty-recycle-bin");
        Assert.Contains(menu, entry => entry.Id == "ctx-delete-permanent");
        Assert.DoesNotContain(menu, entry => entry.Id == "ctx-delete-recycle");
        Assert.DoesNotContain(menu, entry => entry.Id == "ctx-rename");
        Assert.Equal("Delete permanently", Assert.Single(menu, entry => entry.Id == "ctx-delete-permanent").Label);
    }
    [Fact]
    public void ContextMenu_EmptySelectionShowsBackgroundMenu()
    {
        var background = ContextMenuBuilder.Build(new ContextMenuRequest { HasClipboard = true });

        var newMenu = Assert.Single(background, entry => entry.Id == "overflow-new");
        Assert.Equal("New", newMenu.Label);
        Assert.Equal(newMenu, background[0]);
        Assert.Contains(newMenu.Children, child => child.Id == "new:folder" && child.Shortcut == "Ctrl+Shift+N");
        Assert.Contains(newMenu.Children, child => child.Id == "new:text");
        Assert.Contains(newMenu.Children, child => child.Id == "new:empty");
        Assert.Contains(newMenu.Children, child => child.Id == "new:shortcut" && child.Label == "Shortcut...");

        var paste = Assert.Single(background, entry => entry.Id == "ctx-paste");
        Assert.Equal("Paste", paste.Label);
        Assert.Null(paste.CommandParameter);

        var refresh = Assert.Single(background, entry => entry.Id == "ctx-refresh");
        Assert.Equal("Refresh", refresh.Label);
        Assert.Equal("F5", refresh.Shortcut);
        Assert.False(string.IsNullOrWhiteSpace(refresh.IconGlyph));
        Assert.Equal("refresh", CommandAliasCatalog.Normalize("ctx-refresh"));

        Assert.Contains(background, entry => entry.Id == "ctx-tools-menu");
        Assert.DoesNotContain(Flatten(background), entry => entry.Id == "ctx-copy");
        Assert.DoesNotContain(Flatten(background), entry => entry.Id == "ctx-rename");
        Assert.DoesNotContain(Flatten(background), entry => entry.Id == "ctx-info");

        var properties = Assert.Single(background, entry => entry.Id == "ctx-folder-info");
        Assert.Equal("Properties", properties.Label);
        Assert.Equal(properties, background[^1]);
        Assert.Equal(ContextMenuKind.Divider, background[^2].Kind);
        Assert.False(string.IsNullOrWhiteSpace(properties.IconGlyph));
        Assert.Equal("folder-properties", CommandAliasCatalog.Normalize("ctx-folder-info"));
        Assert.Equal("Current folder properties", AppCommandCatalog.Find("folder-properties")?.Label);
        Assert.Equal("Inspection", AppCommandCatalog.Find("folder-properties")?.Group);
    }

    [Fact]
    public void ContextMenu_SingleSelectionOffersCreateShortcut()
    {
        var single = ContextMenuBuilder.Build(new ContextMenuRequest { SelectionCount = 1, AllSelectedAreFiles = true });
        var organize = Assert.Single(single, entry => entry.Id == "ctx-organize-menu");
        var createShortcut = Assert.Single(organize.Children, entry => entry.Id == "ctx-create-shortcut");
        Assert.Equal("Create shortcut", createShortcut.Label);
        Assert.Equal(ContextMenuIconCatalog.Link, createShortcut.IconGlyph);
        Assert.Same(createShortcut, organize.Children[0]);

        var two = ContextMenuBuilder.Build(new ContextMenuRequest { SelectionCount = 2, AllSelectedAreFiles = true });
        Assert.DoesNotContain(Flatten(two), entry => entry.Id == "ctx-create-shortcut");

        var folder = ContextMenuBuilder.Build(new ContextMenuRequest { SelectionCount = 1, SelectedIsDirectory = true });
        Assert.Contains(Flatten(folder), entry => entry.Id == "ctx-create-shortcut");

        var recycleBin = ContextMenuBuilder.Build(new ContextMenuRequest { SelectionCount = 1, InRecycleBin = true });
        Assert.DoesNotContain(Flatten(recycleBin), entry => entry.Id == "ctx-create-shortcut");

        Assert.Equal("shortcut-for-selected", CommandAliasCatalog.Normalize("ctx-create-shortcut"));
        Assert.Equal("Create shortcut to selection", AppCommandCatalog.Find("shortcut-for-selected")?.Label);
        Assert.Equal("File", AppCommandCatalog.Find("shortcut-for-selected")?.Group);
    }

    [Fact]
    public void ContextMenu_BackgroundMenuKeepsTerminalInsideTools()
    {
        var background = ContextMenuBuilder.Build(new ContextMenuRequest());
        Assert.DoesNotContain(background, entry => entry.Id == "ctx-terminal");

        var tools = Assert.Single(background, entry => entry.Id == "ctx-tools-menu");
        Assert.Contains(tools.Children, child => child.Id == "ctx-terminal" && child.Label == "Open terminal here" && child.Shortcut == "Ctrl+`");
        Assert.Contains(tools.Children, child => child.Id == "ctx-powershell-admin");
    }

    [Fact]
    public void NewSubmenu_ChildrenCarryIcons()
    {
        var background = ContextMenuBuilder.Build(new ContextMenuRequest());
        var newMenu = Assert.Single(background, entry => entry.Id == "overflow-new");

        Assert.Equal(ContextMenuIconCatalog.NewFolder, newMenu.Children.Single(child => child.Id == "new:folder").IconGlyph);
        Assert.Equal(ContextMenuIconCatalog.Document, newMenu.Children.Single(child => child.Id == "new:text").IconGlyph);
        Assert.Equal(ContextMenuIconCatalog.Document, newMenu.Children.Single(child => child.Id == "new:empty").IconGlyph);
        Assert.Equal(ContextMenuIconCatalog.Link, newMenu.Children.Single(child => child.Id == "new:shortcut").IconGlyph);
    }

    [Fact]
    public void ContextMenu_EmptySelectionKeepsPasteAsFileWithoutAFileClipboard()
    {
        var background = ContextMenuBuilder.Build(new ContextMenuRequest());

        Assert.DoesNotContain(background, entry => entry.Id is "ctx-paste" or "ctx-paste-options-menu");
        Assert.False(Assert.Single(background, entry => entry.Id == "ctx-paste-as-file").Disabled);
        Assert.Contains(background, entry => entry.Id == "overflow-new");
        Assert.Contains(background, entry => entry.Id == "ctx-refresh");
    }

    [Fact]
    public void ContextMenu_SelectionDoesNotShowBackgroundItems()
    {
        var selected = ContextMenuBuilder.Build(new ContextMenuRequest
        {
            SelectionCount = 1,
            AllSelectedAreFiles = true,
        });

        Assert.DoesNotContain(Flatten(selected), entry => entry.Id == "overflow-new");
        Assert.DoesNotContain(Flatten(selected), entry => entry.Id == "ctx-refresh");
        Assert.DoesNotContain(Flatten(selected), entry => entry.Id == "ctx-folder-info");
    }

    [Fact]
    public void PaneMoreMenu_UsesPolishedLabelsAndSelectionGating()
    {
        var empty = ContextMenuBuilder.BuildPaneMoreMenu(new ContextMenuRequest());
        var emptyFlat = Flatten(empty);
        Assert.Contains(empty, entry => entry.Id == "ctx-toolbar-menu");
        Assert.Contains(emptyFlat, entry => entry.Id == "ctx-toggle-toolbar-labels");
        Assert.Contains(emptyFlat, entry => entry.Id == "ctx-customize-toolbar");
        Assert.DoesNotContain(empty, entry => entry.Id == "ctx-rename");
        Assert.DoesNotContain(emptyFlat, entry => entry.Id == "ctx-delete-menu");
        Assert.Contains(emptyFlat, entry => entry.Id == "ctx-cleanup");
        Assert.Contains(emptyFlat, entry => entry.Id == "ctx-terminal" && entry.Shortcut == "Ctrl+`");
        Assert.DoesNotContain(empty, entry => entry.Id == "ctx-close-dual-pane");
        Assert.DoesNotContain(empty, entry => entry.Kind == ContextMenuKind.Divider && empty.Last() == entry);

        var dualPane = ContextMenuBuilder.BuildPaneMoreMenu(new ContextMenuRequest
        {
            DualPaneEnabled = true,
        });
        Assert.Contains(dualPane, entry => entry.Id == "ctx-close-left-pane" && entry.Label == "Close left pane");
        Assert.Contains(dualPane, entry => entry.Id == "ctx-close-dual-pane" && entry.Label == "Close right pane" && entry.Shortcut == "F6");

        var rightMenu = ContextMenuBuilder.BuildPaneMoreMenu(new ContextMenuRequest
        {
            DualPaneEnabled = true,
            MenuPane = PaneId.Secondary,
        });
        Assert.DoesNotContain(rightMenu, entry => entry.Id == "ctx-close-left-pane");
        Assert.Contains(rightMenu, entry => entry.Id == "ctx-close-dual-pane");
    }

    [Fact]
    public void PaneMoreMenu_OffersToolbarLabelToggleAndCustomizeShortcut()
    {
        var iconOnly = ContextMenuBuilder.BuildPaneMoreMenu(new ContextMenuRequest
        {
            ToolbarDisplayMode = ToolbarActionCatalog.IconOnlyDisplayMode,
        });
        var iconOnlyToolbar = Assert.Single(iconOnly, entry => entry.Id == "ctx-toolbar-menu");

        Assert.Equal("Toolbar", iconOnlyToolbar.Label);
        Assert.Equal(ContextMenuIconCatalog.Settings, iconOnlyToolbar.IconGlyph);
        Assert.Contains(iconOnlyToolbar.Children, entry => entry.Id == "ctx-toggle-toolbar-labels" && entry.Label == "Show button labels");
        Assert.Contains(iconOnlyToolbar.Children, entry => entry.Id == "ctx-customize-toolbar" && entry.Label == "Customize toolbar...");

        var withLabels = ContextMenuBuilder.BuildPaneMoreMenu(new ContextMenuRequest
        {
            ToolbarDisplayMode = ToolbarActionCatalog.IconAndLabelDisplayMode,
        });
        var labeledToolbar = Assert.Single(withLabels, entry => entry.Id == "ctx-toolbar-menu");

        Assert.Contains(labeledToolbar.Children, entry => entry.Id == "ctx-toggle-toolbar-labels" && entry.Label == "Hide button labels");
    }
    [Fact]
    public void PaneMoreMenu_UsesPaneGlyphsFromCatalog()
    {
        var dualPane = ContextMenuBuilder.BuildPaneMoreMenu(new ContextMenuRequest
        {
            DualPaneEnabled = true,
        });

        Assert.Equal(ContextMenuIconCatalog.ClosePane, Assert.Single(dualPane, entry => entry.Id == "ctx-close-left-pane").IconGlyph);
        Assert.Equal(ContextMenuIconCatalog.ClosePane, Assert.Single(dualPane, entry => entry.Id == "ctx-close-dual-pane").IconGlyph);
    }
    [Fact]
    public void PaneMoreMenu_PrependsOverflowedToolbarCommands()
    {
        var overflowed = ContextMenuBuilder.BuildPaneMoreMenu(new ContextMenuRequest
        {
            ToolbarActionOrder = ["new", "dual-pane", "profiles", "view-options", "settings"],
            OverflowedToolbarIds =
            [
                ToolbarOverflowPlanner.New,
                ToolbarOverflowPlanner.DualPane,
                ToolbarOverflowPlanner.Profiles,
                ToolbarOverflowPlanner.ViewOptions,
                ToolbarOverflowPlanner.Settings,
            ],
        });

        var newMenu = overflowed[0];
        Assert.Equal("overflow-new", newMenu.Id);
        Assert.Equal("New", newMenu.Label);
        Assert.Contains(newMenu.Children, child => child.Id == "new:folder" && child.Shortcut == "Ctrl+Shift+N");
        Assert.Contains(newMenu.Children, child => child.Id == "new:text" && child.Label == "Text document" && child.Shortcut is null);
        Assert.Contains(newMenu.Children, child => child.Id == "new:empty" && child.Label == "Blank file...");
        Assert.Contains(newMenu.Children, child => child.Id == "new:shortcut" && child.Label == "Shortcut...");
        Assert.Equal("overflow-dual-pane", overflowed[1].Id);
        Assert.Equal("Open second pane", overflowed[1].Label);
        Assert.Equal("overflow-profiles", overflowed[2].Id);
        Assert.Equal("overflow-view", overflowed[3].Id);
        Assert.Equal("overflow-settings", overflowed[4].Id);
        Assert.Equal(ContextMenuIconCatalog.NewFolder, overflowed[0].IconGlyph);
        Assert.Equal(ContextMenuIconCatalog.OpenPane, overflowed[1].IconGlyph);
        Assert.Equal(ContextMenuIconCatalog.Switch, overflowed[2].IconGlyph);
        Assert.Equal(ContextMenuIconCatalog.ViewAll, overflowed[3].IconGlyph);
        Assert.Equal(ContextMenuIconCatalog.Settings, overflowed[4].IconGlyph);
        Assert.Contains(overflowed[2].Children, child => child.Id == "profile:save");
        Assert.Contains(overflowed[2].Children, child => child.Id == "profile:manage");
        Assert.Contains(overflowed[3].Children, child => child.Id == "view:details");
        Assert.Contains(overflowed, entry => entry.Id == "overflow-tools-menu");
        Assert.DoesNotContain(overflowed, entry => entry.Id == "ctx-close-dual-pane");

        var dualOpen = ContextMenuBuilder.BuildPaneMoreMenu(new ContextMenuRequest
        {
            DualPaneEnabled = true,
            OverflowedToolbarIds = [ToolbarOverflowPlanner.DualPane],
        });
        Assert.DoesNotContain(dualOpen, entry => entry.Id == "overflow-dual-pane");
        Assert.Contains(dualOpen, entry => entry.Id == "ctx-close-dual-pane");
    }

    [Fact]
    public void PaneMoreMenu_PrependsCustomOverflowedToolbarCommandsInLayoutOrder()
    {
        var overflowed = ContextMenuBuilder.BuildPaneMoreMenu(new ContextMenuRequest
        {
            OverflowedToolbarIds = ["copy", "terminal", ToolbarOverflowPlanner.Settings],
            ToolbarActionOrder = ["terminal", "copy", ToolbarOverflowPlanner.Settings],
        });

        Assert.Equal("overflow-terminal", overflowed[0].Id);
        Assert.Equal("Open terminal", overflowed[0].Label);
        Assert.Equal("Ctrl+`", overflowed[0].Shortcut);
        Assert.Equal("overflow-copy", overflowed[1].Id);
        Assert.Equal("Copy", overflowed[1].Label);
        Assert.Equal("Ctrl+C", overflowed[1].Shortcut);
        Assert.Equal("overflow-settings", overflowed[2].Id);
    }

    [Fact]
    public void PaneMoreMenu_OverflowedCrossPaneCommandsNameDestination()
    {
        var overflowed = ContextMenuBuilder.BuildPaneMoreMenu(new ContextMenuRequest
        {
            DualPaneEnabled = true,
            MenuPane = PaneId.Primary,
            OtherPaneHasPath = true,
            OtherPanePath = @"D:\Sorted",
            OverflowedToolbarIds = ["copy-to-pane", "move-to-pane"],
            ToolbarActionOrder = ["copy-to-pane", "move-to-pane"],
        });

        Assert.Contains(overflowed, entry => entry.Id == "overflow-copy-to-pane" && entry.Label == @"Copy to right pane: D:\Sorted");
        Assert.Contains(overflowed, entry => entry.Id == "overflow-move-to-pane" && entry.Label == @"Move to right pane: D:\Sorted");
    }

    /// <summary>
    /// "Unpack folder here" is offered when every selected item is a folder, and says how many it unpacks.
    /// Inside an archive only one folder can be unpacked at a time.
    /// </summary>
    [Theory]
    [InlineData(1, false, false, "Unpack folder here")]
    [InlineData(2, false, false, "Unpack 2 folders here")]
    [InlineData(12, false, false, "Unpack 12 folders here")]
    [InlineData(1, true, false, "Unpack folder here")]
    [InlineData(2, true, true, "Unpack 2 folders here")]
    public void Unpack_IsOfferedForAnyNumberOfFolders(int folders, bool insideArchive, bool disabled, string label)
    {
        var request = new ContextMenuRequest
        {
            SelectionCount = folders,
            FolderSelectionCount = folders,
            HasFolderSelection = true,
            SelectedIsDirectory = folders == 1,
            SelectionInsideArchive = insideArchive,
        };
        var unpack = Assert.Single(Flatten(ContextMenuBuilder.BuildAll(request)), entry => entry.Id == "ctx-unpack");
        Assert.Equal(disabled, unpack.Disabled);
        Assert.Equal(label, unpack.Label);
        Assert.Equal(!disabled, Flatten(ContextMenuBuilder.Build(request)).Any(entry => entry.Id == "ctx-unpack"));
    }

    /// <summary>Folders from a search can lie in different places; they are unpacked only from one place.</summary>
    [Fact]
    public void Unpack_IsNotOfferedForFoldersInDifferentPlaces()
    {
        var menu = ContextMenuBuilder.Build(new ContextMenuRequest
        {
            SelectionCount = 3,
            FolderSelectionCount = 3,
            HasFolderSelection = true,
            SelectionInSeveralFolders = true,
        });

        Assert.DoesNotContain(Flatten(menu), entry => entry.Id == "ctx-unpack");
    }

    /// <summary>With nothing selected the menu is the one of the empty part of a pane, which has no such entry.</summary>
    [Fact]
    public void Unpack_IsNotOfferedWithNothingSelected()
    {
        var menu = ContextMenuBuilder.Build(new ContextMenuRequest());

        Assert.DoesNotContain(Flatten(menu), entry => entry.Id == "ctx-unpack");
    }

    [Fact]
    public void Menu_OffersGoToTargetOnlyForOneLinkThatIsNotAMountedDrive()
    {
        static bool Offered(ContextMenuRequest request) =>
            ContextMenuBuilder.Build(request).Any(entry => entry.Id == "ctx-go-to-target");

        Assert.True(Offered(new ContextMenuRequest { SelectionCount = 1, SelectedIsDirectory = true, SelectedLinkKind = "junction", SelectedLinkState = "ok" }));
        Assert.True(Offered(new ContextMenuRequest { SelectionCount = 1, AllSelectedAreFiles = true, SelectedLinkKind = "symbolic-file", SelectedLinkState = "broken" }));
        Assert.False(Offered(new ContextMenuRequest { SelectionCount = 1, SelectedIsDirectory = true, SelectedLinkKind = "mount-point" }));
        Assert.False(Offered(new ContextMenuRequest { SelectionCount = 1, AllSelectedAreFiles = true }));
        Assert.False(Offered(new ContextMenuRequest { SelectionCount = 2, SelectedLinkKind = "junction" }));

        var entries = ContextMenuBuilder.Build(new ContextMenuRequest { SelectionCount = 1, SelectedIsDirectory = true, SelectedLinkKind = "junction" });
        var ids = entries.Select(entry => entry.Id).ToList();
        Assert.Equal(ids.IndexOf("ctx-open-other-pane") + 1, ids.IndexOf("ctx-go-to-target"));
        Assert.Equal("Go to link target", entries.Single(entry => entry.Id == "ctx-go-to-target").Label);
    }

    [Fact]
    public void Menu_OffersPasteAsAfterPaste_InBothMenus()
    {
        foreach (var request in new[]
        {
            new ContextMenuRequest { SelectionCount = 1, AllSelectedAreFiles = true, HasClipboard = true, ClipboardIsCopy = true },
            new ContextMenuRequest { SelectionCount = 0, HasClipboard = true, ClipboardIsCopy = true },
        })
        {
            var entries = ContextMenuBuilder.Build(request);
            var ids = entries.Select(entry => entry.Id).ToList();
            var selection = request.SelectionCount > 0;
            var pasteAs = entries[ids.IndexOf("ctx-paste") + 1];
            Assert.Equal(selection ? "Clipboard" : "Paste as", pasteAs.Label);
            Assert.Contains(pasteAs.Children, child => child.Id == "ctx-paste-as-file");
            var links = pasteAs.Children.TakeLast(3);
            Assert.Equal(
                ["ctx-paste-as-hard-link", "ctx-paste-as-symbolic-link", "ctx-paste-as-junction"],
                links.Select(child => child.Id));
            Assert.Equal(selection
                ? new[] { "Paste as hard link", "Paste as symbolic link", "Paste as junction" }
                : ["Hard link", "Symbolic link", "Junction"], links.Select(child => child.Label));
        }

        Assert.DoesNotContain(ContextMenuBuilder.Build(new ContextMenuRequest { SelectionCount = 0 }), entry => entry.Id == "ctx-paste-as");

        // Into the one folder selected, as Paste into folder does.
        var intoFolder = ContextMenuBuilder.Build(new ContextMenuRequest { SelectionCount = 1, SelectedIsDirectory = true, SelectedDirectoryPath = @"C:\Work\Sub", HasClipboard = true, ClipboardIsCopy = true });
        var pastes = intoFolder.Single(entry => entry.Id == "ctx-clipboard-menu").Children
            .Where(entry => entry.Id.StartsWith("ctx-paste-as-", StringComparison.Ordinal)).ToList();
        Assert.Equal(4, pastes.Count);
        Assert.All(pastes, child => Assert.Equal(@"C:\Work\Sub", child.CommandParameter));
    }

    [Fact]
    public void Menu_PasteAsItemsCarryTheirReason_AndVisibleEntriesKeepsIt()
    {
        var entries = ContextMenuBuilder.Build(new ContextMenuRequest
        {
            SelectionCount = 0,
            HasClipboard = true,
            ClipboardIsCopy = true,
            PasteAsHardLinkReason = "Hard links are for files",
            PasteAsJunctionReason = null,
        });

        var children = entries.Single(entry => entry.Id == "ctx-paste-options-menu").Children;
        Assert.Equal("Hard links are for files", children.Single(child => child.Id == "ctx-paste-as-hard-link").UnavailableReason);
        Assert.Null(children.Single(child => child.Id == "ctx-paste-as-junction").UnavailableReason);
        Assert.All(children, child => Assert.False(child.Disabled, "dimmed with a reason, not greyed out, so the reason can show"));
    }

    private static IReadOnlyList<ContextMenuEntry> Flatten(IReadOnlyList<ContextMenuEntry> entries)
    {
        var result = new List<ContextMenuEntry>();
        foreach (var entry in entries)
        {
            result.Add(entry);
            result.AddRange(Flatten(entry.Children));
        }

        return result;
    }

    private static ContextMenuRequest PluginRequest(string when, int selectionCount = 1) => new()
    {
        SelectionCount = selectionCount,
        PluginMenus =
        [
            new PluginContextMenuGroup("com.a", "Alpha", [new PluginContextMenuItem("plugin:com.a:run", "Run", when)]),
        ],
    };

    [Fact]
    public void Build_AppendsPluginGroupsAfterTheToolGroups()
    {
        // Core has no Git group since phase 4: the Git plugin's group is one of the plugin groups.
        foreach (var count in new[] { 1, 0 })
        {
            var menu = ContextMenuBuilder.Build(PluginRequest("", count)).ToList();
            Assert.DoesNotContain(Flatten(menu), entry => entry.Id.StartsWith("ctx-git-", StringComparison.Ordinal));
            var plugin = menu.FindIndex(entry => entry.Id == "ctx-plugin-menu:com.a");
            var tools = menu.FindIndex(entry => entry.Id == (count == 1 ? "ctx-more-actions-menu" : "ctx-tools-menu"));
            Assert.True(tools >= 0 && plugin > tools);
            Assert.Equal(ContextMenuKind.Divider, menu[plugin + 1].Kind);
            Assert.Equal(count == 1 ? "ctx-info" : "ctx-folder-info", menu[plugin + 2].Id);
            var group = menu[plugin];
            Assert.Equal("Alpha", group.Label);
            Assert.Equal("plugin:com.a:run", Assert.Single(group.Children).Id);
        }
    }

    [Fact]
    public void Build_HidesPluginItemWhenFalse_AndGroupWhenEmpty()
    {
        var hidden = ContextMenuBuilder.Build(PluginRequest("selectionCount > 3"));
        Assert.DoesNotContain(Flatten(hidden), entry => entry.Id == "ctx-plugin-menu:com.a" || entry.Id == "plugin:com.a:run");

        var mixed = ContextMenuBuilder.Build(new ContextMenuRequest
        {
            SelectionCount = 1,
            PluginMenus =
            [
                new PluginContextMenuGroup("com.a", "Alpha",
                [
                    new PluginContextMenuItem("plugin:com.a:one", "One", "selectionCount > 3"),
                    new PluginContextMenuItem("plugin:com.a:two", "Two", ""),
                ]),
            ],
        });
        var group = Assert.Single(mixed, entry => entry.Id == "ctx-plugin-menu:com.a");
        Assert.Equal("plugin:com.a:two", Assert.Single(group.Children).Id);

        Assert.DoesNotContain(ContextMenuBuilder.Build(new ContextMenuRequest { SelectionCount = 1 }),
            entry => entry.Id.StartsWith("ctx-plugin-menu:", StringComparison.Ordinal));
    }
}
