using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    /// <summary>
    /// "Compare with other pane…": compares the selected items with the other pane's folder, through their
    /// subfolders, without copying anything. The comparison is a task in the Transfers window with Cancel and
    /// Pause. When it has run to its end, a dialog shows what it found and offers the copy that would follow.
    /// </summary>
    private async Task CompareWithOtherPaneAsync()
    {
        var workspace = _workspace;
        var fileOps = workspace?.FileOps;
        var paths = SelectedPaths;
        if (workspace is null || fileOps is null || _transfer is null || paths is null || paths.Length == 0)
        {
            return;
        }

        var destination = workspace.OtherPanePath();
        if (destination is null)
        {
            // The command is disabled in single-pane mode; a stray one just says why.
            SetStatusText("Turn on dual pane to compare with the other pane.");
            return;
        }

        if (PathRules.AllLieDirectlyIn(paths, destination))
        {
            // Both panes show the folder the selection is in: every item would be compared with itself.
            SetStatusText("The other pane shows the same folder. Open another folder there first.");
            return;
        }

        // The pane is named now: after the comparison the active pane can be a different one.
        var destinationPane = workspace.OtherPane().Id;
        TransferComparison? found = null;
        var operation = _transfer.EnqueueComparison(
            TransferComparisonText.RowTitle(paths.Length, destination),
            destination,
            async (row, token) =>
            {
                // EnqueueComparison starts the runner synchronously on this (UI) thread, so the progress posts
                // every update back to the UI thread.
                var progress = new Progress<ProgressUpdate>(row.ApplyProgress);
                var tuning = new Progress<TuningUpdate>(row.ApplyTuning);
                found = await fileOps.CompareAsync(
                    paths,
                    destination,
                    progress,
                    operationId => RunOnUiThread(() => row.SetOperationId(operationId)),
                    token,
                    tuning);
                return TransferOperationStatus.Completed;
            });
        ShowTransferProgressWindow(activate: false);
        ScheduleTransferWindowReveal(operation);

        var status = await operation.CompletionTask;
        if (status != TransferOperationStatus.Completed || found is null || !ReferenceEquals(_workspace, workspace))
        {
            // Cancelled or failed (the row says which), or the window moved on meanwhile.
            return;
        }

        var answer = await ShowComparisonAsync(found, destination, CancellationToken.None);
        if (answer is null)
        {
            return;
        }

        if (answer == "mirror-selection")
        {
            await MirrorSelectionAsync(paths, destination);
            return;
        }

        var space = TransferSpace.Compare(found, answer == TransferComparisonText.ActionForMissingAndDifferent);
        if (space.Tight && !await AskAboutPreflightAsync([space.Warning(destination)], false, CancellationToken.None))
            return;

        await TransferWithConflictAsync(paths, destination, move: false, decidedAction: answer);
        if (!ReferenceEquals(_workspace, workspace)
            || !PathRules.PathsEqual(workspace.Pane(destinationPane).Path, destination))
        {
            // The window moved on, or that pane was taken elsewhere meanwhile: leave it where the user put it.
            return;
        }

        await workspace.NavigatePaneAsync(destinationPane, destination, HistoryMode.None, activate: false);
    }

    private async Task<string?> ShowComparisonAsync(TransferComparison found, string destination,
        CancellationToken cancellationToken, Func<string?, Task<string?>>? pickFolder = null)
    {
        await _transferPromptGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dialog = new TransferComparisonDialog(RootGrid, pickFolder ?? PickFolderAsync);
            return await dialog.ShowAsync(found, destination, cancellationToken);
        }
        finally
        {
            _transferPromptGate.Release();
        }
    }
}
