using System.Collections.ObjectModel;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed class WindowPaneRows(
    PaneView pane, ObservableCollection<FileRow> rows,
    Action<PaneId, ObservableCollection<FileRow>, DetailsFileListView, ListView> bind) : IPaneRowView
{
    public IEnumerable<string> SelectedPaths => pane.FileList.SelectedItems.OfType<FileRow>().Select(row => row.Path);
    public void BeginUpdate() => pane.DetailsFileList.BeginUpdate();
    public void FollowRenames(IReadOnlyList<PathRename> renames) => pane.DetailsFileList.FollowRenames(renames);
    public void Bind() => bind(pane.Pane, rows, pane.DetailsFileList, pane.FileList);
    public void EndUpdate() => pane.DetailsFileList.EndUpdate();

    public void Clear()
    {
        rows.Clear();
        pane.DetailsFileList.ItemsSource = rows;
        pane.FileList.ItemsSource = rows;
    }

    public void SelectRows(IReadOnlySet<string> paths)
    {
        var list = pane.FileList;
        foreach (var row in rows)
        {
            if (!paths.Contains(row.Path) || list.SelectedItems.Contains(row)) continue;
            if (list.SelectionMode == ListViewSelectionMode.Single) list.SelectedItem = row;
            else list.SelectedItems.Add(row);
        }
    }
}
