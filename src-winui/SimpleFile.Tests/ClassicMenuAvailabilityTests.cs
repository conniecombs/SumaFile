using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class ClassicMenuAvailabilityTests
{
    private static Func<string, bool> Capture(ContextMenuRequest scope) =>
        ClassicMenuAvailability.Create(scope, canUndo: false, canRedo: false);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ActiveArchiveRestrictsFolderActionsRegardlessOfSelection(int selected)
    {
        Assert.True(ArchivePaths.IsArchiveMenuPath(@"\\host\share\files.zip\nested", true));
        Assert.False(ArchivePaths.IsArchiveMenuPath(@"\\host\share\ordinary", true));
        var run = Capture(new() { SelectionInsideArchive = true, SelectionCount = selected, AllSelectedAreFiles = selected == 1 });
        foreach (var id in new[] { "checksums", "paste-as-file", "export-file-list", "edit-metadata" })
            Assert.False(run(id), id);
    }

    [Fact]
    public void EmptySelectionLeavesGlobalToolsAndTextPasteAvailable()
    {
        var run = ClassicMenuAvailability.Create(new(), canUndo: true, canRedo: false);
        Assert.True(run("undo"));
        Assert.False(run("redo"));
        foreach (var id in new[] { "copy", "paste", "paste-as-hard-link", "rename", "properties", "view-file",
            "collect-selection", "create-archive", "pane-divider-left", "windows-menu" })
            Assert.False(run(id), id);
        // The file clipboard flag says nothing about text and bitmap payloads.
        foreach (var id in new[] { "paste-as-file", "checksums", "file-parts", "new-folder", "sync-folders",
            "link-panes", "settings", "folder-properties", "workflows", "bookmark-folder" })
            Assert.True(run(id), id);
        var refreshed = ClassicMenuAvailability.Create(new(), canUndo: false, canRedo: true);
        Assert.False(refreshed("undo"));
        Assert.True(refreshed("redo"));
    }

    [Fact]
    public void HiddenParentsAndExplanatoryLinkItemsCannotAuthorizePaste()
    {
        var copied = Capture(new()
        {
            HasClipboard = true, PasteAsHardLinkReason = "Folders", PasteAsJunctionReason = "Unsupported volume",
        });
        Assert.True(copied("paste"));
        Assert.True(copied("paste-as-symbolic-link"));
        Assert.False(copied("paste-as-hard-link"));
        Assert.False(copied("paste-as-junction"));
        var cut = Capture(new() { HasClipboard = true, ClipboardIsCopy = false });
        Assert.True(cut("paste"));
        foreach (var id in new[] { "paste-as-hard-link", "paste-as-symbolic-link", "paste-as-junction" })
        {
            Assert.False(cut(id));
            Assert.False(Capture(new() { SelectionCount = 1 })(id));
        }
    }

    [Fact]
    public void RecycleBinUsesItsOwnRestoreCopyAndPermanentDeleteRules()
    {
        var run = Capture(new() { SelectionCount = 1, HasClipboard = true, InRecycleBin = true, WindowsMenuAvailable = true });
        foreach (var id in new[] { "restore-selected", "copy", "copy-path", "properties", "delete-permanent", "empty-recycle-bin" })
            Assert.True(run(id), id);
        foreach (var id in new[] { "paste", "paste-as-file", "cut", "rename", "delete", "new-folder", "new-file",
            "create-link", "new-shortcut", "create-archive", "windows-menu", "export-file-list" })
            Assert.False(run(id), id);
        Assert.False(Capture(new() { InRecycleBin = true })("restore-selected"));
    }

    [Fact]
    public void SelectionControlsFolderAndArchiveTargets()
    {
        var folder = Capture(new() { SelectionCount = 1, SelectedIsDirectory = true, FolderSelectionCount = 1 });
        Assert.True(folder("open-selected-tab"));
        Assert.True(folder("open-other-pane"));
        Assert.True(folder("bookmark-selected-folder"));
        Assert.False(folder("folder-metrics"));
        Assert.False(folder("view-file"));

        var archive = Capture(new() { SelectionCount = 1, SelectedIsArchive = true, InCollection = true });
        Assert.True(archive("view-archive"));
        Assert.True(archive("view-file"));
        Assert.True(archive("remove-from-collection"));
        Assert.False(archive("open-selected-tab"));
        var inside = Capture(new() { SelectionCount = 2, FolderSelectionCount = 2, SelectionInsideArchive = true });
        Assert.True(inside("folder-metrics"));
        Assert.False(inside("rename"));
        Assert.False(inside("edit-metadata"));
        Assert.False(inside("transfer-to"));
        Assert.False(inside("view-archive"));
        Assert.False(inside("remove-from-collection"));
    }

    [Fact]
    public void LinkTargetsAndInspectionUseOnlyCapturedFacts()
    {
        Assert.False(Capture(new() { SelectionCount = 1, SelectedLinkKind = "mount-point" })("go-to-link-target"));
        Assert.False(Capture(new() { SelectionCount = 1, SelectedLinkKind = "symbolic-file", SelectedLinkState = "broken" })("go-to-link-target"));
        var link = Capture(new() { SelectionCount = 1, SelectedLinkKind = "symbolic-file", SelectedLinkState = "not-checked" });
        Assert.True(link("go-to-link-target"));
        Assert.False(link("view-file"));
    }

    [Fact]
    public void CompareSupportsBothTwoFilesAndOneFileInEachPane()
    {
        Assert.True(Capture(new() { SelectionCount = 2, AllSelectedAreFiles = true })("compare-files"));
        Assert.False(Capture(new() { SelectionCount = 2, FolderSelectionCount = 1 })("compare-files"));
        Assert.False(Capture(new() { SelectionCount = 1, AllSelectedAreFiles = true })("compare-files"));
        var paired = Capture(new()
        {
            SelectionCount = 1, AllSelectedAreFiles = true, DualPaneEnabled = true, OtherPaneHasSelectedFile = true,
        });
        Assert.True(paired("compare-files"));
        Assert.True(paired("pane-divider-right"));
    }

    [Theory]
    [InlineData(false, false, true, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, true, true)]
    public void TransferEligibilityCombinesTheActualPaneAndProviderPlacement(bool dual, bool other, bool copy, bool move)
    {
        var scope = new ContextMenuRequest
        {
            SelectionCount = 1, ConnectionName = "Server", DualPaneEnabled = dual, OtherPaneHasPath = other,
        };
        var run = Capture(scope);
        var menus = ClassicMenuCatalog.Build(AppCommandCatalog.BuiltIn, scope, (id, _) => run(id));
        var actions = menus.SelectMany(m => m.Groups).SelectMany(g => g.Items).ToDictionary(i => i.Id);
        Assert.Equal(copy, actions["copy-to-pane"].Enabled);
        Assert.Equal(move, actions["move-to-pane"].Enabled);
        Assert.Equal(move, actions["compare-to-pane"].Enabled);
    }

    [Fact]
    public void DynamicCommandsAreIndependentOfRightClickPlacementAndItsWorkflowLimit()
    {
        var selection = new Workflow { Input = WorkflowInput.Selection };
        var folders = Enumerable.Range(0, 25).Select(_ => new Workflow { Input = WorkflowInput.CurrentFolder }).ToArray();
        var run = Capture(new()
        {
            Workflows = [selection, .. folders],
            PluginMenus = [new("example.files", "Files", [new("plugin:example.files:show", "Show", "singleFile")])],
        });
        Assert.False(run(selection.CommandId));
        Assert.True(run(folders[^1].CommandId));
        Assert.False(run(Workflow.CommandPrefix + Guid.NewGuid().ToString("N")));
        Assert.True(run("plugin:example.files:show"));
        Assert.True(Capture(new() { SelectionCount = 1, Workflows = [selection] })(selection.CommandId));
        Assert.False(Capture(new() { InRecycleBin = true, Workflows = folders })(folders[0].CommandId));
    }
}
