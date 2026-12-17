using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>Noninteractive updates for the window that started a transfer.</summary>
internal interface ITransferPresentation
{
    bool IsCurrent(ExplorerWorkspace workspace);
    void StartTransferProgress(TransferOperationViewModel operation, string operationId);
    void OnTransferProgress(TransferOperationViewModel operation, ProgressUpdate update);

    /// <summary>A null stack indicates a replacement without an undo entry.</summary>
    void UndoChanged(TransferOperationViewModel operation, UndoStack? undo);
    void CompleteTransferProgress(bool move, int itemCount, string destination, int skipped, bool undoable,
        int skippedChildren);
    void ShowWarning(string title, string message);
    void ShowError(string title, string message);
}
