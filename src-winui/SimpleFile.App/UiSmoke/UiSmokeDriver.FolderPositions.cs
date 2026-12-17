#if DEBUG
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeFolderPositionsAsync(string root, List<object> results)
    {
        const PaneId pane = PaneId.Primary;
        var workspace = _session.Workspace!;
        var folder = Directory.CreateDirectory(Path.Combine(root, "remember")).FullName;
        var child = Directory.CreateDirectory(Path.Combine(folder, "child")).FullName;
        var files = Enumerable.Range(0, 200).Select(i => Path.Combine(folder, $"photo-{i:000}.txt")).ToArray();
        await Task.Run(() =>
        {
            foreach (var file in files) File.WriteAllText(file, "original");
        });
        ListViewBase List() => _panes.MarqueeParts(pane).List;
        string[] Selected() => _selection.ActiveSelectedRows.Select(row => row.Path).Order(StringComparer.Ordinal).ToArray();
        async Task ReadyAsync(string label, int count)
        {
            await SmokeWaitWithinAsync(() => Task.FromResult(workspace.Primary.HasCompleteSnapshot &&
                workspace.Primary.Visit is not null && ReferenceEquals(_panes.LeftVisit, workspace.Primary.Visit) &&
                !_panes.RestoringLeftFolder && List().Items.Count == count),
                TimeSpan.FromSeconds(8), () => $"{label} got {List().Items.Count} items in {workspace.Primary.Path}");
            await Task.Delay(150);
        }
        await workspace.NavigatePaneAsync(pane, folder);
        await ReadyAsync("initial folder", files.Length + 1);
        workspace.SetFileListView(pane, "list");
        _session.SyncFromWorkspace();
        await SmokeWaitAsync(() => List() == _panes.PrimaryFileList && _panes.FirstFileIndex(List()) >= 0, "list for history");
        var original = workspace.Primary.ActiveTabId!;
        var wanted = new[] { files[104], files[105], files[106] };
        var start = _panes.PrimaryFiles.IndexOf(_panes.PrimaryFiles.Single(row => row.Path == wanted[0]));
        List().SelectRange(new Microsoft.UI.Xaml.Data.ItemIndexRange(start, 3));
        List().ScrollIntoView(List().Items[90], ScrollIntoViewAlignment.Leading);
        await SmokeWaitAsync(() => Selected().SequenceEqual(wanted) && Math.Abs(_panes.FirstFileIndex(List()) - 90) < 2,
            "history selection and position");
        await Task.Delay(120);
        var anchor = ((FileRow)List().Items[_panes.FirstFileIndex(List())]).Path;

        await workspace.NavigatePaneAsync(pane, child);
        await ReadyAsync("child", 0);
        await File.WriteAllTextAsync(Path.Combine(folder, "before.txt"), "move the other rows down");
        await workspace.GoBackAsync();
        await ReadyAsync("back from child", files.Length + 2);
        var restoredTop = _panes.FirstFileIndex(List());
        var target = _panes.PrimaryFiles.IndexOf(_panes.PrimaryFiles.Single(row => row.Path == anchor));
        SmokeAssert(Selected().SequenceEqual(wanted) && Math.Abs(restoredTop - target) <= 1,
            $"Back selected {Selected().Length} rows at {restoredTop} instead of {target}.");
        await workspace.GoForwardAsync();
        await ReadyAsync("forward to child", 0);
        await workspace.GoUpAsync();
        await ReadyAsync("parent of child", files.Length + 2);
        SmokeAssert(Selected() is [var current] && current == child, "Up did not reveal the folder just left.");

        await workspace.OpenNewTabAsync(pane, folder);
        await ReadyAsync("same folder in another tab", files.Length + 2);
        SmokeAssert(Selected().Length == 0, "A new tab inherited another tab's selection.");
        var other = workspace.Primary.ActiveTabId!;
        workspace.SetFileListView(pane, "details");
        _session.SyncFromWorkspace();
        await SmokeWaitAsync(() => _panes.MarqueeDetails(pane) is not null, "Details for tab switch");
        _panes.PrimaryDetailsFileList.SelectRows(_panes.PrimaryFiles.Where(row => wanted.Contains(row.Path)).ToHashSet());
        await SmokeWaitAsync(() => Selected().SequenceEqual(wanted), "second tab selection");
        await workspace.SwitchToTabAsync(original, pane);
        await ReadyAsync("first of two tabs", files.Length + 2);
        SmokeAssert(Selected() is [var parent] && parent == child, "Two tabs in one folder shared their selection.");
        await File.AppendAllTextAsync(wanted[1], " changed");
        await workspace.SwitchToTabAsync(other, pane);
        await ReadyAsync("second tab with changed selection", files.Length + 2);
        SmokeAssert(Selected().Length == 0, $"Returning to a modified selection restored {string.Join(", ", Selected())}. " +
            $"Row size {_panes.PrimaryFiles.Single(row => row.Path == wanted[1]).Size}, disk size {new FileInfo(wanted[1]).Length}.");
        await SmokeWaitWithinAsync(() => Task.FromResult(_panes.PrimaryFiles.Any(row => row.Path == wanted[1] && row.Size == 16)),
            TimeSpan.FromSeconds(6), () => "The same-folder tab did not pick up the changed length.");
        await workspace.CloseTabAsync(other, pane);
        await ReadyAsync("close second tab", files.Length + 2);
        results.Add(new { scenario = "folder-position", restoredTop, target, selected = wanted.Length, up = true,
            separateTabs = true, changedSelectionDiscarded = true });
        _selection.ClearSelectionForPane(pane);
    }

    private async Task SmokePagedPositionAsync(string root, List<object> results)
    {
        const PaneId pane = PaneId.Primary;
        var workspace = _session.Workspace!;
        var selected = _selection.ActiveSelectedRows.Select(row => row.Path).ToHashSet(StringComparer.Ordinal);
        SmokeAssert(selected.Count == 4, "Need a selection spanning distant pages.");
        var original = workspace.Primary.ActiveTabId!;
        var list = _panes.PrimaryDetailsFileList.MarqueeList;
        const int middle = 56_012;
        workspace.RequestRows(pane, middle, middle + 60);
        await SmokeWaitAsync(() => list.Items[middle] is FileRow { IsPending: false }, "loaded return position");
        list.ScrollIntoView(list.Items[middle], ScrollIntoViewAlignment.Leading);
        await SmokeWaitAsync(() => Math.Abs(_panes.FirstFileIndex(list) - middle) <= 2, "scrolled before tab switch");
        await Task.Delay(150);
        var top = _panes.FirstFileIndex(list);
        var offset = _panes.VerticalPosition(list, top);
        var folder = Directory.CreateDirectory(Path.Combine(root, "other-tab")).FullName;
        await workspace.OpenNewTabAsync(pane, folder);
        await SmokeWaitAsync(() => list.Items.Count == 0 && workspace.Primary.HasCompleteSnapshot, "empty tab");
        var other = workspace.Primary.ActiveTabId!;
        await workspace.SwitchToTabAsync(original, pane);
        await SmokeWaitWithinAsync(() => Task.FromResult(list.Items.Count == 100000 &&
                selected.SetEquals(_selection.ActiveSelectedRows.Select(row => row.Path)) && Math.Abs(_panes.FirstFileIndex(list) - top) <= 2),
            TimeSpan.FromSeconds(8), () => $"paged tab return at {_panes.FirstFileIndex(list)} instead of {top} with " +
                $"{_selection.ActiveSelectedRows.Count} selected and {_panes.PrimaryFiles.Count} resident");
        await Task.Delay(200);
        SmokeAssert(Math.Abs(_panes.FirstFileIndex(list) - top) <= 2 && _panes.PrimaryFiles.Count < 4096 &&
            selected.SetEquals(_selection.ActiveSelectedRows.Select(row => row.Path)), "The restored position did not survive a background repaint.");
        for (var repeat = 0; repeat < 3; repeat++)
        {
            await workspace.SwitchToTabAsync(other, pane);
            await SmokeWaitAsync(() => list.Items.Count == 0 && workspace.Primary.HasCompleteSnapshot, "intervening tab");
            await workspace.SwitchToTabAsync(original, pane);
            await SmokeWaitWithinAsync(() => Task.FromResult(list.Items.Count == 100000 && !_panes.RestoringLeftFolder
                && selected.SetEquals(_selection.ActiveSelectedRows.Select(row => row.Path))), TimeSpan.FromSeconds(8),
                () => $"Repeated tab return {repeat} selected {_selection.ActiveSelectedRows.Count} rows at {_panes.FirstFileIndex(list)}.");
            await Task.Delay(150);
        }
        var restoredOffset = _panes.VerticalPosition(list, top);
        SmokeAssert(offset is not null && restoredOffset is not null && Math.Abs(offset.Value - restoredOffset.Value) <= 1,
            $"Repeated returns moved row {top} from offset {offset} to {restoredOffset}, first row {_panes.FirstFileIndex(list)}.");
        results.Add(new { scenario = "paged-folder-position", total = list.Items.Count, selected = selected.Count,
            top, restored = _panes.FirstFileIndex(list), offset, restoredOffset, visits = 4, resident = _panes.PrimaryFiles.Count });
        await workspace.CloseTabAsync(other, pane);
    }
}
#endif
