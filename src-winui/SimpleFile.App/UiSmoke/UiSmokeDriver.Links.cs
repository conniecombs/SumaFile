#if DEBUG
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    /// <summary>
    /// Links through the window's own Paste as and the real file service, with a hard link and a junction only (a
    /// symbolic link needs a right a developer's PC may not have): copy a file and a folder, Paste as hard link (the
    /// folder is reported, the file linked) and Paste as junction (the file reported, the folder linked); the rows show
    /// the kinds and the Link column; Go to link target opens the junction's folder; the file has two names; the Create
    /// link dialog opens and closes; Undo removes both links and leaves what they point to. No junction is left behind.
    /// </summary>
    private async Task SmokeLinksAsync(ExplorerWorkspace workspace, string root, List<object> results)
    {
        var place = Path.Combine(root, "links");
        var data = Path.Combine(place, "data");
        var file = Path.Combine(place, "a.txt");
        var into = Path.Combine(place, "out");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(into);
        await File.WriteAllTextAsync(Path.Combine(data, "inside.txt"), "inside");
        await File.WriteAllTextAsync(file, "a");
        var junction = Path.Combine(into, "data");
        var hardLink = Path.Combine(into, "a.txt");
        try
        {
            // SumaFile's own clipboard, which knows which items are folders; not synced, so the Windows clipboard
            // of the machine running the smoke has no say.
            workspace.Clipboard.SetCopy([file, data], systemSynced: false, folders: [false, true]);

            var hard = _files.PasteAsLinksFromClipboard("hard", into);
            SmokeCloseDialog(await SmokeOpenDialogAsync(_window.Content.XamlRoot!, "1 link was not made"));
            await hard;
            var links = await workspace.FileOps!.GetLinkInfoAsync(file);
            SmokeAssert(links?.NameCount == 2, $"The file has {links?.NameCount} names after Paste as hard link");
            SmokeAssert(File.ReadAllText(hardLink) == "a", "The hard link does not read the file");

            var junctions = _files.PasteAsLinksFromClipboard("junction", into);
            SmokeCloseDialog(await SmokeOpenDialogAsync(_window.Content.XamlRoot!, "1 link was not made"));
            await junctions;
            SmokeAssert(File.Exists(Path.Combine(junction, "inside.txt")), "The junction does not show its folder");
            SmokeAssert(workspace.Clipboard.HasItems, "Paste as cleared the clipboard");

            await workspace.NavigatePaneAsync(PaneId.Primary, into);
            var rows = workspace.VisibleEntriesFor(PaneId.Primary);
            var listedJunction = rows.Single(entry => entry.Name == "data");
            var listedFile = rows.Single(entry => entry.Name == "a.txt");
            SmokeAssert(listedJunction.LinkKind == "junction" && listedJunction.LinkState == "ok",
                $"The junction is listed as {listedJunction.LinkKind}/{listedJunction.LinkState}");
            SmokeAssert(listedFile.LinkKind is null, "A hard link is listed as a link");
            // Change one displayed property at a time. An unrelated change must not mask a missed refresh.
            var original = FileRow.From(listedJunction);
            SmokeAssert(_panes.SameFileRow(original, FileRow.From(listedJunction)), "An unchanged junction was redrawn.");
            void CheckRefresh(string field, Action<FileRow> change)
            {
                var changed = FileRow.From(listedJunction);
                change(changed);
                SmokeAssert(!_panes.SameFileRow(original, changed), $"A change to {field} would leave a stale link row.");
            }
            CheckRefresh(nameof(FileRow.LinkKind), row => row.LinkKind = "symbolic-directory");
            CheckRefresh(nameof(FileRow.LinkState), row => row.LinkState = "broken");
            CheckRefresh(nameof(FileRow.LinkText), row => row.LinkText = "Changed target");
            CheckRefresh(nameof(FileRow.LinkBadge), row => row.LinkBadge = "!");
            SmokeAssert(LinkPresentation.ColumnText(listedJunction).StartsWith("Junction to ", StringComparison.Ordinal),
                "The Link column says " + LinkPresentation.ColumnText(listedJunction));
            await SmokeCaptureAsync(_layout.RootGrid, Path.Combine(root, "links-polish.png"));

            var said = await workspace.GoToLinkTargetAsync(PaneId.Primary, junction);
            SmokeAssert(PathRules.PathsEqual(workspace.Pane(PaneId.Primary).Path, data), $"Go to link target opened {workspace.Pane(PaneId.Primary).Path}: {said}");

            var creating = _files.FileOperationDialogs.PromptAndCreateLinkAsync(PaneId.Primary, file);
            var dialog = await SmokeOpenDialogAsync(_window.Content.XamlRoot!, "Create link");
            SmokeCloseDialog(dialog);
            await creating;

            SmokeAssert(workspace.Undo.NextUndoDescription == "Create link", $"The Undo step is '{workspace.Undo.NextUndoDescription}'");
            await workspace.Undo.UndoAsync();
            await workspace.Undo.UndoAsync();
            SmokeAssert(!Directory.Exists(junction) && !File.Exists(hardLink), "Undo left a link behind");
            SmokeAssert(File.ReadAllText(Path.Combine(data, "inside.txt")) == "inside" && File.ReadAllText(file) == "a",
                "Undo of a link touched what it pointed to");
        }
        finally
        {
            // A reparse point left in the run folder keeps the whole folder: remove the junction as a link.
            if (new DirectoryInfo(junction) is { Exists: true, LinkTarget: not null })
            {
                Directory.Delete(junction);
            }
        }

        results.Add(new { scenario = "links", passed = true });
    }
}
#endif
