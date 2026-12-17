#if DEBUG
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeFlatViewAsync(string root, List<object> results)
    {
        var workspace = _session.Workspace!;
        var search = _searchUi.Search!;
        var folder = Directory.CreateDirectory(Path.Combine(root, "Publication")).FullName;
        var drafts = Directory.CreateDirectory(Path.Combine(folder, "Drafts")).FullName;
        var final = Directory.CreateDirectory(Path.Combine(folder, "Final")).FullName;
        await Task.Run(() =>
        {
            for (int i = 1; i <= 320; i++)
            {
                File.WriteAllBytes(Path.Combine(drafts, $"Page {i:D3}.txt"), new byte[i]);
                File.WriteAllBytes(Path.Combine(final, $"Page {i:D3}.txt"), new byte[1000 + i]);
            }
        });

        await workspace.NavigatePaneAsync(PaneId.Primary, folder);
        workspace.SetFileListView(PaneId.Primary, "details");
        workspace.SetColumnVisible(PaneId.Primary, "size", true);
        workspace.SetColumnVisible(PaneId.Primary, "parent", false);
        workspace.SetColumnVisible(PaneId.Primary, "path", false);
        _session.SyncFromWorkspace();
        await SmokeWaitAsync(() => _panes.PrimaryFiles.Count == 2, "unflattened folder");
        var saved = workspace.Primary.SortBy;
        await _commands.RunAppCommandAsync("flat-view");
        await SmokeWaitAsync(() => search is { CanCancel: false, ResultCount: 640 }
            && _panes.PrimaryDetailsFileList.ItemCount == 640, "all nested files");
        SmokeAssert(_panes.PrimaryFiles.Count <= VirtualSearchRows.SampleSize && search.SourceCount == 642,
            "Flat view must use virtual rows and remember folders.");
        Button SizeHeader() => SmokeDescendants<Button>(_panes.PrimaryColumnHeader)
            .First(button => button.Content is string name && name.StartsWith("Size", StringComparison.Ordinal));
        SmokeInvoke(SizeHeader());
        await SmokeWaitAsync(() => search.Projection.Sort == "size" && search.Results[0].Size == 1, "flat size order");
        SmokeInvoke(SizeHeader());
        await SmokeWaitAsync(() => search.Results[0].Size == 1320, "descending flat size");
        var bar = _panes.PrimaryPane.ContextBar;
        // Sort before the typing delay expires. Neither action may replace
        // the other with an older value from the previous projection.
        bar.ProjectionBox.Text = "Page 32?.txt";
        SmokeInvoke(SizeHeader());
        await SmokeWaitAsync(() => search.ResultCount == 2 && search.Projection is
            { Sort: "size", Ascending: true, Filter: "Page 32?.txt" }, "sort while filtering");
        SmokeInvoke(SizeHeader());
        await SmokeWaitAsync(() => !search.Projection.Ascending && search.ResultCount == 2, "reverse filtered order");
        await SmokeWaitAsync(() => _panes.PrimaryDetailsFileList.ItemCount == 2 && search.ResultCount == 2, "filter identical file names");
        SmokeAssert(search.Results[0].Path == Path.Combine(final, "Page 320.txt") && search.Results[1].Path == Path.Combine(drafts, "Page 320.txt")
            && _panes.PrimaryFiles[0].ParentText == final && _panes.PrimaryFiles[1].ParentText == drafts
            && _panes.PrimaryFiles[0].ColumnText("parent").StartsWith("Final", StringComparison.Ordinal)
            && _panes.PrimaryFiles[1].ColumnText("parent").StartsWith("Drafts", StringComparison.Ordinal),
            "The same name in two folders must keep distinct paths.");
        await Task.Delay(200);
        await SmokeCaptureAsync(_panes.PrimaryPaneRoot, Path.Combine(root, "flat-view.png"));
        bar.ProjectionBox.Text = "size:>1XB";
        var notice = (TextBlock)bar.FindName("CoverageText");
        await SmokeWaitAsync(() => search.ResultCount == 0 && SmokeShown(notice, _layout.RootGrid) &&
            notice.Text.Contains("size range"), "invalid filter feedback");
        bar.ProjectionBox.Text = "";
        bar.KindPicker.SelectedIndex = (int)ResultKind.Folders;
        await SmokeWaitAsync(() => search.Results.Count == 2 && search.Results.All(row => row.IsDir), "flat folders");
        SmokeAssert(notice.Visibility == Microsoft.UI.Xaml.Visibility.Collapsed, "The corrected filter kept the old warning.");
        SmokeInvoke(bar.ReturnButton);
        await SmokeWaitAsync(() => !search.IsActive && _panes.PrimaryFiles.Count == 2 && _panes.PrimaryFiles.All(row => row.IsDir && !row.IsResult),
            "return from flat view");
        SmokeAssert(workspace.Primary.Path == folder && workspace.Primary.SortBy == saved && !workspace.PrimaryColumns.IsVisible("parent"),
            "Flat results changed the underlying folder layout.");
        results.Add(new { scenario = "flat-view", files = 640, folders = 2, sorted = true, duplicateNames = 320, back = true });
    }
}
#endif
