using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private Task SyncFoldersAsync() => ShowSyncAsync();

    private async Task MirrorSelectionAsync(string[] selected, string destination)
    {
        if (selected.Length == 0 || Path.GetDirectoryName(selected[0]) is not { } parent
            || !PathRules.AllLieDirectlyIn(selected, parent))
        {
            ShowMessage("Mirror to other pane", "Select items in the same folder.", InfoBarSeverity.Warning);
            return;
        }
        await ShowSyncAsync(new()
        {
            Left = parent,
            Right = destination,
            Name = selected.Length == 1 ? Path.GetFileName(selected[0]) : $"{selected.Length:N0} selected items",
            Mode = SyncMode.MirrorToRight,
            Selection = selected.Select(p => Path.GetFileName(p)).ToArray(),
        }, preview: true);
    }

    private async Task ShowSyncAsync(SyncPair? pair = null, bool preview = false)
    {
        if (_workspace is not { FileOps: { } service } workspace || _transfer is not { } transfers) return;
        pair ??= new()
        {
            Name = "New pair",
            Left = workspace.Primary.Path,
            Right = workspace.DualPaneEnabled ? workspace.Secondary.Path : "",
            VerifyCopies = (await TransferPolicyStore.LoadAsync(service)).VerifiesContents,
        };
        var dialog = new SyncDialog(Content.XamlRoot, service, pair, PickFolderAsync, preview);
        await DialogHost.ShowAsync(dialog);
        await FinishSyncDialogAsync(workspace, dialog);
        if (dialog.Accepted is not { } plan) return;
        if (_workspace != workspace) { plan.Dispose(); return; }
        var operation = QueueSync(workspace, service, transfers, plan, dialog.Approval, dialog.Saved);
        ShowTransferProgressWindow(activate: false);
        ScheduleTransferWindowReveal(operation);
    }

    private TransferOperationViewModel QueueSync(ExplorerWorkspace workspace, FileOperationService service,
        TransferManagerViewModel transfers, SyncPlan plan, SyncApproval approval, bool saved)
    {
        var control = CreateSyncControl(plan.Pair);
        return transfers.EnqueueSync(plan, control, async (row, token) =>
        {
            var progress = new Progress<SyncProgress>(row.ApplySyncProgress);
            SyncReport report;
            try { report = await plan.RunAsync(service, approval, control, progress, token); }
            finally
            {
                // A stopped run can already have written one or both sides.
                if (_workspace == workspace && plan.Results?.Status == SyncRunStatus.Cancelled)
                    await workspace.RefreshAffectedPanesAsync([plan.Pair.Left, plan.Pair.Right], CancellationToken.None);
            }
            if (saved && report.Failed == 0)
                await SyncPair.MarkRanAsync(service, plan.Pair, token);
            if (_workspace == workspace)
            {
                await workspace.RefreshAffectedPanesAsync([plan.Pair.Left, plan.Pair.Right], token);
                ShowMessage($"Sync {plan.Pair.Name}", report.Summary +
                    (report.Problems.Count == 0 ? "" : $" · {report.Problems[0].Error}"),
                    report.Failed + report.Skipped == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
            }
            if (report.Failed == 0) return TransferOperationStatus.Completed;
            row.SetErrorMessage(report.Summary + " · " + report.Problems.FirstOrDefault()?.Error);
            return TransferOperationStatus.Failed;
        });
    }

    private async Task FinishSyncDialogAsync(ExplorerWorkspace workspace, SyncDialog dialog)
    {
        if (dialog.Restored && _workspace == workspace)
            await workspace.RefreshAffectedPanesAsync(dialog.RestoredRoots, CancellationToken.None);
        if (dialog.VersionFolder is { } folder && _workspace == workspace)
            await workspace.NavigatePaneAsync(workspace.ActivePane, folder);
    }

    private SyncControl CreateSyncControl(SyncPair pair) => new()
    {
        ReviewStore = _savedTransfers,
        ReviewConflict = (changed, token) => PluginUiDispatch.EnqueueAsync(DispatcherQueue, async () =>
        {
            token.ThrowIfCancellationRequested();
            var prompt = new ConflictDialog { XamlRoot = Content.XamlRoot, ThumbnailLoader = LoadConflictThumbnailAsync };
            prompt.SetSyncConflict(pair, changed);
            if (await DialogHost.ShowAsync(prompt, token) != ContentDialogResult.Primary)
                throw new OperationCanceledException("Sync stopped while reviewing a conflict.", token);
            return prompt.SyncDecision;
        }),
    };
}
