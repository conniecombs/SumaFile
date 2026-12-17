using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using Windows.ApplicationModel.DataTransfer;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private async Task ExportFileListAsync(Func<Action<string>>? beginCopy = null)
    {
        if (_workspace is not { FileOps: { } ops } workspace || DialogHost.IsDialogOpen) return;
        var pane = workspace.ActivePane;
        var list = MarqueeParts(pane).List;
        var searching = _search?.IsActiveForPane(pane) == true;
        if (searching && _search!.CanCancel || _rangeLoads.ContainsKey(pane))
        {
            ShowMessage("Export file list", "Wait for the results and selection to finish loading.", InfoBarSeverity.Informational);
            return;
        }

        var hits = searching ? _search!.Results : null;
        var source = hits == null ? workspace.CaptureSelectionSource(pane)
            : SelectionSource.FromSearch(hits.ToArray(), () => ReferenceEquals(hits, _search?.Results) && _search!.IsActiveForPane(pane))
                .WithAnnotations(workspace.Annotations, workspace);
        if (source.Count == 0 || list.Items.Count != source.Count)
        {
            SetStatusText(source.Count == 0 ? "There are no rows to export." : "Wait for the list to finish loading.");
            return;
        }

        var selected = IndexRanges.FromRuns(list.SelectedRanges.Select(
            run => new IndexRange(run.FirstIndex, checked((int)run.Length))));
        var folder = workspace.Pane(pane).Path;
        if (!Path.IsPathFullyQualified(folder) || !DropDestination.CanReceive(folder) || ArchivePaths.IsInsideArchivePath(folder))
            folder = "";
        var dialog = new FileListReportDialog(Content.XamlRoot, source, selected, workspace.ColumnsFor(pane), folder,
            PickFolderAsync, beginCopy ?? BeginReportCopy);
        await DialogHost.ShowAsync(dialog);
        if (dialog.Saved is not { } saved || dialog.Totals is not { } totals) return;
        var detail = $" · {totals.Count:N0} rows";
        if (totals.Unavailable > 0) detail += $" · {totals.Unavailable:N0} calculated values unavailable";
        await FinishDocumentAsync(workspace, pane, ops, Path.GetDirectoryName(saved.Path)!, saved, "Export file list", detail);
    }

    private static Action<string> BeginReportCopy()
    {
        var sequence = GetClipboardSequenceNumber();
        return table =>
        {
            var package = new DataPackage();
            package.SetText(table);
            if (sequence != GetClipboardSequenceNumber())
                throw new InvalidOperationException("The clipboard changed. Copy the table again to replace its new contents.");
            Clipboard.SetContent(package);
        };
    }
}
