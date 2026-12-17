using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private HistoryPresenter History => new(RootGrid, () => _workspace, _uiActions);

    private async Task ShowClipboardHistoryAsync()
    {
        if (_workspace is not { } workspace) return;
        var entries = workspace.ClipboardHistory.Items;
        if (entries.Count == 0)
        {
            SetStatusText("Clipboard history is empty");
            return;
        }

        var pane = workspace.ActivePane;
        var destination = workspace.Active.Path;
        var entry = await History.ChooseClipboardAsync(entries);
        if (entry is null || !ReferenceEquals(_workspace, workspace)) return;
        if (pane != workspace.ActivePane || destination != workspace.Active.Path)
        {
            SetStatusText("Paste cancelled because the destination changed.");
            return;
        }

        if (entry.Operation == ClipboardOperation.Cut) workspace.Clipboard.SetCut(entry.Paths, systemSynced: false);
        else workspace.Clipboard.SetCopy(entry.Paths, systemSynced: false);
        workspace.Clipboard.MarkLocalOnly(GetClipboardSequenceNumber());
        await PasteFromClipboard();
    }

    private async Task ShowOperationHistoryAsync()
    {
        if (_workspace is not { } workspace) return;
        var choice = await History.ShowOperationHistoryAsync(workspace);
        if (!ReferenceEquals(_workspace, workspace)) return;
        if (choice.Undo is { } offered)
        {
            await UndoLastAsync(offered);
            return;
        }
        if (choice.Selected is not { } item) return;
        if (item.VersionsPair is { } pair && workspace.FileOps is { } service)
        {
            var versions = new SyncDialog(Content.XamlRoot, service, pair, PickFolderAsync, recoverRun: item.Detail!.Sync!.Run);
            await DialogHost.ShowAsync(versions);
            if (ReferenceEquals(_workspace, workspace)) await FinishSyncDialogAsync(workspace, versions);
            return;
        }
        if (item.Retryable)
            await TransferWithConflictAsync(item.Record.Sources, item.Record.Destination, item.Record.Move);
    }
}
